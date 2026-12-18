// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Tools.Views;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Views;

/// <summary>Link display, sun and shadow settings of a view, with their undo (<see cref="UndoOperationKind.RestoreViewGraphics"/>).</summary>
internal static class ViewAppearanceSupport
{
    /// <summary>Undo key of the sun settings.</summary>
    public const string SunKey = "sun";

    /// <summary>Undo key of the shadows and sun path switches.</summary>
    public const string FlagsKey = "sunFlags";

    /// <summary>Prefix of the undo key of the color fill scheme of a category in a view.</summary>
    public const string ColorFillPrefix = "colorFill:";

    private const string LinkPrefix = "link:";
    private const double DegreesToRadians = Math.PI / 180;
    private const int DefaultShadowIntensity = 50;

    /// <summary>Checks the link display, sun and shadow arguments of a request.</summary>
    public static void Validate(Document document, SetViewPropertiesRequest request)
    {
        if (request.LinkDisplays is { } links)
        {
            foreach (LinkDisplayChange change in links)
            {
                CheckLink(document, change);
            }
        }

        if (request.Sun is { } sun)
        {
            if (sun.Type is null && sun.Start is null && sun.End is null && sun.Azimuth is null && sun.Altitude is null)
            {
                throw Invalid("'sun' changes nothing.", "Pass 'type', 'start', 'end', 'azimuth' or 'altitude'.");
            }

            if (sun.Type is not null)
            {
                _ = ParseType(sun.Type);
            }

            if (sun.Start is not null)
            {
                _ = ParseDate(sun.Start, "sun.start");
            }

            if (sun.End is not null)
            {
                _ = ParseDate(sun.End, "sun.end");
            }
        }
    }

    /// <summary>Checks that a view takes link overrides, sun settings and the shadow switches asked for.</summary>
    public static void ValidateForView(View view, SetViewPropertiesRequest request)
    {
        if (request.LinkDisplays is { Count: > 0 } && (view.IsTemplate || !view.AreGraphicsOverridesAllowed()))
        {
            throw Invalid("This view takes no link display settings.", "Pass a plan, section, elevation or 3D view.");
        }

        if (request.Sun is not null && (view.IsTemplate || view.SunAndShadowSettings is null))
        {
            throw Invalid("This view has no sun settings.", "Pass a plan, section, elevation or 3D view, not a template.");
        }

        if (request.Shadows is not null && (view.IsTemplate || !HasShadowSetting(view)))
        {
            throw Invalid("This view has no shadow setting.", "Pass a plan, section, elevation or 3D view.");
        }

        if (request.SunPath is not null && view.get_Parameter(BuiltInParameter.VIEW_GRAPH_SUN_PATH) is null)
        {
            throw Invalid("This view has no sun path setting.", "Pass a plan, section, elevation or 3D view.");
        }
    }

    /// <summary>Applies the link display changes of a request to a view; returns the names of what changed.</summary>
    public static void ApplyLinks<TRequest>(WriteContext<TRequest> context, View view, IReadOnlyList<LinkDisplayChange> changes, List<string> changed)
        where TRequest : Contracts.Requests.WriteRequest
    {
        foreach (LinkDisplayChange change in changes)
        {
            var linkId = new ElementId(change.LinkId);
            RevitLinkGraphicsSettings? current = view.GetLinkOverrides(linkId);
            ViewGraphicsSupport.Record(context, view, LinkPrefix + change.LinkId.ToString(CultureInfo.InvariantCulture), CaptureLink(current));
            try
            {
                if (change.Mode == LinkDisplayModes.Reset)
                {
                    view.RemoveLinkOverrides(linkId);
                }
                else
                {
                    view.SetLinkOverrides(linkId, BuildLink(change.Mode, change.LinkedViewId, change.DetailLevel is null ? null : ViewSetupSupport.ParseDetailLevel(change.DetailLevel)));
                }
            }
            catch (Autodesk.Revit.Exceptions.ArgumentException ex)
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "Revit refused this link display. " + RevitMessage.Of(ex), "Check 'linkId' and, for byLinkView, a 'linkedViewId' of that linked model.", ex);
            }
            catch (Autodesk.Revit.Exceptions.InvalidOperationException ex)
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "This view does not support link display settings. " + RevitMessage.Of(ex), "Pass a plan, section, elevation or 3D view.", ex);
            }

            changed.Add(LinkPrefix + change.LinkId.ToString(CultureInfo.InvariantCulture));
        }
    }

    /// <summary>Applies the sun settings and the shadow switches of a request to a view.</summary>
    public static void ApplySun<TRequest>(WriteContext<TRequest> context, View view, SetViewPropertiesRequest request, List<string> changed)
        where TRequest : Contracts.Requests.WriteRequest
    {
        if (request.Shadows is not null || request.SunPath is not null)
        {
            var flags = new JsonObject();
            if (request.Shadows is { } shadows)
            {
                flags["shadows"] = view.ShadowIntensity;
                view.ShadowIntensity = shadows ? (view.ShadowIntensity > 0 ? view.ShadowIntensity : DefaultShadowIntensity) : 0;
                changed.Add("shadows");
            }

            if (request.SunPath is { } sunPath)
            {
                Parameter parameter = view.get_Parameter(BuiltInParameter.VIEW_GRAPH_SUN_PATH)!;
                flags["sunPath"] = parameter.AsInteger();
                SetFlag(parameter, sunPath, "sunPath");
                changed.Add("sunPath");
            }

            ViewGraphicsSupport.Record(context, view, FlagsKey, flags);
        }

        if (request.Sun is not { } input)
        {
            return;
        }

        SunAndShadowSettings sun = view.SunAndShadowSettings!;
        ViewGraphicsSupport.Record(context, view, SunKey, CaptureSun(sun));
        try
        {
            if (input.Type is not null)
            {
                sun.SunAndShadowType = ParseType(input.Type);
            }

            if (input.Start is not null)
            {
                sun.StartDateAndTime = ParseDate(input.Start, "sun.start");
            }

            if (input.End is not null)
            {
                sun.EndDateAndTime = ParseDate(input.End, "sun.end");
            }

            if (input.Azimuth is { } azimuth)
            {
                sun.Azimuth = azimuth * DegreesToRadians;
            }

            if (input.Altitude is { } altitude)
            {
                sun.Altitude = altitude * DegreesToRadians;
            }
        }
        catch (Autodesk.Revit.Exceptions.ArgumentException ex)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "Revit refused these sun settings. " + RevitMessage.Of(ex), "Check the dates (UTC) and angles.", ex);
        }

        changed.Add("sun");
    }

    /// <summary>Restores what the Record methods of this class captured.</summary>
    public static bool TryRestore(Element element, string key, JsonObject state)
    {
        if (element is not View view)
        {
            return false;
        }

        if (key.StartsWith(LinkPrefix, StringComparison.Ordinal))
        {
            var linkId = new ElementId(long.Parse(key.Split(':')[1], CultureInfo.InvariantCulture));
            if (!(bool)state["has"]!)
            {
                view.RemoveLinkOverrides(linkId);
                return true;
            }

            int detail = (int)state["detail"]!;
            bool byView = (bool)state["byLinkView"]!;
            string mode = byView ? LinkDisplayModes.ByLinkView : detail >= 0 ? LinkDisplayModes.Custom : LinkDisplayModes.ByHostView;
            view.SetLinkOverrides(linkId, BuildLink(mode, byView ? (long)state["view"]! : null, detail >= 0 ? (ViewDetailLevel)detail : null));
            return true;
        }

        if (key.StartsWith(ColorFillPrefix, StringComparison.Ordinal))
        {
            var category = new ElementId(long.Parse(key.Split(':')[1], CultureInfo.InvariantCulture));
            view.SetColorFillSchemeId(category, new ElementId((long)state["scheme"]!));
            return true;
        }

        if (key == FlagsKey)
        {
            if (state["shadows"] is { } intensity)
            {
                view.ShadowIntensity = (int)intensity;
            }

            RestoreFlag(view, BuiltInParameter.VIEW_GRAPH_SUN_PATH, state["sunPath"]);
            return true;
        }

        if (key == SunKey && view.SunAndShadowSettings is { } sun)
        {
            sun.SunAndShadowType = (SunAndShadowType)(int)state["type"]!;
            sun.StartDateAndTime = new DateTime((long)state["start"]!, DateTimeKind.Utc);
            sun.EndDateAndTime = new DateTime((long)state["end"]!, DateTimeKind.Utc);
            sun.Azimuth = (double)state["azimuth"]!;
            sun.Altitude = (double)state["altitude"]!;
            return true;
        }

        return false;
    }

    /// <summary>Returns whether the crop of a view is a polygon; false when the view has no crop shape manager.</summary>
    public static bool HasCropShape(View view)
    {
        try
        {
            return view.GetCropRegionShapeManager().ShapeSet;
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException)
        {
            return false;
        }
    }

    /// <summary>Reads the sun settings of a view, or null when it has none.</summary>
    public static ViewSunInfo? ReadSun(View view)
    {
        if (view.SunAndShadowSettings is not { } sun)
        {
            return null;
        }

        return new ViewSunInfo(
            sun.SunAndShadowType switch
            {
                SunAndShadowType.OneDayStudy => SunStudyTypes.SingleDay,
                SunAndShadowType.MultiDayStudy => SunStudyTypes.MultiDay,
                SunAndShadowType.Lighting => SunStudyTypes.Lighting,
                _ => SunStudyTypes.StillImage,
            },
            FormatDate(sun.StartDateAndTime),
            FormatDate(sun.EndDateAndTime),
            Math.Round(sun.Azimuth / DegreesToRadians, 2),
            Math.Round(sun.Altitude / DegreesToRadians, 2));
    }

    /// <summary>Reads how the links with overrides in a view are displayed.</summary>
    public static IReadOnlyList<ViewLinkDisplay> ReadLinks(Document document, View view)
    {
        var result = new List<ViewLinkDisplay>();
        using var collector = new FilteredElementCollector(document);
        foreach (RevitLinkInstance instance in collector.OfClass(typeof(RevitLinkInstance)).Cast<RevitLinkInstance>())
        {
            RevitLinkGraphicsSettings? settings;
            try
            {
                settings = view.GetLinkOverrides(instance.Id);
            }
            catch (Autodesk.Revit.Exceptions.InvalidOperationException)
            {
                return [];
            }

            if (settings is null)
            {
                continue;
            }

            string mode = settings.LinkVisibilityType switch
            {
                LinkVisibility.ByLinkView => LinkDisplayModes.ByLinkView,
                LinkVisibility.Custom => "custom",
                _ => LinkDisplayModes.ByHostView,
            };
            result.Add(new ViewLinkDisplay(
                RevitElements.ToInt64(instance.Id),
                mode,
                settings.LinkVisibilityType == LinkVisibility.ByLinkView ? RevitElements.ToInt64(settings.LinkedViewId) : null,
                LinkDisplayCompatibility.ReadCustomDetail(settings) is { } own ? ViewSetupSupport.FormatDetailLevel(own) : null));
        }

        return result;
    }

    private static string FormatDate(DateTime value) => value.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    private static void CheckLink(Document document, LinkDisplayChange change)
    {
        Element? link = change.LinkId > 0 ? document.GetElement(new ElementId(change.LinkId)) : null;
        if (link is not (RevitLinkInstance or RevitLinkType))
        {
            throw Invalid("'linkId' is not a Revit link of this model.", "Call list_links and pass the id of a link instance or type.");
        }

        if (change.Mode == LinkDisplayModes.ByHostView)
        {
            if (change.LinkedViewId is not null)
            {
                throw Invalid("'linkedViewId' only goes with byLinkView.", "Leave it out for byHostView.");
            }

            return;
        }

        if (change.Mode == LinkDisplayModes.Reset)
        {
            if (change.LinkedViewId is not null || change.DetailLevel is not null)
            {
                throw Invalid("reset takes no other argument.", "Leave out 'linkedViewId' and 'detailLevel'.");
            }

            return;
        }

        if (change.Mode == LinkDisplayModes.Custom)
        {
            if (change.DetailLevel is null)
            {
                throw Invalid("custom needs 'detailLevel'.", "Use coarse, medium or fine.");
            }

            _ = ViewSetupSupport.ParseDetailLevel(change.DetailLevel);
            LinkDisplayCompatibility.EnsureCustomSupported();
            return;
        }

        if (change.Mode != LinkDisplayModes.ByLinkView)
        {
            throw Invalid("Unknown link display 'mode'.", "Use byHostView, byLinkView, custom or reset.");
        }

        if (change.LinkedViewId is not > 0)
        {
            throw Invalid("byLinkView needs 'linkedViewId'.", "Pass the id of a view of the linked model.");
        }

        if (link is RevitLinkInstance { } instance && instance.GetLinkDocument() is { } linked
            && linked.GetElement(new ElementId(change.LinkedViewId.Value)) is not View { IsTemplate: false })
        {
            throw Invalid("'linkedViewId' is not a view of that linked model.", "Pass a plan, section, elevation or 3D view id of the linked model.");
        }
    }

    private static RevitLinkGraphicsSettings BuildLink(string mode, long? linkedView, ViewDetailLevel? detail)
    {
        var settings = new RevitLinkGraphicsSettings();
        if (mode == LinkDisplayModes.ByLinkView)
        {
            settings.LinkVisibilityType = LinkVisibility.ByLinkView;
            settings.LinkedViewId = new ElementId(linkedView!.Value);
        }
        else if (mode == LinkDisplayModes.Custom)
        {
            settings.LinkVisibilityType = LinkVisibility.Custom;
            LinkDisplayCompatibility.SetCustomDetail(settings, detail!.Value);
        }
        else
        {
            settings.LinkVisibilityType = LinkVisibility.ByHostView;
        }

        return settings;
    }

    private static JsonObject CaptureLink(RevitLinkGraphicsSettings? settings)
    {
        bool byLinkView = settings is not null && settings.LinkVisibilityType == LinkVisibility.ByLinkView;
        ViewDetailLevel? detail = settings is not null && settings.LinkVisibilityType == LinkVisibility.Custom ? LinkDisplayCompatibility.ReadCustomDetail(settings) : null;
        return new JsonObject
        {
            ["has"] = settings is not null,
            ["detail"] = detail is { } level ? (int)level : -1,
            ["byLinkView"] = byLinkView,
            ["view"] = byLinkView ? RevitElements.ToInt64(settings!.LinkedViewId) : -1,
        };
    }

    private static JsonObject CaptureSun(SunAndShadowSettings sun) => new()
    {
        ["type"] = (int)sun.SunAndShadowType,
        ["start"] = sun.StartDateAndTime.ToUniversalTime().Ticks,
        ["end"] = sun.EndDateAndTime.ToUniversalTime().Ticks,
        ["azimuth"] = sun.Azimuth,
        ["altitude"] = sun.Altitude,
    };

    /// <summary>Returns whether a view has the cast shadow setting (its shadow intensity).</summary>
    public static bool HasShadowSetting(View view) => Safe(() => view.ShadowIntensity >= 0, false);

    /// <summary>Runs a read of the Revit API; a refusal gives the fallback.</summary>
    private static T Safe<T>(Func<T> read, T fallback)
    {
        try
        {
            return read();
        }
        catch (Exception ex) when (RevitRefusal.Is(ex))
        {
            return fallback;
        }
    }

    private static void SetFlag(Parameter parameter, bool value, string name)
    {
        if (parameter.IsReadOnly || !parameter.Set(value ? 1 : 0))
        {
            throw Invalid("Revit refused to change '" + name + "' on this view.", "The view's template may control it: change the template.");
        }
    }

    private static void RestoreFlag(View view, BuiltInParameter id, JsonNode? saved)
    {
        if (saved is not null && view.get_Parameter(id) is { IsReadOnly: false } parameter)
        {
            _ = parameter.Set((int)saved);
        }
    }

    private static SunAndShadowType ParseType(string text) => text switch
    {
        SunStudyTypes.StillImage => SunAndShadowType.StillImage,
        SunStudyTypes.SingleDay => SunAndShadowType.OneDayStudy,
        SunStudyTypes.MultiDay => SunAndShadowType.MultiDayStudy,
        SunStudyTypes.Lighting => SunAndShadowType.Lighting,
        _ => throw Invalid("Unknown sun 'type'.", "Use stillImage, singleDay, multiDay or lighting."),
    };

    private static DateTime ParseDate(string text, string name)
    {
        if (!DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out DateTime value))
        {
            throw Invalid("'" + name + "' is not a date and time.", "Pass UTC such as '2026-06-21T09:00:00Z'.");
        }

        return DateTime.SpecifyKind(value, DateTimeKind.Utc);
    }

    private static BimproxyException Invalid(string message, string hint) => new(ErrorCodes.InvalidArguments, message, hint);
}
