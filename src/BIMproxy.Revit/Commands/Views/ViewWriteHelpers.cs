// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Globalization;
using System.Linq;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Tools.Views;
using BIMproxy.Core.Content;
using BIMproxy.Core.Errors;
using BIMproxy.Revit.Compatibility;

namespace BIMproxy.Revit.Commands.Views;

/// <summary>
/// Shared validation and projection helpers for the view write handlers (<c>create_view</c>,
/// <c>rename_view</c>, <c>duplicate_view</c>, <c>apply_view_template</c>). Main thread only.
/// </summary>
internal static class ViewWriteHelpers
{
    /// <summary>Resolves a supported non-sheet <see cref="View"/> by 64-bit element id.</summary>
    /// <param name="document">Target document.</param>
    /// <param name="viewId">64-bit element id.</param>
    /// <param name="allowTemplates">Whether view templates are accepted.</param>
    /// <returns>The resolved view.</returns>
    public static View ResolveView(Document document, long viewId, bool allowTemplates)
    {
        if (viewId <= 0)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'viewId' must be a positive 64-bit element id.",
                "Pass a view element id returned by list_views.");
        }

        if (document.GetElement(new ElementId(viewId)) is not View view)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'viewId' does not correspond to a view in this document.",
                "Call list_views to find valid view ids.");
        }

        if (view is ViewSheet || view.ViewType == ViewType.DrawingSheet)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Drawing sheets are not supported by view tools.",
                "Pass a non-sheet view id returned by list_views (sheets are managed separately).");
        }

        if (IsExcludedViewType(view.ViewType))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Internal or browser views cannot be modified.",
                "Pass a standard view id returned by list_views.");
        }

        if (!allowTemplates && view.IsTemplate)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "This operation does not accept a view template as target view.",
                "Pass a regular (non-template) view id from list_views.");
        }

        return view;
    }

    /// <summary>Resolves a view template by 64-bit element id.</summary>
    /// <param name="document">Target document.</param>
    /// <param name="templateId">64-bit element id.</param>
    /// <returns>The resolved template view.</returns>
    public static View ResolveViewTemplate(Document document, long templateId)
    {
        if (templateId <= 0)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'templateId' must be a positive 64-bit element id (or null to omit/remove).",
                "Call list_views with includeTemplates: true to find valid template ids.");
        }

        if (document.GetElement(new ElementId(templateId)) is not View template || !template.IsTemplate)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'templateId' does not correspond to a view template in this document.",
                "Call list_views with includeTemplates: true and pick an entry where isTemplate is true.");
        }

        return template;
    }

    /// <summary>Validates that a requested view name is non-empty and allowed by Revit.</summary>
    /// <param name="name">Requested view name (already alias-rehydrated).</param>
    /// <returns>The validated name.</returns>
    public static string ValidateViewName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'name' must not be empty or whitespace.",
                "Provide a non-empty view name without Revit prohibited characters.");
        }

        // NamingUtils.IsValidName: since Revit 2015.
        if (!NamingUtils.IsValidName(name))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'name' contains characters prohibited by Revit.",
                "Remove prohibited characters (\\ : { } [ ] | ; < > ? ` ~) and retry.");
        }

        return name!;
    }

    /// <summary>
    /// Checks that no other view in the same naming namespace already uses <paramref name="name"/>
    /// (case-insensitive) and throws <see cref="ErrorCodes.InvalidArguments"/> on conflict.
    /// </summary>
    /// <param name="document">Target document.</param>
    /// <param name="viewType">View type of the target view.</param>
    /// <param name="isTemplate">Whether the target view is a view template.</param>
    /// <param name="name">Validated candidate view name.</param>
    /// <param name="excludeViewId">Optional id of the view being renamed.</param>
    public static void EnsureUniqueViewName(
        Document document,
        ViewType viewType,
        bool isTemplate,
        string name,
        ElementId? excludeViewId = null)
    {
        using var collector = new FilteredElementCollector(document);
        bool exists = collector
            .OfClass(typeof(View))
            .Cast<View>()
            .Any(v =>
                (excludeViewId is null || v.Id != excludeViewId)
                && v.IsTemplate == isTemplate
                && (isTemplate || v.ViewType == viewType)
                && string.Equals(v.Name, name, StringComparison.OrdinalIgnoreCase));

        if (exists)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                isTemplate
                    ? "Another view template in this document already uses that name."
                    : "Another view of this type already uses that name.",
                "Choose a unique view name (call list_views to inspect existing view names) and retry.");
        }
    }

    /// <summary>Assigns <c>Element.Name</c> on a view, translating Revit naming exceptions to structured errors.</summary>
    /// <param name="view">Target view inside an open transaction.</param>
    /// <param name="name">Validated name.</param>
    public static void SetViewName(View view, string name)
    {
        try
        {
            view.Name = name;
        }
        catch (Autodesk.Revit.Exceptions.ArgumentException ex)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Revit refused the view name because it is already in use or contains invalid characters.",
                "Choose a different unique view name without prohibited characters and retry.",
                ex);
        }
        catch (Autodesk.Revit.Exceptions.InvalidOperationException ex)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Revit refused to rename this view.",
                "Verify that the view is editable and supports renaming.",
                ex);
        }
    }

    /// <summary>Builds a <see cref="ViewInfo"/> matching <c>list_views</c> for the given view.</summary>
    /// <param name="view">The view.</param>
    /// <param name="text">Model text factory.</param>
    /// <returns>The view info record.</returns>
    public static ViewInfo ToViewInfo(View view, ModelTextFactory text) => new(
        RevitElements.ToRef(view),
        text.Create(view.Name, DataClass.Technical),
        view.ViewType.ToString(),
        view.IsTemplate,
        view.GenLevel is { } level ? RevitElements.ToRef(level) : null,
        GetScale(view));

    /// <summary>Returns the view's scale denominator, or null when scale is not applicable.</summary>
    /// <param name="view">The view.</param>
    /// <returns>The scale denominator, or null.</returns>
    public static int? GetScale(View view)
    {
        if (view is ViewSchedule || view is View3D { IsTemplate: false, IsPerspective: true })
        {
            return null;
        }

        if (view.get_Parameter(BuiltInParameter.VIEW_SCALE) is null)
        {
            return null;
        }

        int scale = view.Scale;
        return scale > 0 ? scale : null;
    }

    /// <summary>Returns the <see cref="ElementRef"/> of the active view template on <paramref name="view"/>, or null when none.</summary>
    /// <param name="document">Owning document.</param>
    /// <param name="view">The view.</param>
    /// <returns>Template reference or null.</returns>
    public static ElementRef? GetTemplateRef(Document document, View view)
    {
        ElementId templateId = view.ViewTemplateId;
        if (templateId is null || templateId == ElementId.InvalidElementId)
        {
            return null;
        }

        return document.GetElement(templateId) is { } template ? RevitElements.ToRef(template) : null;
    }

    /// <summary>Validates an optional scale denominator against Revit's 1..24000 range.</summary>
    /// <param name="scale">Optional scale denominator.</param>
    public static void ValidateOptionalScale(int? scale)
    {
        if (scale is { } value && (value < CreateViewTool.MinScale || value > CreateViewTool.MaxScale))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                string.Format(
                    CultureInfo.InvariantCulture,
                    "'scale' must be between {0} and {1}.",
                    CreateViewTool.MinScale,
                    CreateViewTool.MaxScale),
                "Pass a standard scale denominator such as 50, 100, or 200, or omit 'scale'.");
        }
    }

    /// <summary>Returns true when <paramref name="viewType"/> is an internal/browser/sheet type excluded from view tools.</summary>
    /// <param name="viewType">Revit view type.</param>
    /// <returns>True when excluded.</returns>
    public static bool IsExcludedViewType(ViewType viewType) => viewType is
        ViewType.ProjectBrowser
        or ViewType.SystemBrowser
        or ViewType.Internal
        or ViewType.Undefined
        or ViewType.DrawingSheet;
}
