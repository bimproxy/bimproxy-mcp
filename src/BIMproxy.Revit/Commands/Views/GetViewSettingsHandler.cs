// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Annotation;
using BIMproxy.Contracts.Tools.Views;
using BIMproxy.Core.Content;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Graphics;
using BIMproxy.Core.Paging;
using BIMproxy.Revit.Commands.Structural;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Naming;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Views;

/// <summary>
/// Handler for <c>get_view_settings</c> (views, Read): the settings of a view, the visibility and overrides of its categories
/// and the current print setup. Never changes the model.
/// </summary>
public sealed class GetViewSettingsHandler : RevitToolHandler<GetViewSettingsRequest, GetViewSettingsResult>
{
    private readonly Paginator _paginator;
    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    /// <param name="paginator">Paginator.</param>
    /// <param name="text">Model text factory.</param>
    public GetViewSettingsHandler(ToolHandlerServices services, Paginator paginator, ModelTextFactory text)
        : base(services)
    {
        _paginator = paginator ?? throw new ArgumentNullException(nameof(paginator));
        _text = text ?? throw new ArgumentNullException(nameof(text));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => ViewStateTools.GetViewSettings;

    /// <inheritdoc />
    protected override JsonTypeInfo<GetViewSettingsRequest> RequestTypeInfo => ContractsJsonContext.Default.GetViewSettingsRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<GetViewSettingsResult>> ResponseTypeInfo => ContractsJsonContext.Default.ToolResponseGetViewSettingsResult;

    /// <inheritdoc />
    protected override GetViewSettingsResult Execute(ToolCall<GetViewSettingsRequest> toolCall)
    {
        GetViewSettingsRequest request = toolCall.Request;
        string section = request.Section ?? ViewSettingsSections.View;
        Document document = toolCall.Document.Document;
        switch (section)
        {
            case ViewSettingsSections.Print:
                return new GetViewSettingsResult(section, null, null, ReadPrint(document));
            case ViewSettingsSections.View:
            case ViewSettingsSections.Categories:
                break;
            default:
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "'section' must be 'view', 'categories' or 'print'.",
                    "Omit 'section' for the settings of the view.");
        }

        View view = ResolveView(document, request.ViewId);
        if (section == ViewSettingsSections.View)
        {
            return new GetViewSettingsResult(section, ReadView(document, view), null, null);
        }

        PageWindow window = _paginator.GetWindow(request);
        List<Category> categories = ListCategories(document, view);
        if (request.ChangedOnly == true)
        {
            categories = categories.Where(c => IsHidden(view, c) || ToOverrides(view.GetCategoryOverrides(c.Id)) is not null).ToList();
        }

        Page<ViewCategoryState> page = Paginator.Paginate(categories, window, category =>
        {
            toolCall.CancellationToken.ThrowIfCancellationRequested();
            return new ViewCategoryState(
                CategoryCatalog.ToRef(category, _text),
                IsHidden(view, category),
                view.IsCategoryOverridable(category.Id) ? ToOverrides(view.GetCategoryOverrides(category.Id)) : null);
        });
        return new GetViewSettingsResult(section, ReadView(document, view, withFilters: false), page, null);
    }

    private static View ResolveView(Document document, long? viewId)
    {
        if (viewId is { } id)
        {
            return ViewWriteHelpers.ResolveView(document, id, allowTemplates: true);
        }

        // Document.ActiveView: old API, null when the document has no window.
        View? active = document.ActiveView;
        if (active is null || active is ViewSheet || ViewWriteHelpers.IsExcludedViewType(active.ViewType))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "The view open in Revit is not a view this tool reads (a sheet, a browser or nothing).",
                "Pass 'viewId' from list_views.");
        }

        return active;
    }

    private static bool IsHidden(View view, Category category) => view.CanCategoryBeHidden(category.Id) && view.GetCategoryHidden(category.Id);

    private static List<Category> ListCategories(Document document, View view)
    {
        // View.AreGraphicsOverridesAllowed: since Revit 2013; false for schedules, legends and the like.
        if (!view.AreGraphicsOverridesAllowed())
        {
            return [];
        }

        var result = new List<Category>();
        foreach (Category category in document.Settings.Categories)
        {
            if (category.CategoryType is CategoryType.Model or CategoryType.Annotation && view.CanCategoryBeHidden(category.Id))
            {
                result.Add(category);
            }
        }

        return result
            .OrderBy(c => c.BuiltInCategory.ToString(), StringComparer.Ordinal)
            .ThenBy(c => RevitElements.ToInt64(c.Id))
            .ToList();
    }

    private ViewSettingsInfo ReadView(Document document, View view, bool withFilters = true)
    {
        bool overrides = view.AreGraphicsOverridesAllowed();
        var filters = new List<AppliedViewFilter>();
        if (withFilters && overrides)
        {
            // View.GetOrderedFilters: since Revit 2021.
            foreach (ElementId id in view.GetOrderedFilters())
            {
                if (document.GetElement(id) is FilterElement filter)
                {
                    filters.Add(new AppliedViewFilter(
                        RevitElements.ToRef(filter),
                        _text.Create(filter.Name, DataClass.Technical),
                        view.GetFilterVisibility(filter.Id),
                        view.GetIsFilterEnabled(filter.Id),
                        ToOverrides(view.GetFilterOverrides(filter.Id))));
                }
            }
        }

        bool isTemplate = view.IsTemplate;
        return new ViewSettingsInfo(
            RevitElements.ToRef(view),
            _text.Create(view.Name, DataClass.Technical),
            view.ViewType.ToString(),
            isTemplate,
            document.ActiveView is { } active && active.Id == view.Id,
            view.ViewTemplateId != ElementId.InvalidElementId ? Named(document, view.ViewTemplateId) : null,
            ViewWriteHelpers.GetScale(view),
            ViewSetupSupport.FormatDetailLevel(view.DetailLevel),
            view is ViewSchedule ? null : ViewSetupSupport.FormatVisualStyle(view.DisplayStyle),
            ReadDiscipline(view),
            Named(document, view.get_Parameter(BuiltInParameter.VIEW_PHASE)?.AsElementId()),
            Named(document, view.get_Parameter(BuiltInParameter.VIEW_PHASE_FILTER)?.AsElementId()),
            ReadCrop(document, view),
            view is View3D view3D && !isTemplate ? view3D.IsSectionBoxActive : null,
            overrides,
            filters);
    }

    private static string? ReadDiscipline(View view)
    {
        try
        {
            return view.Discipline.ToString().ToLowerInvariant();
        }
        catch (Autodesk.Revit.Exceptions.InvalidOperationException)
        {
            // Documented: the view has no discipline (schedules, legends).
            return null;
        }
    }

    private ViewNamedRef? Named(Document document, ElementId? id) =>
        id is null || id == ElementId.InvalidElementId || document.GetElement(id) is not { } element
            ? null
            : new ViewNamedRef(RevitElements.ToRef(element), _text.Create(element.Name, DataClass.Technical));

    private static ViewCropState? ReadCrop(Document document, View view)
    {
        if (view.IsTemplate || view is ViewSchedule)
        {
            return null;
        }

        // View.CropBox is null when the view does not support cropping.
        BoundingBoxXYZ? box = view.CropBox;
        if (box is null)
        {
            return null;
        }

        PlanPoint? min = null;
        PlanPoint? max = null;
        if (view is ViewPlan)
        {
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

        return new ViewCropState(view.CropBoxActive, view.CropBoxVisible, min, max);
    }

    private static GraphicOverrides? ToOverrides(OverrideGraphicSettings settings)
    {
        // OverrideGraphicSettings getters: since Revit 2014 (pattern colours 2019). Unset colours are invalid, unset weights are -1.
        var overrides = new GraphicOverrides
        {
            LineColor = Hex(settings.ProjectionLineColor),
            LineWeight = settings.ProjectionLineWeight > 0 ? settings.ProjectionLineWeight : null,
            CutLineColor = Hex(settings.CutLineColor),
            CutLineWeight = settings.CutLineWeight > 0 ? settings.CutLineWeight : null,
            SurfaceColor = Hex(settings.SurfaceForegroundPatternColor),
            CutColor = Hex(settings.CutForegroundPatternColor),
            Transparency = settings.Transparency > 0 ? settings.Transparency : null,
            Halftone = settings.Halftone ? true : null,
        };
        return overrides is { LineColor: null, LineWeight: null, CutLineColor: null, CutLineWeight: null, SurfaceColor: null, CutColor: null, Transparency: null, Halftone: null }
            ? null
            : overrides;
    }

    private static string? Hex(Color? color) =>
        color is { IsValid: true } ? new HexColor(color.Red, color.Green, color.Blue).ToString() : null;

    private PrintSettingsInfo ReadPrint(Document document)
    {
        try
        {
            // Document.PrintManager, PrintManager.PrintSetup, PrintSetup.CurrentPrintSetting, IPrintSetting.PrintParameters: since Revit 2011.
            PrintManager manager = document.PrintManager;
            IPrintSetting setting = manager.PrintSetup.CurrentPrintSetting;
            PrintParameters p = setting.PrintParameters;
            bool zoom = p.ZoomType == ZoomType.Zoom;
            bool inSession = setting is InSessionPrintSetting;
            return new PrintSettingsInfo(
                inSession,
                !inSession && setting is Element element ? _text.Create(element.Name, DataClass.Technical) : null,
                document.GetPrintSettingIds().Count,
                manager.PrintRange.ToString(),
                p.PaperSize is { } paper ? _text.Create(paper.Name, DataClass.Technical) : null,
                p.PageOrientation.ToString(),
                p.ZoomType.ToString(),
                zoom ? p.Zoom : null,
                p.PaperPlacement.ToString(),
                p.MarginType.ToString(),
                p.ColorDepth.ToString(),
                p.RasterQuality.ToString(),
                p.HiddenLineViews.ToString(),
                p.HideCropBoundaries,
                p.HideScopeBoxes,
                p.HideReforWorkPlanes,
                p.HideUnreferencedViewTags,
                p.ViewLinksinBlue);
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException ex)
        {
            throw new BimproxyException(
                ErrorCodes.RevitFailure,
                "Revit cannot read the print setup of this document (no printer, or a document without print settings).",
                "Read the view settings instead, or check the print setup in Revit.",
                ex);
        }
    }
}
