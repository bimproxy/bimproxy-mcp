// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Documents;
using BIMproxy.Core.Content;
using BIMproxy.Core.Documents;
using BIMproxy.Core.Errors;
using BIMproxy.Revit.Documents;
using BIMproxy.Revit.Execution;
using BIMproxy.Revit.Tools;
using ModelText = BIMproxy.Contracts.Model.ModelText;

namespace BIMproxy.Revit.Commands.Documents;

/// <summary>Handler for <c>close_document</c> (toolset documents, risk Write, destructive hint)</summary>
public sealed class CloseDocumentHandler : SessionToolHandler<CloseDocumentRequest, WriteResult<CloseDocumentResult>>
{
    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    public CloseDocumentHandler(ToolHandlerServices services, ModelTextFactory text)
        : base(services)
    {
        _text = text ?? throw new ArgumentNullException(nameof(text));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => DocumentLifecycleTools.CloseDocument;

    /// <inheritdoc />
    protected override JsonTypeInfo<CloseDocumentRequest> RequestTypeInfo => ContractsJsonContext.Default.CloseDocumentRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<WriteResult<CloseDocumentResult>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseWriteResultCloseDocumentResult;

    /// <inheritdoc />
    internal override WriteResult<CloseDocumentResult> Execute(SessionCall<CloseDocumentRequest> call)
    {
        CloseDocumentRequest request = call.Request;
        UIApplication app = call.Application;
        Document target = Services.Documents.Resolve(app, request.DocumentId).Document;
        bool active = app.ActiveUIDocument?.Document is { } shown && shown.Equals(target);
        Document? other = FindOther(app, target);
        int others = 0;
        foreach (Document open in app.Application.Documents)
        {
            if (!open.IsLinked && !open.Equals(target))
            {
                others++;
            }
        }

        bool discard = request.DiscardChanges == true;
        bool switchFirst = DocumentSessionRules.PlanClose(new CloseFacts(target.IsLinked, active, target.IsModified, discard, other is not null, others));
        bool losesChanges = target.IsModified;
        ModelText title = _text.Create(target.Title, DataClass.FilePath, Aliases.File);
        string summary = losesChanges
            ? "Close the document and lose its unsaved changes."
            : "Close the document.";
        if (request.DryRun)
        {
            return DocumentFileSupport.Result(new CloseDocumentResult(false, title, losesChanges, switchFirst, null), true, summary);
        }

        if (losesChanges)
        {
            call.ApprovalDecision = DocumentFileSupport.RequireConfirmation(Services, Descriptor, call.CallId, request.Confirm, summary);
        }

        call.CancellationToken.ThrowIfCancellationRequested();
        bool closed;
        using var dialogWatch = new CallDialogWatch(app, Services.Dialogs?.BeginCall(call.CallId, Descriptor.Name, null));
        try
        {
            if (switchFirst)
            {
                _ = app.OpenAndActivateDocument(other!.PathName);
            }

            closed = target.Close(false);
        }
        catch (Exception ex) when (RevitRefusal.Is(ex))
        {
            throw new BimproxyException(
                ErrorCodes.RevitFailure,
                "Revit could not close the document: " + DocumentFileSupport.HidePaths(ex.Message, target.PathName, other?.PathName),
                "Ask the user to close it in Revit.");
        }

        if (!closed)
        {
            throw new BimproxyException(
                ErrorCodes.RevitFailure,
                "Revit did not close the document (another add-in may have cancelled it).",
                "Ask the user to close it in Revit.");
        }

        if (dialogWatch.DialogShown)
        {
            call.Warn("dialog_shown", "Revit showed a dialog while closing; it was left for the user.");
        }

        string? activeId = app.ActiveUIDocument?.Document is { } now ? DocumentResolver.GetId(now) : null;
        return DocumentFileSupport.Result(new CloseDocumentResult(true, title, losesChanges, switchFirst, activeId), false, summary);
    }

    private static Document? FindOther(UIApplication app, Document target)
    {
        foreach (Document open in app.Application.Documents)
        {
            if (!open.IsLinked && !open.Equals(target) && !string.IsNullOrEmpty(open.PathName))
            {
                return open;
            }
        }

        return null;
    }
}
