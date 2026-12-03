// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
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
using BIMproxy.Revit.Naming;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Views;

/// <summary>Handler for <c>set_view_properties</c> (views, Write): scale, detail level, style, phase, categories and 3D setup of several views.</summary>
public sealed class SetViewPropertiesHandler : RevitWriteHandler<SetViewPropertiesRequest, SetViewPropertiesResult>
{
    private const int MaxViews = 100;
    private const int MaxCategories = 50;

    private readonly ModelTextFactory _text;
    private readonly CategoryCatalog _categories;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    /// <param name="text">Model text factory.</param>
    /// <param name="categories">Category catalog.</param>
    public SetViewPropertiesHandler(ToolHandlerServices services, ModelTextFactory text, CategoryCatalog categories)
        : base(services)
    {
        _text = text ?? throw new ArgumentNullException(nameof(text));
        _categories = categories ?? throw new ArgumentNullException(nameof(categories));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => ViewSetupTools.SetViewProperties;

    /// <inheritdoc />
    protected override JsonTypeInfo<SetViewPropertiesRequest> RequestTypeInfo => ContractsJsonContext.Default.SetViewPropertiesRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<WriteResult<SetViewPropertiesResult>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseWriteResultSetViewPropertiesResult;

    /// <inheritdoc />
    protected override UnitsInfo? Units => UnitsInfo.MetresProject;

    /// <inheritdoc />
    protected override WritePlan Plan(WriteContext<SetViewPropertiesRequest> context)
    {
        Prepared prepared = Prepare(context.Document.Document, context.Request);
        return new WritePlan(
            0,
            prepared.Views.Count,
            0,
            DeletedElementKinds.None,
            string.Format(CultureInfo.InvariantCulture, "Change the properties of {0} view(s).", prepared.Views.Count));
    }

    /// <inheritdoc />
    protected override SetViewPropertiesResult Apply(WriteContext<SetViewPropertiesRequest> context)
    {
        Document document = context.Document.Document;
        SetViewPropertiesRequest request = context.Request;
        Prepared prepared = Prepare(document, request);
        var results = new List<ViewPropertiesState>(prepared.Views.Count);

        context.Transaction("BIMproxy: set view properties", () =>
        {
            foreach (View view in prepared.Views)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                List<string> changed = ApplyToView(context, view, request, prepared);
                if (changed.Count > 0)
                {
                    context.RecordModified(view);
                }

                results.Add(ToState(view, changed));
            }
        });

        return new SetViewPropertiesResult(results);
    }

    private List<string> ApplyToView(WriteContext<SetViewPropertiesRequest> context, View view, SetViewPropertiesRequest request, Prepared prepared)
    {
        var changed = new List<string>();

        if (request.Scale is { } scale && ViewWriteHelpers.GetScale(view) != scale)
        {
            int before = view.Scale;
            context.RecordUndoViewScale(view);
            Guard(() => view.Scale = scale, "scale");
            changed.Add("scale");
            context.RecordChange(view.Id, "scale", ParameterData.FromInteger(before), ParameterData.FromInteger(view.Scale));
        }

        ViewDetailLevel? detail = request.DetailLevel is null ? null : ViewSetupSupport.ParseDetailLevel(request.DetailLevel);
        DisplayStyle? style = request.VisualStyle is null ? null : ViewSetupSupport.ParseVisualStyle(request.VisualStyle);
        ViewDiscipline? discipline = request.Discipline is null ? null : ViewSetupSupport.ParseDiscipline(request.Discipline);
        bool changeDetail = detail is { } d && view.DetailLevel != d;
        bool changeStyle = style is { } s && view.DisplayStyle != s;
        bool changeDiscipline = discipline is { } c && view.Discipline != c;
        bool changePhase = request.PhaseId is { } phaseId && RevitElements.ToInt64(view.get_Parameter(BuiltInParameter.VIEW_PHASE)!.AsElementId()) != phaseId;
        bool changeFilter = request.PhaseFilterId is { } filterId && RevitElements.ToInt64(view.get_Parameter(BuiltInParameter.VIEW_PHASE_FILTER)!.AsElementId()) != filterId;
        if (changeDetail || changeStyle || changeDiscipline || changePhase || changeFilter)
        {
            ViewSetupSupport.RecordProperties(context, view, changeDetail, changeStyle, changeDiscipline, changePhase, changeFilter);
        }

        if (changeDetail)
        {
            string? beforeText = ViewSetupSupport.FormatDetailLevel(view.DetailLevel);
            Guard(() => view.DetailLevel = detail!.Value, "detailLevel");
            changed.Add("detailLevel");
            RecordText(context, view, "detailLevel", beforeText, ViewSetupSupport.FormatDetailLevel(view.DetailLevel));
        }

        if (changeStyle)
        {
            string beforeText = ViewSetupSupport.FormatVisualStyle(view.DisplayStyle);
            Guard(() => view.DisplayStyle = style!.Value, "visualStyle");
            changed.Add("visualStyle");
            RecordText(context, view, "visualStyle", beforeText, ViewSetupSupport.FormatVisualStyle(view.DisplayStyle));
        }

        if (changeDiscipline)
        {
            string beforeText = view.Discipline.ToString();
            Guard(() => view.Discipline = discipline!.Value, "discipline");
            changed.Add("discipline");
            RecordText(context, view, "discipline", beforeText, view.Discipline.ToString());
        }

        if (changePhase)
        {
            SetElementParameter(view, BuiltInParameter.VIEW_PHASE, request.PhaseId!.Value, "phaseId");
            changed.Add("phaseId");
        }

        if (changeFilter)
        {
            SetElementParameter(view, BuiltInParameter.VIEW_PHASE_FILTER, request.PhaseFilterId!.Value, "phaseFilterId");
            changed.Add("phaseFilterId");
        }

        foreach ((Category category, bool visible) in prepared.Categories)
        {
            // View.GetCategoryHidden and SetCategoryHidden: since Revit 2017 (CanCategoryBeHidden since 2014).
            if (view.GetCategoryHidden(category.Id) == !visible)
            {
                continue;
            }

            ViewGraphicsSupport.RecordCategory(context, view, category);
            view.SetCategoryHidden(category.Id, !visible);
            changed.Add("category:" + category.BuiltInCategory);
        }

        if (view is View3D { IsTemplate: false } view3D)
        {
            bool changeOrientation = prepared.Orientation is not null;
            bool changeBox = request.SectionBox is { } on && view3D.IsSectionBoxActive != on;
            if (changeOrientation || changeBox)
            {
                ViewSetupSupport.RecordView3D(context, view3D, changeOrientation, changeBox);
            }

            if (changeOrientation)
            {
                // View3D.SetOrientation: since Revit 2013.
                Guard(() => view3D.SetOrientation(prepared.Orientation!), "orientation");
                changed.Add("orientation");
            }

            if (changeBox)
            {
                // View3D.IsSectionBoxActive: since Revit 2013.
                view3D.IsSectionBoxActive = request.SectionBox!.Value;
                changed.Add("sectionBox");
            }
        }

        return changed;
    }

    private static void SetElementParameter(View view, BuiltInParameter parameterId, long elementId, string name)
    {
        Parameter parameter = view.get_Parameter(parameterId)!;
        bool ok;
        try
        {
            ok = !parameter.IsReadOnly && parameter.Set(new ElementId(elementId));
        }
        catch (Autodesk.Revit.Exceptions.ArgumentException ex)
        {
            throw Refused(name, ex);
        }

        if (!ok)
        {
            throw Refused(name, null);
        }
    }

    private static void Guard(Action change, string name)
    {
        try
        {
            change();
        }
        catch (Autodesk.Revit.Exceptions.ArgumentException ex)
        {
            throw Refused(name, ex);
        }
        catch (Autodesk.Revit.Exceptions.InvalidOperationException ex)
        {
            throw Refused(name, ex);
        }
    }

    private static BimproxyException Refused(string name, Exception? inner)
    {
        const string hint = "Check that the view type supports this setting (for example a plan has no realistic style), or leave it out.";
        string message = "Revit refused to change '" + name + "' on this view.";
        return inner is null
            ? new BimproxyException(ErrorCodes.InvalidArguments, message, hint)
            : new BimproxyException(ErrorCodes.InvalidArguments, message, hint, inner);
    }

    private void RecordText(WriteContext<SetViewPropertiesRequest> context, View view, string field, string? before, string? after) =>
        context.RecordChange(
            view.Id,
            field,
            before is null ? null : ParameterData.FromText(_text.Create(before, DataClass.Technical)),
            after is null ? null : ParameterData.FromText(_text.Create(after, DataClass.Technical)));

    private static ViewPropertiesState ToState(View view, List<string> changed)
    {
        bool hasDetail = view.get_Parameter(BuiltInParameter.VIEW_DETAIL_LEVEL) is not null;
        bool hasStyle = view.get_Parameter(BuiltInParameter.MODEL_GRAPHICS_STYLE) is not null;
        return new ViewPropertiesState(
            RevitElements.ToRef(view),
            ViewWriteHelpers.GetScale(view),
            hasDetail ? ViewSetupSupport.FormatDetailLevel(view.DetailLevel) : null,
            hasStyle ? ViewSetupSupport.FormatVisualStyle(view.DisplayStyle) : null,
            view is View3D { IsTemplate: false } view3D ? view3D.IsSectionBoxActive : null,
            changed);
    }

    private Prepared Prepare(Document document, SetViewPropertiesRequest request)
    {
        IReadOnlyList<long> ids = request.ViewIds ?? [];
        if (ids.Count is 0 or > MaxViews)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'viewIds' must hold 1 to 100 views.", "Pass view ids from list_views, in batches of at most 100.");
        }

        bool anySetting = request.Scale is not null || request.DetailLevel is not null || request.VisualStyle is not null
            || request.Discipline is not null || request.PhaseId is not null || request.PhaseFilterId is not null
            || request.CategoryVisibility is { Count: > 0 } || request.Orientation is not null || request.SectionBox is not null;
        if (!anySetting)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Nothing to change.",
                "Pass at least one of scale, detailLevel, visualStyle, discipline, phaseId, phaseFilterId, categoryVisibility, orientation or sectionBox.");
        }

        ViewWriteHelpers.ValidateOptionalScale(request.Scale);
        if (request.DetailLevel is not null)
        {
            _ = ViewSetupSupport.ParseDetailLevel(request.DetailLevel);
        }

        if (request.VisualStyle is not null)
        {
            _ = ViewSetupSupport.ParseVisualStyle(request.VisualStyle);
        }

        if (request.Discipline is not null)
        {
            _ = ViewSetupSupport.ParseDiscipline(request.Discipline);
        }

        if (request.PhaseId is { } phaseId && document.GetElement(new ElementId(phaseId)) is not Phase)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'phaseId' is not a phase of this model.", "Call list_phases to find phase ids.");
        }

        if (request.PhaseFilterId is { } filterId && document.GetElement(new ElementId(filterId)) is not PhaseFilter)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'phaseFilterId' is not a phase filter of this model.", "Use the id of a phase filter of the model, for example from get_parameters on a view.");
        }

        List<(Category Category, bool Visible)> categories = ResolveCategories(document, request.CategoryVisibility);
        ViewOrientation3D? orientation = ResolveOrientation(document, request.Orientation);

        var views = new List<View>(ids.Count);
        foreach (long id in ids.Distinct())
        {
            View view = ViewWriteHelpers.ResolveView(document, id, allowTemplates: true);
            ValidateForView(document, view, request, categories, orientation is not null);
            views.Add(view);
        }

        return new Prepared(views, categories, orientation);
    }

    private static void ValidateForView(Document document, View view, SetViewPropertiesRequest request, List<(Category Category, bool Visible)> categories, bool orientation)
    {
        string name = view.IsTemplate ? "view template" : "view";
        if (request.Scale is not null)
        {
            Require(view, BuiltInParameter.VIEW_SCALE, "scale", name);
            ViewGraphicsSupport.EnsureNotControlledByTemplate(document, view, BuiltInParameter.VIEW_SCALE, "scale");
        }

        if (request.DetailLevel is not null)
        {
            Require(view, BuiltInParameter.VIEW_DETAIL_LEVEL, "detail level", name);
            ViewGraphicsSupport.EnsureNotControlledByTemplate(document, view, BuiltInParameter.VIEW_DETAIL_LEVEL, "detail level");
        }

        if (request.VisualStyle is not null)
        {
            Require(view, BuiltInParameter.MODEL_GRAPHICS_STYLE, "visual style", name);
            ViewGraphicsSupport.EnsureNotControlledByTemplate(document, view, BuiltInParameter.MODEL_GRAPHICS_STYLE, "visual style");
        }

        if (request.Discipline is not null)
        {
            Require(view, BuiltInParameter.VIEW_DISCIPLINE, "discipline", name);
            ViewGraphicsSupport.EnsureNotControlledByTemplate(document, view, BuiltInParameter.VIEW_DISCIPLINE, "discipline");
        }

        if (request.PhaseId is not null)
        {
            Require(view, BuiltInParameter.VIEW_PHASE, "phase", name);
        }

        if (request.PhaseFilterId is not null)
        {
            Require(view, BuiltInParameter.VIEW_PHASE_FILTER, "phase filter", name);
            ViewGraphicsSupport.EnsureNotControlledByTemplate(document, view, BuiltInParameter.VIEW_PHASE_FILTER, "phase filter");
        }

        foreach ((Category category, _) in categories)
        {
            BuiltInParameter controlled = category.CategoryType == CategoryType.Annotation
                ? BuiltInParameter.VIS_GRAPHICS_ANNOTATION
                : BuiltInParameter.VIS_GRAPHICS_MODEL;
            ViewGraphicsSupport.EnsureNotControlledByTemplate(document, view, controlled, "category visibility");

            // View.CanCategoryBeHidden: since Revit 2014.
            if (!view.CanCategoryBeHidden(category.Id))
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "A category cannot be hidden in this view.",
                    "Remove it from 'categoryVisibility'.",
                    ErrorDetails.Technical(("category", category.BuiltInCategory.ToString())));
            }
        }

        if (orientation || request.SectionBox is not null)
        {
            if (view is not View3D { IsTemplate: false } view3D)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "'orientation' and 'sectionBox' only apply to 3D views (not templates).",
                    "Pass the id of a 3D view, or leave these settings out.");
            }

            // View3D.IsLocked: since Revit 2013.
            if (orientation && view3D.IsLocked)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "This 3D view has a locked orientation.",
                    "Unlock it in Revit (View Cube, Unlock orientation), or create another 3D view.");
            }
        }
    }

    private static void Require(View view, BuiltInParameter parameter, string what, string kind)
    {
        if (view.get_Parameter(parameter) is null)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "This " + kind + " has no " + what + ".",
                "Pass a plan, section, elevation, 3D or drafting view for this setting (not a schedule or legend).");
        }
    }

    private List<(Category, bool)> ResolveCategories(Document document, IReadOnlyList<CategoryVisibilityChange>? changes)
    {
        var result = new List<(Category, bool)>();
        if (changes is null || changes.Count == 0)
        {
            return result;
        }

        if (changes.Count > MaxCategories)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'categoryVisibility' has more than 50 categories.", "Pass at most 50 categories.");
        }

        foreach (CategoryVisibilityChange change in changes)
        {
            Category category = ViewGraphicsSupport.ResolveCategories(document, _categories, [change.Category], "categoryVisibility")[0];
            int existing = result.FindIndex(r => r.Item1.Id == category.Id);
            if (existing >= 0)
            {
                result[existing] = (category, change.Visible);
            }
            else
            {
                result.Add((category, change.Visible));
            }
        }

        return result;
    }

    private static ViewOrientation3D? ResolveOrientation(Document document, ViewOrientationInput? input)
    {
        if (input is null)
        {
            return null;
        }

        bool hasPoints = input.Eye is not null || input.Target is not null;
        if ((input.Preset is null) == !hasPoints)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Give either 'orientation.preset', or 'orientation.eye' with 'orientation.target'.",
                "For example {\"preset\": \"iso_ne\"}.");
        }

        if (input.Preset is not null)
        {
            return ViewSetupSupport.PresetOrientation(document, input.Preset);
        }

        return ViewSetupSupport.LookAt(
            ViewSetupSupport.ToInternalPoint(document, input.Eye, "orientation.eye"),
            ViewSetupSupport.ToInternalPoint(document, input.Target, "orientation.target"));
    }

    private sealed record Prepared(List<View> Views, List<(Category Category, bool Visible)> Categories, ViewOrientation3D? Orientation);
}
