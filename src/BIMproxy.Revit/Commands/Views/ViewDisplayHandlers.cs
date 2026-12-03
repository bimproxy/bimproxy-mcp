// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Annotation;
using BIMproxy.Contracts.Tools.Views;
using BIMproxy.Core.Content;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Privacy;
using BIMproxy.Revit.Commands.Structural;
using BIMproxy.Revit.Commands.Walls;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Naming;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Views;

/// <summary>Handler for <c>override_graphics</c> (views, Write): per element or per category overrides and visibility in a view.</summary>
public sealed class OverrideGraphicsHandler : RevitWriteHandler<OverrideGraphicsRequest, OverrideGraphicsResult>
{
    private readonly ModelTextFactory _text;
    private readonly CategoryCatalog _categories;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    /// <param name="text">Model text factory.</param>
    /// <param name="categories">Category catalog.</param>
    public OverrideGraphicsHandler(ToolHandlerServices services, ModelTextFactory text, CategoryCatalog categories)
        : base(services)
    {
        _text = text ?? throw new ArgumentNullException(nameof(text));
        _categories = categories ?? throw new ArgumentNullException(nameof(categories));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => ViewGraphicsTools.OverrideGraphics;

    /// <inheritdoc />
    protected override JsonTypeInfo<OverrideGraphicsRequest> RequestTypeInfo => ContractsJsonContext.Default.OverrideGraphicsRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<WriteResult<OverrideGraphicsResult>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseWriteResultOverrideGraphicsResult;

    /// <inheritdoc />
    protected override WritePlan Plan(WriteContext<OverrideGraphicsRequest> context)
    {
        Prepared prepared = Prepare(context.Document.Document, context.Request);
        return new WritePlan(
            0,
            1,
            0,
            DeletedElementKinds.None,
            string.Format(
                CultureInfo.InvariantCulture,
                "Change the graphics of {0} elements and {1} categories in 1 view.",
                prepared.Elements.Count,
                prepared.Categories.Count));
    }

    /// <inheritdoc />
    protected override OverrideGraphicsResult Apply(WriteContext<OverrideGraphicsRequest> context)
    {
        Document document = context.Document.Document;
        OverrideGraphicsRequest request = context.Request;
        Prepared prepared = Prepare(document, request);
        View view = prepared.View;
        bool changeOverrides = request.Reset == true || request.Overrides is not null;

        context.Transaction("BIMproxy: override graphics", () =>
        {
            var toHide = new List<ElementId>();
            var toShow = new List<ElementId>();
            foreach (Element element in prepared.Elements)
            {
                ViewGraphicsSupport.RecordElement(context, view, element);
                if (changeOverrides)
                {
                    OverrideGraphicSettings current = request.Reset == true ? new OverrideGraphicSettings() : view.GetElementOverrides(element.Id);

                    // View.SetElementOverrides: since Revit 2014.
                    view.SetElementOverrides(element.Id, ViewGraphicsSupport.Merge(document, current, request.Overrides));
                }

                if (request.Visible == false && !element.IsHidden(view))
                {
                    toHide.Add(element.Id);
                }
                else if (request.Visible == true && element.IsHidden(view))
                {
                    toShow.Add(element.Id);
                }
            }

            // View.HideElements and UnhideElements: since Revit 2013.
            if (toHide.Count > 0)
            {
                view.HideElements(toHide);
            }

            if (toShow.Count > 0)
            {
                view.UnhideElements(toShow);
            }

            foreach (Category category in prepared.Categories)
            {
                ViewGraphicsSupport.RecordCategory(context, view, category);
                if (changeOverrides)
                {
                    OverrideGraphicSettings current = request.Reset == true ? new OverrideGraphicSettings() : view.GetCategoryOverrides(category.Id);

                    // View.SetCategoryOverrides: since Revit 2014.
                    view.SetCategoryOverrides(category.Id, ViewGraphicsSupport.Merge(document, current, request.Overrides));
                }

                if (request.Visible is { } visible)
                {
                    // View.SetCategoryHidden: since Revit 2018.
                    view.SetCategoryHidden(category.Id, !visible);
                }
            }
        });

        context.RecordModified(view);
        return new OverrideGraphicsResult(RevitElements.ToRef(view), prepared.Elements.Count, ViewGraphicsSupport.ToRefs(prepared.Categories, _text));
    }

    private Prepared Prepare(Document document, OverrideGraphicsRequest request)
    {
        View view = ViewWriteHelpers.ResolveView(document, request.ViewId, allowTemplates: true);
        List<Element> elements = ViewGraphicsSupport.ResolveElements(document, request.ElementIds, "elementIds");
        List<Category> categories = ViewGraphicsSupport.ResolveCategories(document, _categories, request.Categories, "categories");
        if (elements.Count == 0 && categories.Count == 0)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "Pass 'elementIds', 'categories' or both.", "For example categories: ['OST_Doors'].");
        }

        if (request.Overrides is null && request.Visible is null && request.Reset != true)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "Nothing to change.", "Pass 'overrides', 'visible' or 'reset': true.");
        }

        ViewGraphicsSupport.Validate(request.Overrides);
        if (view.IsTemplate && elements.Count > 0)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "A view template has no elements.", "Pass 'categories' only, or a real view.");
        }

        if (!view.AreGraphicsOverridesAllowed())
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "This view does not accept graphic overrides.", "Use a plan, section, elevation or 3D view.");
        }

        foreach (Category category in categories)
        {
            BuiltInParameter controlled = category.CategoryType == CategoryType.Annotation
                ? BuiltInParameter.VIS_GRAPHICS_ANNOTATION
                : BuiltInParameter.VIS_GRAPHICS_MODEL;
            ViewGraphicsSupport.EnsureNotControlledByTemplate(document, view, controlled, "category visibility and graphics");

            // View.IsCategoryOverridable: since Revit 2014; CanCategoryBeHidden: since 2018.
            if ((request.Overrides is not null || request.Reset == true) && !view.IsCategoryOverridable(category.Id))
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "The graphics of a category cannot be overridden in this view.",
                    "Remove it from 'categories'.",
                    ErrorDetails.Technical(("category", category.BuiltInCategory.ToString())));
            }

            if (request.Visible is not null && !view.CanCategoryBeHidden(category.Id))
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "A category cannot be hidden in this view.",
                    "Remove it from 'categories', or omit 'visible'.",
                    ErrorDetails.Technical(("category", category.BuiltInCategory.ToString())));
            }
        }

        if (request.Visible == false)
        {
            // Element.CanBeHidden: since Revit 2014.
            Element? locked = elements.FirstOrDefault(e => !e.CanBeHidden(view));
            if (locked is not null)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "An element cannot be hidden in this view.",
                    "Remove it from 'elementIds'.",
                    ErrorDetails.Technical(("id", RevitElements.ToInt64(locked.Id).ToString(CultureInfo.InvariantCulture))));
            }
        }

        return new Prepared(view, elements, categories);
    }

    private sealed record Prepared(View View, List<Element> Elements, List<Category> Categories);
}

/// <summary>Handler for <c>set_view_range</c> (views, Write).</summary>
public sealed class SetViewRangeHandler : RevitWriteHandler<SetViewRangeRequest, SetViewRangeResult>
{
    private const double MaxOffsetMetres = 1000;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    public SetViewRangeHandler(ToolHandlerServices services)
        : base(services)
    {
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => ViewGraphicsTools.SetViewRange;

    /// <inheritdoc />
    protected override JsonTypeInfo<SetViewRangeRequest> RequestTypeInfo => ContractsJsonContext.Default.SetViewRangeRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<WriteResult<SetViewRangeResult>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseWriteResultSetViewRangeResult;

    /// <inheritdoc />
    protected override UnitsInfo? Units => UnitsInfo.MetresProject;

    /// <inheritdoc />
    protected override WritePlan Plan(WriteContext<SetViewRangeRequest> context)
    {
        _ = Prepare(context.Document.Document, context.Request);
        return new WritePlan(0, 1, 0, DeletedElementKinds.None, "Set the view range of 1 plan.");
    }

    /// <inheritdoc />
    protected override SetViewRangeResult Apply(WriteContext<SetViewRangeRequest> context)
    {
        Document document = context.Document.Document;
        (ViewPlan plan, PlanViewRange range) = Prepare(document, context.Request);
        context.Transaction("BIMproxy: set view range", () =>
        {
            ViewGraphicsSupport.RecordViewRange(context, plan);
            try
            {
                // ViewPlan.SetViewRange: since Revit 2014.
                plan.SetViewRange(range);
            }
            catch (Autodesk.Revit.Exceptions.ArgumentException ex)
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "Revit refused this view range.", "Keep top >= cut >= bottom >= depth.", ex);
            }
        });

        context.RecordModified(plan);
        PlanViewRange after = plan.GetViewRange();
        return new SetViewRangeResult(
            RevitElements.ToRef(plan),
            ToPlane(document, plan, after, PlanViewPlane.TopClipPlane),
            ToPlane(document, plan, after, PlanViewPlane.CutPlane),
            ToPlane(document, plan, after, PlanViewPlane.BottomClipPlane),
            ToPlane(document, plan, after, PlanViewPlane.ViewDepthPlane));
    }

    private static ViewRangePlane ToPlane(Document document, ViewPlan plan, PlanViewRange range, PlanViewPlane plane)
    {
        ElementId levelId = range.GetLevelId(plane);
        Level? level = document.GetElement(levelId) as Level ?? (levelId == PlanViewRange.Current ? plan.GenLevel : null);
        return new ViewRangePlane(level is null ? null : RevitElements.ToRef(level), WallSupport.FeetToRoundedMetres(range.GetOffset(plane)));
    }

    private static (ViewPlan Plan, PlanViewRange Range) Prepare(Document document, SetViewRangeRequest request)
    {
        View view = ViewWriteHelpers.ResolveView(document, request.ViewId, allowTemplates: true);
        if (view is not ViewPlan plan)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "A view range only exists on plans.", "Pass a floor, ceiling, structural or area plan from list_views.");
        }

        ViewGraphicsSupport.EnsureNotControlledByTemplate(document, plan, BuiltInParameter.PLAN_VIEW_RANGE, "view range");
        double?[] offsets = [request.Top, request.Cut, request.Bottom, request.Depth];
        if (offsets.All(o => o is null))
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "Nothing to change.", "Pass at least one of 'top', 'cut', 'bottom' or 'depth'.");
        }

        ElementId levelId = plan.GenLevel?.Id ?? PlanViewRange.Current;
        PlanViewRange range = plan.GetViewRange();
        for (int i = 0; i < offsets.Length; i++)
        {
            if (offsets[i] is not { } metres)
            {
                continue;
            }

            if (double.IsNaN(metres) || double.IsInfinity(metres) || Math.Abs(metres) > MaxOffsetMetres)
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "A view range offset is not a number between -1000 and 1000 m.", "Pass offsets in metres from the plan's level.");
            }

            range.SetLevelId(ViewGraphicsSupport.Planes[i], levelId);
            range.SetOffset(ViewGraphicsSupport.Planes[i], WallSupport.MetresToFeet(metres));
        }

        if (!plan.IsTemplate)
        {
            // ViewPlan.CheckPlanViewRangeValidity: since Revit 2023.
            IList<PlanViewRangeError> errors = plan.CheckPlanViewRangeValidity(range);
            if (errors.Count > 0)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "The view range planes are not in order (" + string.Join(", ", errors) + ").",
                    "Keep top >= cut >= bottom >= depth, measured from the plan's level.");
            }
        }

        return (plan, range);
    }
}

/// <summary>Handler for <c>set_crop_region</c> (views, Write).</summary>
public sealed class SetCropRegionHandler : RevitWriteHandler<SetCropRegionRequest, SetCropRegionResult>
{
    private const double DefaultMarginMetres = 1;
    private const double MaxMarginMetres = 50;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    public SetCropRegionHandler(ToolHandlerServices services)
        : base(services)
    {
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => ViewGraphicsTools.SetCropRegion;

    /// <inheritdoc />
    protected override JsonTypeInfo<SetCropRegionRequest> RequestTypeInfo => ContractsJsonContext.Default.SetCropRegionRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<WriteResult<SetCropRegionResult>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseWriteResultSetCropRegionResult;

    /// <inheritdoc />
    protected override UnitsInfo? Units => UnitsInfo.MetresProject;

    /// <inheritdoc />
    protected override WritePlan Plan(WriteContext<SetCropRegionRequest> context)
    {
        _ = Prepare(context.Document.Document, context.Request);
        return new WritePlan(0, 1, 0, DeletedElementKinds.None, "Set the crop region of 1 view.");
    }

    /// <inheritdoc />
    protected override SetCropRegionResult Apply(WriteContext<SetCropRegionRequest> context)
    {
        Document document = context.Document.Document;
        SetCropRegionRequest request = context.Request;
        (View view, (XYZ Min, XYZ Max)? rectangle) = Prepare(document, request);
        context.Transaction("BIMproxy: set crop region", () =>
        {
            ViewGraphicsSupport.RecordCrop(context, view);
            try
            {
                // View.CropBox, CropBoxActive and CropBoxVisible: since Revit 2013.
                if (rectangle is { } rect)
                {
                    BoundingBoxXYZ box = view.CropBox;
                    box.Min = new XYZ(rect.Min.X, rect.Min.Y, box.Min.Z);
                    box.Max = new XYZ(rect.Max.X, rect.Max.Y, box.Max.Z);
                    view.CropBox = box;
                }

                if ((request.Active ?? (rectangle is null ? (bool?)null : true)) is { } active)
                {
                    view.CropBoxActive = active;
                }

                if (request.Visible is { } visible)
                {
                    view.CropBoxVisible = visible;
                }
            }
            catch (Autodesk.Revit.Exceptions.ArgumentException ex)
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "Revit refused this crop region.", "Pass a larger rectangle, or check that the view can be cropped.", ex);
            }
            catch (Autodesk.Revit.Exceptions.InvalidOperationException ex)
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "This view cannot be cropped.", "Use a plan, section, elevation or 3D view.", ex);
            }
        });

        context.RecordModified(view);
        PlanPoint? min = null;
        PlanPoint? max = null;
        if (view is ViewPlan)
        {
            BoundingBoxXYZ box = view.CropBox;
            var corners = new[]
            {
                box.Transform.OfPoint(box.Min),
                box.Transform.OfPoint(new XYZ(box.Max.X, box.Min.Y, box.Min.Z)),
                box.Transform.OfPoint(new XYZ(box.Min.X, box.Max.Y, box.Min.Z)),
                box.Transform.OfPoint(new XYZ(box.Max.X, box.Max.Y, box.Min.Z)),
            }.Select(p => StructureSupport.ToProject(document, p)).ToList();
            min = new PlanPoint(corners.Min(c => c.X), corners.Min(c => c.Y));
            max = new PlanPoint(corners.Max(c => c.X), corners.Max(c => c.Y));
        }

        return new SetCropRegionResult(RevitElements.ToRef(view), view.CropBoxActive, view.CropBoxVisible, min, max);
    }

    private static (View View, (XYZ Min, XYZ Max)? Rectangle) Prepare(Document document, SetCropRegionRequest request)
    {
        View view = ViewWriteHelpers.ResolveView(document, request.ViewId, allowTemplates: false);
        if (view.get_Parameter(BuiltInParameter.VIEWER_CROP_REGION) is null)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "This view has no crop region.", "Use a plan, section, elevation or 3D view.");
        }

        bool hasCorners = request.Min is not null || request.Max is not null;
        bool hasElements = request.ElementIds is { Count: > 0 };
        if (hasCorners && hasElements)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "Pass either 'min'/'max' or 'elementIds', not both.", "Choose one way to give the rectangle.");
        }

        if (!hasCorners && !hasElements && request.Active is null && request.Visible is null)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "Nothing to change.", "Pass a rectangle, 'active' or 'visible'.");
        }

        if (!hasCorners && !hasElements)
        {
            return (view, null);
        }

        if (view is not ViewPlan)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "A crop rectangle can only be given for a plan.", "For other views pass only 'active' or 'visible'.");
        }

        List<XYZ> points;
        if (hasCorners)
        {
            if (request.Min is not { } lo || request.Max is not { } hi)
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "Pass both 'min' and 'max'.", "For example min {x: 0, y: 0} and max {x: 20, y: 15}.");
            }

            if (hi.X - lo.X < 0.1 || hi.Y - lo.Y < 0.1)
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "'max' must be at least 0.1 m above and to the right of 'min'.", "Pass the lower-left corner in 'min' and the upper-right one in 'max'.");
            }

            points =
            [
                StructureSupport.ToInternal(document, lo.X, lo.Y, 0),
                StructureSupport.ToInternal(document, hi.X, lo.Y, 0),
                StructureSupport.ToInternal(document, lo.X, hi.Y, 0),
                StructureSupport.ToInternal(document, hi.X, hi.Y, 0),
            ];
        }
        else
        {
            double margin = request.Margin ?? DefaultMarginMetres;
            if (double.IsNaN(margin) || margin < 0 || margin > MaxMarginMetres)
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "'margin' must be between 0 and 50 m.", "Pass for example 1.");
            }

            points = [];
            double m = WallSupport.MetresToFeet(margin);
            foreach (Element element in ViewGraphicsSupport.ResolveElements(document, request.ElementIds, "elementIds"))
            {
                // Element.get_BoundingBox(null): model extents, since Revit 2013.
                if (element.get_BoundingBox(null) is not { } bounds)
                {
                    continue;
                }

                points.Add(new XYZ(bounds.Min.X - m, bounds.Min.Y - m, 0));
                points.Add(new XYZ(bounds.Max.X + m, bounds.Min.Y - m, 0));
                points.Add(new XYZ(bounds.Min.X - m, bounds.Max.Y + m, 0));
                points.Add(new XYZ(bounds.Max.X + m, bounds.Max.Y + m, 0));
            }

            if (points.Count == 0)
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "None of 'elementIds' has a geometry to fit.", "Pass model elements such as walls or rooms.");
            }
        }

        Transform toView = view.CropBox.Transform.Inverse;
        List<XYZ> local = points.Select(p => toView.OfPoint(p)).ToList();
        return (view, (
            new XYZ(local.Min(p => p.X), local.Min(p => p.Y), 0),
            new XYZ(local.Max(p => p.X), local.Max(p => p.Y), 0)));
    }
}
