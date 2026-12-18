// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Linq;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Coordination;
using BIMproxy.Core.Content;
using BIMproxy.Core.Coordination;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Privacy;
using BIMproxy.Revit.Commands.Documents;
using BIMproxy.Revit.Execution;
using BIMproxy.Revit.Tools;

using ModelText = BIMproxy.Contracts.Model.ModelText;

namespace BIMproxy.Revit.Commands.Coordination;

/// <summary>
/// <c>central_model</c> (coordination, Write, destructive hint): reload latest, relinquish and synchronize (ADR 0038). It is
/// a plain tool, not a batch step: <c>execute_batch</c> refuses it. Synchronizing only runs after a click in the BIMproxy window.
/// </summary>
public sealed class CentralModelHandler : RevitToolHandler<CentralModelRequest, WriteResult<CentralModelResult>>
{
    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    public CentralModelHandler(ToolHandlerServices services, ModelTextFactory text)
        : base(services)
    {
        _text = text ?? throw new ArgumentNullException(nameof(text));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => CentralModelTool.Descriptor;

    /// <inheritdoc />
    protected override JsonTypeInfo<CentralModelRequest> RequestTypeInfo => ContractsJsonContext.Default.CentralModelRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<WriteResult<CentralModelResult>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseWriteResultCentralModelResult;

    /// <inheritdoc />
    protected override WriteResult<CentralModelResult> Execute(ToolCall<CentralModelRequest> toolCall)
    {
        CentralModelRequest request = AliasRehydrator.Rehydrate(toolCall.Request, RequestTypeInfo, toolCall.Egress);
        CentralModelPlan plan = CentralModelRules.Check(request);
        CentralModelRules.EnsureAllowed(plan, Services.Settings.Current.CentralActionsEnabled);
        Document document = toolCall.Document.Document;
        CentralModelRules.EnsureDocument(new CentralModelFacts(
            document.IsWorkshared,
            document.IsDetached,
            document.IsReadOnly,
            document.IsLinked,
            document.IsFamilyDocument));

        (int elements, int worksets) = CountOwned(document);
        ModelText? comment = plan.Comment is null ? null : _text.Create(plan.Comment, DataClass.FreeText);
        string summary = Summary(plan, elements, worksets);
        if (request.DryRun)
        {
            return DocumentFileSupport.Result(new CentralModelResult(plan.Operation, false, elements, worksets, null, comment), true, summary);
        }

        if (plan.NeedsHumanApproval)
        {
            // Only a click in the BIMproxy window issues the grant: the AI's 'confirm' is never looked at.
            if (Services.Approvals?.TryConsumeGrant(toolCall.CallId, Descriptor.Name) != true)
            {
                throw DocumentFileSupport.HumanApprovalRequired(summary, CentralModelTool.Name, "A synchronization publishes to the whole team and cannot be undone by BIMproxy.");
            }

            toolCall.SetApprovalDecision("approved-revit");
        }
        else
        {
            toolCall.SetApprovalDecision(DocumentFileSupport.RequireConfirmation(Services, Descriptor, toolCall.CallId, request.Confirm, summary));
        }

        using var dialogWatch = new CallDialogWatch(toolCall.Application, Services.Dialogs?.BeginCall(toolCall.CallId, toolCall.ToolName, toolCall.Egress));
        int? relinquished = null;
        try
        {
            switch (plan.Operation)
            {
                case CentralOperations.ReloadLatest:
                    document.ReloadLatest(new ReloadLatestOptions());
                    break;
                case CentralOperations.Relinquish:
                    using (RelinquishedItems items = WorksharingUtils.RelinquishOwnership(document, new RelinquishOptions(true), new TransactWithCentralOptions()))
                    {
                        relinquished = items.GetRelinquishedElements().Count + items.GetRelinquishedWorksets().Count;
                    }


                    break;
                default:
                    var sync = new SynchronizeWithCentralOptions { Comment = plan.Comment, SaveLocalBefore = false, SaveLocalAfter = true };
                    sync.SetRelinquishOptions(new RelinquishOptions(plan.RelinquishAll));
                    document.SynchronizeWithCentral(new TransactWithCentralOptions(), sync);
                    break;
            }
        }
        catch (Exception ex) when (RevitRefusal.Is(ex))
        {
            throw new BimproxyException(
                ErrorCodes.RevitFailure,
                "Revit could not do it: " + DocumentFileSupport.HidePaths(ex.Message, document.PathName),
                "Do not retry by yourself: tell the user and let them look at the message in Revit.",
                ex);
        }

        if (dialogWatch.DialogShown)
        {
            toolCall.Warn("dialog_shown", "Revit showed a dialog during the call; it was left for the user.");
        }

        return DocumentFileSupport.Result(new CentralModelResult(plan.Operation, true, elements, worksets, relinquished, comment), false, summary);
    }

    private static string Summary(CentralModelPlan plan, int elements, int worksets) => plan.Operation switch
    {
        CentralOperations.ReloadLatest => "Reload the latest changes of the central model into the local copy.",
        CentralOperations.Relinquish => "Relinquish what the current user owns and has not changed (" + elements + " elements, " + worksets + " worksets owned).",
        _ => "Synchronize with the central model: this publishes " + elements + " owned elements to the whole team and BIMproxy cannot undo it."
            + (plan.RelinquishAll ? " Everything owned is relinquished." : string.Empty) + " Comment: " + plan.Comment,
    };

    // Local reads only (the status cache of Revit): no round trip to the central model.
    private static (int Elements, int Worksets) CountOwned(Document document)
    {
        int elements = 0;
        using (var collector = new FilteredElementCollector(document))
        {
            foreach (ElementId id in collector.WhereElementIsNotElementType().ToElementIds())
            {
                if (WorksharingUtils.GetCheckoutStatus(document, id) == CheckoutStatus.OwnedByCurrentUser)
                {
                    elements++;
                }
            }
        }

        string user = document.Application.Username;
        int worksets = new FilteredWorksetCollector(document)
            .OfKind(WorksetKind.UserWorkset)
            .Cast<Workset>()
            .Count(w => string.Equals(w.Owner, user, StringComparison.OrdinalIgnoreCase));
        return (elements, worksets);
    }
}
