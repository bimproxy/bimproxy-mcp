// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Globalization;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Views;
using BIMproxy.Core.Content;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Views;

/// <summary>
/// Handler for <c>rename_view</c> (core, Write): renames an existing view, refusing duplicate names within
/// the same view type and recording an inverse undo operation.
/// </summary>
public sealed class RenameViewHandler : RevitWriteHandler<RenameViewRequest, RenameViewResult>
{
    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    /// <param name="text">Model text factory.</param>
    public RenameViewHandler(ToolHandlerServices services, ModelTextFactory text)
        : base(services)
    {
        _text = text ?? throw new ArgumentNullException(nameof(text));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => RenameViewTool.Descriptor;

    /// <inheritdoc />
    protected override JsonTypeInfo<RenameViewRequest> RequestTypeInfo => ContractsJsonContext.Default.RenameViewRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<WriteResult<RenameViewResult>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseWriteResultRenameViewResult;

    /// <inheritdoc />
    protected override WritePlan Plan(WriteContext<RenameViewRequest> context)
    {
        Document document = context.Document.Document;
        View view = ViewWriteHelpers.ResolveView(document, context.Request.ViewId, allowTemplates: true);
        string newName = ViewWriteHelpers.ValidateViewName(context.Request.Name);

        ViewWriteHelpers.EnsureUniqueViewName(document, view.ViewType, view.IsTemplate, newName, excludeViewId: view.Id);

        if (string.Equals(view.Name, newName, StringComparison.Ordinal))
        {
            return new WritePlan(
                CreateCount: 0,
                ModifyCount: 0,
                DeleteCount: 0,
                DeletedKinds: DeletedElementKinds.None,
                Summary: string.Format(CultureInfo.InvariantCulture, "View #{0} already has the requested name (no change).", context.Request.ViewId));
        }

        return new WritePlan(
            CreateCount: 0,
            ModifyCount: 1,
            DeleteCount: 0,
            DeletedKinds: DeletedElementKinds.None,
            Summary: string.Format(CultureInfo.InvariantCulture, "Rename view #{0}.", context.Request.ViewId));
    }

    /// <inheritdoc />
    protected override RenameViewResult Apply(WriteContext<RenameViewRequest> context)
    {
        Document document = context.Document.Document;
        View view = ViewWriteHelpers.ResolveView(document, context.Request.ViewId, allowTemplates: true);
        string newName = ViewWriteHelpers.ValidateViewName(context.Request.Name);
        string previousName = view.Name;

        if (!string.Equals(previousName, newName, StringComparison.Ordinal))
        {
            context.Transaction("BIMproxy: rename view", () =>
            {
                context.RecordUndoElementName(view);
                ViewWriteHelpers.SetViewName(view, newName);
            });

            context.RecordModified(view);
            context.RecordChange(
                view.Id,
                "name",
                before: ParameterData.FromText(_text.Create(previousName, DataClass.FreeText)),
                after: ParameterData.FromText(_text.Create(view.Name, DataClass.FreeText)));
        }

        return new RenameViewResult(
            ViewWriteHelpers.ToViewInfo(view, _text),
            _text.Create(previousName, DataClass.FreeText));
    }
}
