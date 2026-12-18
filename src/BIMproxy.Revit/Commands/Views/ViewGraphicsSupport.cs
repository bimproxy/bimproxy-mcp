// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Tools.Views;
using BIMproxy.Core.Content;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Graphics;
using BIMproxy.Core.Privacy;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Naming;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Views;

/// <summary>Shared helpers of the view graphics tools: overrides, template control.</summary>
internal static class ViewGraphicsSupport
{
    /// <summary>Undo key of a view's view range.</summary>
    public const string ViewRangeKey = "viewRange";

    /// <summary>Undo key of a view's crop region.</summary>
    public const string CropKey = "crop";

    private const int MaxCategories = 50;

    /// <summary>Gets the four planes of a view range, from top to view depth.</summary>
    public static IReadOnlyList<PlanViewPlane> Planes { get; } =
        [PlanViewPlane.TopClipPlane, PlanViewPlane.CutPlane, PlanViewPlane.BottomClipPlane, PlanViewPlane.ViewDepthPlane];

    /// <summary>Merges requested overrides into existing settings.</summary>
    public static OverrideGraphicSettings Merge(Document document, OverrideGraphicSettings settings, GraphicOverrides? overrides)
    {
        if (overrides is null)
        {
            return settings;
        }

        if (overrides.LineColor is { } lineColor)
        {
            _ = settings.SetProjectionLineColor(ToColor(lineColor, "overrides.lineColor"));
        }

        if (overrides.LineWeight is { } lineWeight)
        {
            _ = settings.SetProjectionLineWeight(Weight(lineWeight, "overrides.lineWeight"));
        }

        if (overrides.CutLineColor is { } cutLineColor)
        {
            _ = settings.SetCutLineColor(ToColor(cutLineColor, "overrides.cutLineColor"));
        }

        if (overrides.CutLineWeight is { } cutLineWeight)
        {
            _ = settings.SetCutLineWeight(Weight(cutLineWeight, "overrides.cutLineWeight"));
        }

        if (overrides.SurfaceColor is { } surfaceColor)
        {
            Color color = ToColor(surfaceColor, "overrides.surfaceColor");
            _ = settings.SetSurfaceForegroundPatternId(SolidFill(document));
            _ = settings.SetSurfaceForegroundPatternColor(color);
            _ = settings.SetSurfaceForegroundPatternVisible(true);
        }

        if (overrides.CutColor is { } cutColor)
        {
            Color color = ToColor(cutColor, "overrides.cutColor");
            _ = settings.SetCutForegroundPatternId(SolidFill(document));
            _ = settings.SetCutForegroundPatternColor(color);
            _ = settings.SetCutForegroundPatternVisible(true);
        }

        if (overrides.Transparency is { } transparency)
        {
            if (transparency is < 0 or > 100)
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "'overrides.transparency' must be between 0 and 100.", "Pass a percentage, for example 50.");
            }

            _ = settings.SetSurfaceTransparency(transparency);
        }

        if (overrides.Halftone is { } halftone)
        {
            _ = settings.SetHalftone(halftone);
        }

        return settings;
    }

    /// <summary>Validates overrides without a document (for the write plan).</summary>
    public static void Validate(GraphicOverrides? overrides)
    {
        if (overrides is null)
        {
            return;
        }

        foreach ((string? value, string name) in new[]
        {
            (overrides.LineColor, "overrides.lineColor"),
            (overrides.CutLineColor, "overrides.cutLineColor"),
            (overrides.SurfaceColor, "overrides.surfaceColor"),
            (overrides.CutColor, "overrides.cutColor"),
        })
        {
            if (value is not null)
            {
                _ = HexColor.Parse(value, name);
            }
        }

        if (overrides.LineWeight is { } lineWeight)
        {
            _ = Weight(lineWeight, "overrides.lineWeight");
        }

        if (overrides.CutLineWeight is { } cutLineWeight)
        {
            _ = Weight(cutLineWeight, "overrides.cutLineWeight");
        }

        if (overrides.Transparency is { } transparency && transparency is < 0 or > 100)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'overrides.transparency' must be between 0 and 100.", "Pass a percentage, for example 50.");
        }
    }

    /// <summary>Refuses a change that the view's template controls.</summary>
    public static void EnsureNotControlledByTemplate(Document document, View view, BuiltInParameter parameter, string what)
    {
        if (view.IsTemplate || view.ViewTemplateId == ElementId.InvalidElementId || document.GetElement(view.ViewTemplateId) is not View template)
        {
            return;
        }

        var id = new ElementId(parameter);
        bool included = template.GetTemplateParameterIds().Contains(id);
        bool notControlled = template.GetNonControlledTemplateParameterIds().Contains(id);
        if (included && !notControlled)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "The view template of this view controls its " + what + ".",
                "Make the change on the template (its id is in 'details.templateId'), or remove the template with apply_view_template.",
                ErrorDetails.Technical(("templateId", RevitElements.ToInt64(template.Id).ToString(CultureInfo.InvariantCulture))));
        }
    }

    /// <summary>Resolves a list of categories that exist in the document.</summary>
    public static List<Category> ResolveCategories(Document document, CategoryCatalog catalog, IReadOnlyList<string>? inputs, string parameterName)
    {
        if (inputs is null || inputs.Count == 0)
        {
            return [];
        }

        if (inputs.Count > MaxCategories)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'" + parameterName + "' has more than 50 categories.", "Pass at most 50 categories.");
        }

        var result = new List<Category>();
        foreach (string input in inputs)
        {
            BuiltInCategory builtIn = catalog.ResolveOrThrow(input);

            Category category = Category.GetCategory(document, builtIn)
                ?? throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "The category '" + builtIn + "' does not exist in this model.",
                    "Call list_categories to see the categories of the model.");
            if (!result.Any(c => c.Id == category.Id))
            {
                result.Add(category);
            }
        }

        return result;
    }

    /// <summary>Resolves up to 1000 element ids.</summary>
    public static List<Element> ResolveElements(Document document, IReadOnlyList<long>? ids, string parameterName)
    {
        if (ids is null || ids.Count == 0)
        {
            return [];
        }

        if (ids.Count > 1000)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'" + parameterName + "' has more than 1000 elements.", "Split the call.");
        }

        var result = new List<Element>();
        var seen = new HashSet<long>();
        foreach (long id in ids)
        {
            if (!seen.Add(id))
            {
                continue;
            }

            Element element = (id > 0 ? document.GetElement(new ElementId(id)) : null)
                ?? throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "An id of '" + parameterName + "' is not an element of this model.",
                    "Pass ids returned by query_elements.",
                    ErrorDetails.Technical(("id", id.ToString(CultureInfo.InvariantCulture))));
            result.Add(element);
        }

        return result;
    }

    /// <summary>Gets the category references.</summary>
    public static IReadOnlyList<CategoryRef> ToRefs(IEnumerable<Category> categories, ModelTextFactory text) =>
        categories.Select(c => CategoryCatalog.ToRef(c, text)).ToList();

    /// <summary>Records the current state of a filter in a view, for undo.</summary>
    public static void RecordFilter<TRequest>(WriteContext<TRequest> context, View view, ElementId filterId)
        where TRequest : Contracts.Requests.WriteRequest
    {
        bool applied = view.IsFilterApplied(filterId);
        var state = new JsonObject { ["applied"] = applied };
        if (applied)
        {
            state["visible"] = view.GetFilterVisibility(filterId);
            state["enabled"] = view.GetIsFilterEnabled(filterId);
            state["ogs"] = Save(view.GetFilterOverrides(filterId));
        }

        Record(context, view, "filter:" + Id(filterId), state);
    }

    /// <summary>Records the overrides and visibility of an element in a view, for undo.</summary>
    public static void RecordElement<TRequest>(WriteContext<TRequest> context, View view, Element element)
        where TRequest : Contracts.Requests.WriteRequest
    {
        var state = new JsonObject { ["hidden"] = element.IsHidden(view), ["ogs"] = Save(view.GetElementOverrides(element.Id)) };
        Record(context, view, "element:" + Id(element.Id), state);
    }

    /// <summary>Records the overrides and visibility of a category in a view, for undo.</summary>
    public static void RecordCategory<TRequest>(WriteContext<TRequest> context, View view, Category category)
        where TRequest : Contracts.Requests.WriteRequest
    {
        var state = new JsonObject { ["hidden"] = view.GetCategoryHidden(category.Id), ["ogs"] = Save(view.GetCategoryOverrides(category.Id)) };
        Record(context, view, "category:" + Id(category.Id), state);
    }

    /// <summary>Records the visibility of a workset in a view, for undo.</summary>
    public static void RecordWorkset<TRequest>(WriteContext<TRequest> context, View view, WorksetId worksetId)
        where TRequest : Contracts.Requests.WriteRequest
    {
        var state = new JsonObject { ["visibility"] = (int)view.GetWorksetVisibility(worksetId) };
        Record(context, view, "workset:" + worksetId.IntegerValue.ToString(CultureInfo.InvariantCulture), state);
    }

    /// <summary>Records the view range of a plan, for undo.</summary>
    public static void RecordViewRange<TRequest>(WriteContext<TRequest> context, ViewPlan plan)
        where TRequest : Contracts.Requests.WriteRequest
    {
        PlanViewRange range = plan.GetViewRange();
        var planes = new JsonArray();
        foreach (PlanViewPlane plane in Planes)
        {
            planes.Add(new JsonObject { ["level"] = Id(range.GetLevelId(plane)), ["offset"] = range.GetOffset(plane) });
        }

        Record(context, plan, ViewRangeKey, new JsonObject { ["planes"] = planes });
    }

    /// <summary>Records the crop region of a view, for undo.</summary>
    public static void RecordCrop<TRequest>(WriteContext<TRequest> context, View view)
        where TRequest : Contracts.Requests.WriteRequest
    {
        BoundingBoxXYZ box = view.CropBox;
        var state = new JsonObject
        {
            ["active"] = view.CropBoxActive,
            ["visible"] = view.CropBoxVisible,
            ["min"] = new JsonArray(box.Min.X, box.Min.Y, box.Min.Z),
            ["max"] = new JsonArray(box.Max.X, box.Max.Y, box.Max.Z),
        };
        ViewCropRegionShapeManager shapes = view.GetCropRegionShapeManager();
        if (shapes.ShapeSet && shapes.GetCropShape() is { Count: > 0 } loops)
        {
            var corners = new JsonArray();
            foreach (Curve curve in loops[0])
            {
                XYZ start = curve.GetEndPoint(0);
                corners.Add(new JsonArray(start.X, start.Y, start.Z));
            }

            state["shape"] = corners;
        }

        Record(context, view, CropKey, state);
    }

    /// <summary>Restores one piece of view graphics captured by the Record methods.</summary>
    public static void Restore(Document document, Element element, string key, string json)
    {
        if (ViewSetupSupport.TryRestore(document, element, key, json))
        {
            return;
        }

        if (JsonNode.Parse(json) is JsonObject appearance && ViewAppearanceSupport.TryRestore(element, key, appearance))
        {
            return;
        }

        if (element is not View view || JsonNode.Parse(json) is not JsonObject state)
        {
            return;
        }

        if (key.StartsWith("filter:", StringComparison.Ordinal))
        {
            var filterId = new ElementId(long.Parse(key.Split(':')[1], CultureInfo.InvariantCulture));
            bool applied = (bool)state["applied"]!;
            if (!applied)
            {
                if (view.IsFilterApplied(filterId))
                {
                    view.RemoveFilter(filterId);
                }

                return;
            }

            if (!view.IsFilterApplied(filterId))
            {
                view.AddFilter(filterId);
            }

            view.SetFilterVisibility(filterId, (bool)state["visible"]!);
            view.SetIsFilterEnabled(filterId, (bool)state["enabled"]!);
            view.SetFilterOverrides(filterId, Load((JsonObject)state["ogs"]!));
        }
        else if (key.StartsWith("element:", StringComparison.Ordinal))
        {
            var elementId = new ElementId(long.Parse(key.Split(':')[1], CultureInfo.InvariantCulture));
            view.SetElementOverrides(elementId, Load((JsonObject)state["ogs"]!));
            if (document.GetElement(elementId) is { } target)
            {
                bool hidden = (bool)state["hidden"]!;
                if (hidden && !target.IsHidden(view))
                {
                    view.HideElements([elementId]);
                }
                else if (!hidden && target.IsHidden(view))
                {
                    view.UnhideElements([elementId]);
                }
            }
        }
        else if (key.StartsWith("category:", StringComparison.Ordinal))
        {
            var categoryId = new ElementId(long.Parse(key.Split(':')[1], CultureInfo.InvariantCulture));
            view.SetCategoryOverrides(categoryId, Load((JsonObject)state["ogs"]!));
            if (view.CanCategoryBeHidden(categoryId))
            {
                view.SetCategoryHidden(categoryId, (bool)state["hidden"]!);
            }
        }
        else if (key.StartsWith("workset:", StringComparison.Ordinal))
        {
            var worksetId = new WorksetId(int.Parse(key.Split(':')[1], CultureInfo.InvariantCulture));
            view.SetWorksetVisibility(worksetId, (WorksetVisibility)(int)state["visibility"]!);
        }
        else if (key == ViewRangeKey && view is ViewPlan plan)
        {
            PlanViewRange range = plan.GetViewRange();
            var planes = (JsonArray)state["planes"]!;
            for (int i = 0; i < Planes.Count; i++)
            {
                var saved = (JsonObject)planes[i]!;
                long level = (long)saved["level"]!;
                range.SetLevelId(Planes[i], new ElementId(level));
                range.SetOffset(Planes[i], (double)saved["offset"]!);
            }

            plan.SetViewRange(range);
        }
        else if (key == CropKey)
        {
            BoundingBoxXYZ box = view.CropBox;
            box.Min = Point((JsonArray)state["min"]!);
            box.Max = Point((JsonArray)state["max"]!);
            view.CropBox = box;
            view.CropBoxActive = (bool)state["active"]!;
            view.CropBoxVisible = (bool)state["visible"]!;

            ViewCropRegionShapeManager shapes = view.GetCropRegionShapeManager();
            if (state["shape"] is JsonArray corners)
            {
                var loop = new CurveLoop();
                for (int i = 0; i < corners.Count; i++)
                {
                    loop.Append(Line.CreateBound(Point((JsonArray)corners[i]!), Point((JsonArray)corners[(i + 1) % corners.Count]!)));
                }

                shapes.SetCropShape(loop);
            }
            else if (shapes.CanHaveShape && shapes.ShapeSet)
            {
                shapes.RemoveCropRegionShape();
            }
        }
    }

    internal static void Record<TRequest>(WriteContext<TRequest> context, View view, string key, JsonObject state)
        where TRequest : Contracts.Requests.WriteRequest =>
        context.RecordUndoOperation(new UndoOperation(
            RevitElements.ToInt64(view.Id),
            view.UniqueId,
            UndoOperationKind.RestoreViewGraphics,
            ParameterKey: key,
            ValueKind: UndoValueKind.Text,
            StringValue: state.ToJsonString()));

    private static JsonObject Save(OverrideGraphicSettings o) => new()
    {
        ["plc"] = SaveColor(o.ProjectionLineColor),
        ["plw"] = o.ProjectionLineWeight,
        ["plp"] = Id(o.ProjectionLinePatternId),
        ["clc"] = SaveColor(o.CutLineColor),
        ["clw"] = o.CutLineWeight,
        ["clp"] = Id(o.CutLinePatternId),
        ["sfp"] = Id(o.SurfaceForegroundPatternId),
        ["sfc"] = SaveColor(o.SurfaceForegroundPatternColor),
        ["sfv"] = o.IsSurfaceForegroundPatternVisible,
        ["sbp"] = Id(o.SurfaceBackgroundPatternId),
        ["sbc"] = SaveColor(o.SurfaceBackgroundPatternColor),
        ["sbv"] = o.IsSurfaceBackgroundPatternVisible,
        ["cfp"] = Id(o.CutForegroundPatternId),
        ["cfc"] = SaveColor(o.CutForegroundPatternColor),
        ["cfv"] = o.IsCutForegroundPatternVisible,
        ["cbp"] = Id(o.CutBackgroundPatternId),
        ["cbc"] = SaveColor(o.CutBackgroundPatternColor),
        ["cbv"] = o.IsCutBackgroundPatternVisible,
        ["tr"] = o.Transparency,
        ["ht"] = o.Halftone,
        ["dl"] = (int)o.DetailLevel,
    };

    private static OverrideGraphicSettings Load(JsonObject s)
    {
        var o = new OverrideGraphicSettings();
        if (LoadColor(s["plc"]) is { } plc)
        {
            _ = o.SetProjectionLineColor(plc);
        }

        if ((int)s["plw"]! > 0)
        {
            _ = o.SetProjectionLineWeight((int)s["plw"]!);
        }

        if (PatternId(s["plp"]) is { } plp)
        {
            _ = o.SetProjectionLinePatternId(plp);
        }

        if (LoadColor(s["clc"]) is { } clc)
        {
            _ = o.SetCutLineColor(clc);
        }

        if ((int)s["clw"]! > 0)
        {
            _ = o.SetCutLineWeight((int)s["clw"]!);
        }

        if (PatternId(s["clp"]) is { } clp)
        {
            _ = o.SetCutLinePatternId(clp);
        }

        LoadFill(s, "sf", o.SetSurfaceForegroundPatternId, o.SetSurfaceForegroundPatternColor, o.SetSurfaceForegroundPatternVisible);
        LoadFill(s, "sb", o.SetSurfaceBackgroundPatternId, o.SetSurfaceBackgroundPatternColor, o.SetSurfaceBackgroundPatternVisible);
        LoadFill(s, "cf", o.SetCutForegroundPatternId, o.SetCutForegroundPatternColor, o.SetCutForegroundPatternVisible);
        LoadFill(s, "cb", o.SetCutBackgroundPatternId, o.SetCutBackgroundPatternColor, o.SetCutBackgroundPatternVisible);
        _ = o.SetSurfaceTransparency((int)s["tr"]!);
        _ = o.SetHalftone((bool)s["ht"]!);
        _ = o.SetDetailLevel((ViewDetailLevel)(int)s["dl"]!);
        return o;
    }

    private static void LoadFill(
        JsonObject s,
        string prefix,
        Func<ElementId, OverrideGraphicSettings> setPattern,
        Func<Color, OverrideGraphicSettings> setColor,
        Func<bool, OverrideGraphicSettings> setVisible)
    {
        if (PatternId(s[prefix + "p"]) is { } pattern)
        {
            _ = setPattern(pattern);
        }

        if (LoadColor(s[prefix + "c"]) is { } color)
        {
            _ = setColor(color);
        }

        _ = setVisible((bool)s[prefix + "v"]!);
    }

    private static JsonArray? SaveColor(Color color) =>
        color is { IsValid: true } ? new JsonArray((int)color.Red, (int)color.Green, (int)color.Blue) : null;

    private static Color? LoadColor(JsonNode? node) =>
        node is JsonArray { Count: 3 } rgb ? new Color((byte)(int)rgb[0]!, (byte)(int)rgb[1]!, (byte)(int)rgb[2]!) : null;

    private static ElementId? PatternId(JsonNode? node) =>
        node is not null && (long)node > 0 ? new ElementId((long)node) : null;

    private static XYZ Point(JsonArray a) => new((double)a[0]!, (double)a[1]!, (double)a[2]!);

    private static long Id(ElementId id) => RevitElements.ToInt64(id);

    private static Color ToColor(string text, string parameterName)
    {
        HexColor parsed = HexColor.Parse(text, parameterName);
        return new Color(parsed.Red, parsed.Green, parsed.Blue);
    }

    private static int Weight(int weight, string parameterName) =>
        weight is >= 1 and <= 16
            ? weight
            : throw new BimproxyException(ErrorCodes.InvalidArguments, "'" + parameterName + "' must be between 1 and 16.", "Pass a Revit line weight, for example 5.");

    private static ElementId SolidFill(Document document)
    {
        // The name of the solid fill depends on the Revit language, so it is found by its property.
        using var collector = new FilteredElementCollector(document);
        FillPatternElement? solid = collector
            .OfClass(typeof(FillPatternElement))
            .Cast<FillPatternElement>()
            .FirstOrDefault(p => p.GetFillPattern() is { IsSolidFill: true, Target: FillPatternTarget.Drafting });
        return solid?.Id ?? throw new BimproxyException(
            ErrorCodes.InvalidArguments,
            "The model has no solid fill pattern.",
            "Use line colours instead of fill colours.");
    }
}
