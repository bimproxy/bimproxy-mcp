// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Globalization;
using System.Linq;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Views;
using BIMproxy.Core.Content;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Privacy;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Tools;
using BIMproxy.Revit.Vision;

namespace BIMproxy.Revit.Commands.Views;

/// <summary>
/// Handler for <c>create_view</c> (core, Write): creates a floor plan, ceiling plan, elevation, or 3D view,
/// sets it to the latest project phase, and optionally applies a view template and scale.
/// </summary>
public sealed class CreateViewHandler : RevitWriteHandler<CreateViewRequest, CreateViewResult>
{
    private const int DefaultElevationScale = 100;
    private const string ScaleControlledByTemplateWarning = "scale_controlled_by_template";

    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    /// <param name="text">Model text factory.</param>
    public CreateViewHandler(ToolHandlerServices services, ModelTextFactory text)
        : base(services)
    {
        _text = text ?? throw new ArgumentNullException(nameof(text));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => CreateViewTool.Descriptor;

    /// <inheritdoc />
    protected override JsonTypeInfo<CreateViewRequest> RequestTypeInfo => ContractsJsonContext.Default.CreateViewRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<WriteResult<CreateViewResult>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseWriteResultCreateViewResult;

    /// <inheritdoc />
    protected override WritePlan Plan(WriteContext<CreateViewRequest> context)
    {
        CreateViewRequest request = context.Request;
        Document document = context.Document.Document;

        (string kind, ViewFamily viewFamily, ViewType expectedViewType) = ParseKind(request.Kind);
        string name = ViewWriteHelpers.ValidateViewName(request.Name);
        ViewWriteHelpers.ValidateOptionalScale(request.Scale);
        ViewWriteHelpers.EnsureUniqueViewName(document, expectedViewType, isTemplate: false, name);

        _ = ResolveViewFamilyType(document, viewFamily);

        if (IsPlanKind(kind))
        {
            _ = ResolveLevel(document, request.LevelId);
        }
        else if (request.LevelId is not null)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'levelId' is only valid for 'floorPlan' and 'ceilingPlan' views.",
                "Omit 'levelId' when creating an 'elevation' or 'threeD' view.");
        }

        if (viewFamily == ViewFamily.Elevation)
        {
            _ = ResolveElevationHostPlan(document);
        }

        if (request.TemplateId is { } templateId)
        {
            _ = ViewWriteHelpers.ResolveViewTemplate(document, templateId);
        }

        int createCount = viewFamily == ViewFamily.Elevation ? 2 : 1;
        return new WritePlan(
            CreateCount: createCount,
            ModifyCount: 0,
            DeleteCount: 0,
            DeletedKinds: DeletedElementKinds.None,
            Summary: string.Format(CultureInfo.InvariantCulture, "Create {0} view.", kind));
    }

    /// <inheritdoc />
    protected override CreateViewResult Apply(WriteContext<CreateViewRequest> context)
    {
        CreateViewRequest request = context.Request;
        Document document = context.Document.Document;

        (string kind, ViewFamily viewFamily, _) = ParseKind(request.Kind);
        string name = ViewWriteHelpers.ValidateViewName(request.Name);
        ViewFamilyType viewFamilyType = ResolveViewFamilyType(document, viewFamily);
        Level? level = IsPlanKind(kind) ? ResolveLevel(document, request.LevelId) : null;
        ViewPlan? hostPlan = viewFamily == ViewFamily.Elevation ? ResolveElevationHostPlan(document) : null;
        View? template = request.TemplateId is { } templateId
            ? ViewWriteHelpers.ResolveViewTemplate(document, templateId)
            : null;

        bool scaleOverriddenByTemplate = false;
        bool defaultTemplateRemoved = false;
        (View CreatedView, ElevationMarker? Marker) created = context.Transaction("BIMproxy: create view", () =>
        {
            ElevationMarker? marker = null;
            View view = viewFamily switch
            {
                // ViewPlan.Create: since Revit 2013.
                ViewFamily.FloorPlan or ViewFamily.CeilingPlan => ViewPlan.Create(document, viewFamilyType.Id, level!.Id),

                // View3D.CreateIsometric: since Revit 2013.
                ViewFamily.ThreeDimensional => View3D.CreateIsometric(document, viewFamilyType.Id),

                ViewFamily.Elevation => CreateElevation(document, viewFamilyType.Id, hostPlan!, request.Scale ?? DefaultElevationScale, out marker),

                _ => throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "Unsupported view kind.",
                    "Use 'floorPlan', 'ceilingPlan', 'elevation', or 'threeD'."),
            };

            ViewWriteHelpers.SetViewName(view, name);
            VisionViews.ShowLatestPhase(document, view);

            if (request.Scale is { } requestedScale)
            {
                // A template applied automatically by the view type (not requested) must not silently override an
                // explicit scale: it is removed and reported.
                if (!TrySetScale(view, requestedScale)
                    && template is null
                    && view.ViewTemplateId != ElementId.InvalidElementId)
                {
                    view.ViewTemplateId = ElementId.InvalidElementId;
                    defaultTemplateRemoved = true;
                    _ = TrySetScale(view, requestedScale);
                }

                if (view.Scale != requestedScale)
                {
                    scaleOverriddenByTemplate = true;
                }
            }

            if (template is not null)
            {
                // View.IsValidViewTemplate / View.ViewTemplateId: since Revit 2013.
                if (!view.IsValidViewTemplate(template.Id))
                {
                    throw new BimproxyException(
                        ErrorCodes.InvalidArguments,
                        "The specified view template is not compatible with this view type.",
                        "Choose a view template matching the requested view kind (call list_views with includeTemplates: true), or omit 'templateId'.");
                }

                view.ViewTemplateId = template.Id;
                if (request.Scale is { } rs && view.Scale != rs)
                {
                    scaleOverriddenByTemplate = true;
                }
            }

            return (view, marker);
        });

        if (defaultTemplateRemoved)
        {
            context.Warn(
                "default_template_removed",
                "The view template applied by default to this view type controlled the scale; it was removed so the requested scale applies. Pass 'templateId' to keep a template.");
        }

        if (scaleOverriddenByTemplate)
        {
            context.Warn(
                ScaleControlledByTemplateWarning,
                "The requested scale could not be applied or was overridden because the assigned view template controls view scale.");
        }

        if (created.Marker is not null)
        {
            context.RecordCreated(created.Marker);
        }

        View createdView = created.CreatedView;
        context.RecordCreated(createdView);
        context.RecordChange(
            createdView.Id,
            "name",
            before: null,
            after: ParameterData.FromText(_text.Create(createdView.Name, DataClass.FreeText)));

        if (ViewWriteHelpers.GetScale(createdView) is { } finalScale)
        {
            context.RecordChange(createdView.Id, "scale", before: null, after: ParameterData.FromInteger(finalScale));
        }

        ElementRef? templateRef = ViewWriteHelpers.GetTemplateRef(document, createdView);
        if (templateRef is not null)
        {
            context.RecordChange(createdView.Id, "viewTemplateId", before: null, after: ParameterData.FromElement(templateRef));
        }

        return new CreateViewResult(ViewWriteHelpers.ToViewInfo(createdView, _text), templateRef);
    }

    private static ViewSection CreateElevation(
        Document document,
        ElementId viewFamilyTypeId,
        ViewPlan hostPlan,
        int initialScale,
        out ElevationMarker marker)
    {
        XYZ origin = ElevationOriginFor(document, hostPlan);

        // ElevationMarker.CreateElevationMarker / MaximumViewCount / CreateElevation: since Revit 2013.
        marker = ElevationMarker.CreateElevationMarker(document, viewFamilyTypeId, origin, initialScale);
        if (marker.MaximumViewCount <= 0)
        {
            throw new BimproxyException(
                ErrorCodes.RevitFailure,
                "The elevation marker type in this model cannot host any elevation views.",
                "Check the model's elevation ViewFamilyType configuration in Revit.");
        }

        return marker.CreateElevation(document, hostPlan.Id, 0);
    }

    private static XYZ ElevationOriginFor(Document document, ViewPlan hostPlan)
    {
        double z = hostPlan.GenLevel?.Elevation ?? BasePoint.GetProjectBasePoint(document).Position.Z;
        if (hostPlan.CropBoxActive && hostPlan.CropBox is { } crop)
        {
            XYZ localCenter = (crop.Min + crop.Max) * 0.5;
            XYZ worldCenter = crop.Transform.OfPoint(localCenter);
            return new XYZ(worldCenter.X, worldCenter.Y, z);
        }

        XYZ basePoint = BasePoint.GetProjectBasePoint(document).Position;
        return new XYZ(basePoint.X, basePoint.Y, z);
    }

    /// <summary>Sets the scale of a view; returns false when Revit refuses it (scale controlled by a template).</summary>
    /// <param name="view">The view.</param>
    /// <param name="scale">Scale denominator.</param>
    /// <returns>True when the view now has this scale.</returns>
    private static bool TrySetScale(View view, int scale)
    {
        try
        {
            // View.Scale setter: since Revit 2013; throws when a view template controls the scale.
            view.Scale = scale;
        }
        catch (Autodesk.Revit.Exceptions.InvalidOperationException)
        {
            return false;
        }
        catch (Autodesk.Revit.Exceptions.ArgumentException)
        {
            return false;
        }

        return view.Scale == scale;
    }

    private static (string Kind, ViewFamily Family, ViewType ViewType) ParseKind(string? raw) => raw switch
    {
        CreateViewKinds.FloorPlan => (CreateViewKinds.FloorPlan, ViewFamily.FloorPlan, ViewType.FloorPlan),
        CreateViewKinds.CeilingPlan => (CreateViewKinds.CeilingPlan, ViewFamily.CeilingPlan, ViewType.CeilingPlan),
        CreateViewKinds.Elevation => (CreateViewKinds.Elevation, ViewFamily.Elevation, ViewType.Elevation),
        CreateViewKinds.ThreeD => (CreateViewKinds.ThreeD, ViewFamily.ThreeDimensional, ViewType.ThreeD),
        _ => throw new BimproxyException(
            ErrorCodes.InvalidArguments,
            "'kind' is not a supported view kind.",
            "Pass one of: 'floorPlan', 'ceilingPlan', 'elevation', or 'threeD'.",
            ErrorDetails.Technical(("validValues", "floorPlan, ceilingPlan, elevation, threeD"))),
    };

    private static bool IsPlanKind(string kind) =>
        kind is CreateViewKinds.FloorPlan or CreateViewKinds.CeilingPlan;

    private static Level ResolveLevel(Document document, long? levelId)
    {
        if (levelId is null)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'levelId' is required when creating a floorPlan or ceilingPlan view.",
                "Call list_levels and pass a valid level id in 'levelId'.");
        }

        if (levelId.Value <= 0 || document.GetElement(new ElementId(levelId.Value)) is not Level level)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'levelId' does not correspond to a level in this document.",
                "Call list_levels to find valid level ids.");
        }

        return level;
    }

    private static ViewFamilyType ResolveViewFamilyType(Document document, ViewFamily family)
    {
        using var collector = new FilteredElementCollector(document);
        ViewFamilyType? match = collector
            .OfClass(typeof(ViewFamilyType))
            .Cast<ViewFamilyType>()
            .Where(t => t.ViewFamily == family)
            .OrderBy(t => RevitElements.ToInt64(t.Id))
            .FirstOrDefault();

        return match ?? throw new BimproxyException(
            ErrorCodes.InvalidArguments,
            string.Format(CultureInfo.InvariantCulture, "The document has no ViewFamilyType for '{0}'.", family),
            "Load or configure the corresponding view family type in the Revit project before creating this kind of view.");
    }

    private static ViewPlan ResolveElevationHostPlan(Document document)
    {
        using var collector = new FilteredElementCollector(document);
        var plans = collector
            .OfClass(typeof(ViewPlan))
            .Cast<ViewPlan>()
            .Where(v => !v.IsTemplate && !ViewWriteHelpers.IsExcludedViewType(v.ViewType))
            .ToList();

        ViewPlan? preferred = plans
            .Where(v => v.ViewType == ViewType.FloorPlan)
            .OrderBy(v => v.GenLevel?.Elevation ?? double.MaxValue)
            .ThenBy(v => RevitElements.ToInt64(v.Id))
            .FirstOrDefault()
            ?? plans
                .OrderBy(v => v.GenLevel?.Elevation ?? double.MaxValue)
                .ThenBy(v => RevitElements.ToInt64(v.Id))
                .FirstOrDefault();

        return preferred ?? throw new BimproxyException(
            ErrorCodes.InvalidArguments,
            "Cannot create an elevation view because the document has no plan view to host the elevation marker.",
            "Create a floorPlan view first, then retry creating the elevation view.");
    }
}
