// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Globalization;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Views;
using BIMproxy.Core.Content;
using BIMproxy.Core.Errors;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Views;

/// <summary>
/// Handler for <c>apply_view_template</c> (core, Write): assigns a compatible view template to a view,
/// or removes the current template when <c>templateId</c> is null/omitted.
/// </summary>
public sealed class ApplyViewTemplateHandler : RevitWriteHandler<ApplyViewTemplateRequest, ApplyViewTemplateResult>
{
    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    /// <param name="text">Model text factory.</param>
    public ApplyViewTemplateHandler(ToolHandlerServices services, ModelTextFactory text)
        : base(services)
    {
        _text = text ?? throw new ArgumentNullException(nameof(text));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => ApplyViewTemplateTool.Descriptor;

    /// <inheritdoc />
    protected override JsonTypeInfo<ApplyViewTemplateRequest> RequestTypeInfo => ContractsJsonContext.Default.ApplyViewTemplateRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<WriteResult<ApplyViewTemplateResult>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseWriteResultApplyViewTemplateResult;

    /// <inheritdoc />
    protected override WritePlan Plan(WriteContext<ApplyViewTemplateRequest> context)
    {
        Document document = context.Document.Document;
        View view = ViewWriteHelpers.ResolveView(document, context.Request.ViewId, allowTemplates: false);
        ElementId targetTemplateId = ResolveTargetTemplateId(document, view, context.Request.TemplateId);

        if (view.ViewTemplateId == targetTemplateId)
        {
            return new WritePlan(
                CreateCount: 0,
                ModifyCount: 0,
                DeleteCount: 0,
                DeletedKinds: DeletedElementKinds.None,
                Summary: string.Format(
                    CultureInfo.InvariantCulture,
                    "View #{0} already has the requested template assignment (no change).",
                    context.Request.ViewId));
        }

        string summary = targetTemplateId == ElementId.InvalidElementId
            ? string.Format(CultureInfo.InvariantCulture, "Remove view template from view #{0}.", context.Request.ViewId)
            : string.Format(
                CultureInfo.InvariantCulture,
                "Apply view template #{0} to view #{1}.",
                context.Request.TemplateId!.Value,
                context.Request.ViewId);

        return new WritePlan(
            CreateCount: 0,
            ModifyCount: 1,
            DeleteCount: 0,
            DeletedKinds: DeletedElementKinds.None,
            Summary: summary);
    }

    /// <inheritdoc />
    protected override ApplyViewTemplateResult Apply(WriteContext<ApplyViewTemplateRequest> context)
    {
        Document document = context.Document.Document;
        View view = ViewWriteHelpers.ResolveView(document, context.Request.ViewId, allowTemplates: false);
        ElementId targetTemplateId = ResolveTargetTemplateId(document, view, context.Request.TemplateId);

        ElementId previousTemplateId = view.ViewTemplateId;
        ElementRef? previousRef = ViewWriteHelpers.GetTemplateRef(document, view);

        // Revit accepts a template made for another view type (as its own UI does); the AI is told.
        if (targetTemplateId != ElementId.InvalidElementId
            && document.GetElement(targetTemplateId) is View targetTemplate
            && targetTemplate.ViewType != view.ViewType)
        {
            context.Warn(
                "template_view_type_differs",
                "The template was made for '" + targetTemplate.ViewType + "' views and is applied to a '" + view.ViewType + "' view; only the settings that apply to this view take effect.");
        }

        if (previousTemplateId != targetTemplateId)
        {
            context.Transaction("BIMproxy: apply view template", () =>
            {
                context.RecordUndoViewTemplate(view);
                try
                {
                    // View.ViewTemplateId: since Revit 2013.
                    view.ViewTemplateId = targetTemplateId;
                }
                catch (Autodesk.Revit.Exceptions.ArgumentException ex)
                {
                    throw new BimproxyException(
                        ErrorCodes.InvalidArguments,
                        "Revit refused to assign the specified view template to this view.",
                        "Choose a view template compatible with the view's type (call list_views with includeTemplates: true), or pass null to remove the template.",
                        ex);
                }
            });

            context.RecordModified(view);
            ElementRef? newRef = ViewWriteHelpers.GetTemplateRef(document, view);
            context.RecordChange(
                view.Id,
                "viewTemplateId",
                before: previousRef is not null ? ParameterData.FromElement(previousRef) : null,
                after: newRef is not null ? ParameterData.FromElement(newRef) : null);

            return new ApplyViewTemplateResult(ViewWriteHelpers.ToViewInfo(view, _text), previousRef, newRef);
        }

        return new ApplyViewTemplateResult(ViewWriteHelpers.ToViewInfo(view, _text), previousRef, previousRef);
    }

    private static ElementId ResolveTargetTemplateId(Document document, View view, long? templateId)
    {
        if (templateId is null)
        {
            return ElementId.InvalidElementId;
        }

        View template = ViewWriteHelpers.ResolveViewTemplate(document, templateId.Value);

        // View.IsValidViewTemplate: since Revit 2013.
        if (!view.IsValidViewTemplate(template.Id))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "The specified view template is not compatible with this view.",
                "Choose a view template matching the view's type (call list_views with includeTemplates: true), or pass null to remove the template.");
        }

        return template.Id;
    }
}
