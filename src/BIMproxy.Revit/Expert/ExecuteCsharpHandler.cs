// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Expert;
using BIMproxy.Core.Audit;
using BIMproxy.Core.Content;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Privacy;
using BIMproxy.Core.Expert;
using BIMproxy.Core.Settings;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.Documents;
using BIMproxy.Revit.Hosting;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Expert;

/// <summary><c>execute_csharp</c> (toolset <c>expert</c>, ADR 0027)</summary>
public sealed class ExecuteCsharpHandler : RevitWriteHandler<ExecuteCsharpCompiledRequest, ExecuteCsharpResult>
{
    /// <summary>Reason given when a script changed existing elements.</summary>
    public const string UseRevitUndoReason = "use_revit_undo";

    /// <summary>Approval label recorded when the user pressed Run.</summary>
    public const string ApprovedLabel = "approved-script";

    /// <summary>Approval label recorded when the user trusted scripts until Revit closes.</summary>
    public const string TrustedLabel = "trusted-script";

    private const int MaxAssemblyBytes = 8 * 1024 * 1024;

    // What the deletion guard counted, kept for the cumulative window once the call is committed.
    private sealed record DeletionTally(int Deleted, int Own);

    private readonly ExpertSession _session;
    private readonly IAuditJournal _journal;
    private readonly HostIdentity _identity;
    private readonly ScriptModuleStore _modules;

    /// <summary>Initializes a new instance.</summary>
    public ExecuteCsharpHandler(ToolHandlerServices services, ModelTextFactory text, ExpertSession session, IAuditJournal journal, HostIdentity identity, ScriptModuleStore modules)
        : base(services)
    {
        _ = text ?? throw new ArgumentNullException(nameof(text));
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _journal = journal ?? throw new ArgumentNullException(nameof(journal));
        _identity = identity ?? throw new ArgumentNullException(nameof(identity));
        _modules = modules ?? throw new ArgumentNullException(nameof(modules));

        // Trust belongs to one stretch of "trust until Revit closes": leaving that mode forgets every trusted document.
        Services.Settings.Changed += (_, settings) =>
        {
            if (settings.EffectiveExpert.Mode != ExpertMode.TrustUntilRevitCloses)
            {
                _session.ResetTrust();
            }
        };
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => ExecuteCsharpTool.Descriptor;

    /// <inheritdoc />
    protected override JsonTypeInfo<ExecuteCsharpCompiledRequest> RequestTypeInfo => ContractsJsonContext.Default.ExecuteCsharpCompiledRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<WriteResult<ExecuteCsharpResult>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseWriteResultExecuteCsharpResult;

    /// <inheritdoc />
    protected override WritePlan Plan(WriteContext<ExecuteCsharpCompiledRequest> context)
    {
        if (context.IsInBatch)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "execute_csharp cannot be a step of execute_batch.",
                "Call execute_csharp on its own through run_write_tool.");
        }

        ExecuteCsharpCompiledRequest request = context.Request;
        if (request.Mode is not ("read" or "write")
            || request.TimeoutSeconds < 1
            || request.TimeoutSeconds > ExecuteCsharpTool.MaxTimeoutSeconds
            || string.IsNullOrWhiteSpace(request.Code)
            || request.Code.Length > ExecuteCsharpTool.MaxCodeLength
            || string.IsNullOrWhiteSpace(request.Purpose)
            || request.Assembly.Length > MaxAssemblyBytes * 4 / 3 + 8
            || !IsValidInput(request.InputJson))
        {
            throw NotPrepared();
        }

        // The user's setting is read live here, not from what the server believed.
        ExpertSettings expert = Services.Settings.Current.EffectiveExpert;
        if (!expert.ScriptsEnabled)
        {
            throw new BimproxyException(
                ErrorCodes.ExpertModeOff,
                "Expert mode is off, so no script can run.",
                "Ask the user to turn on expert mode in the BIMproxy panel in Revit (Settings, Expert mode). You cannot change this setting.");
        }

        byte[] assembly = DecodeAssembly(request.Assembly);
        string? token = _session.GetToken();
        if (token is null || !ScriptSeal.Verify(token, request.Code, assembly, request.Mode, request.AllowFilesAndNetwork, request.AllowPrograms, request.Seal, request.InputJson, request.Module))
        {
            throw NotPrepared();
        }

        VerifyModule(request);

        if ((request.AllowFilesAndNetwork && !expert.AllowFilesAndNetwork) || (request.AllowPrograms && !expert.AllowPrograms))
        {
            throw new BimproxyException(
                ErrorCodes.ScriptRefused,
                "The user changed what scripts may do since this script was checked. Nothing was run.",
                "Call execute_csharp again: the script is checked again against the current settings.");
        }

        return new WritePlan(
            CreateCount: 0,
            ModifyCount: 0,
            DeleteCount: 0,
            DeletedKinds: DeletedElementKinds.None,
            Summary: request.Mode == "read" ? "Run a C# script in read mode (changes are rolled back)." : "Run a C# script in write mode.");
    }

    // A script that says it comes from a module must be exactly the code the user approved, read again from this process' own store
    // (signature and hash verified): the server's word is not enough for "approved and unchanged".
    private void VerifyModule(ExecuteCsharpCompiledRequest request)
    {
        if (request.Module is null)
        {
            if (request.ModuleSha256 is not null)
            {
                throw NotPrepared();
            }

            return;
        }

        if (_modules.TryGet(request.Module, out ScriptModule? module) != ScriptModuleProblem.None
            || module is null
            || !string.Equals(module.Code, request.Code, StringComparison.Ordinal)
            || !string.Equals(module.Mode, request.Mode, StringComparison.Ordinal)
            || !string.Equals(module.CodeSha256, request.ModuleSha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new BimproxyException(
                ErrorCodes.ScriptRefused,
                "The module does not match what the user approved (it was changed, deleted or does not verify). Nothing was run.",
                "Call manage_script_modules with operation 'list', and tell the user if the module is invalid.");
        }
    }

    /// <inheritdoc />
    protected override PolicyDecision PolicyHook(WriteContext<ExecuteCsharpCompiledRequest> context, WritePlan plan)
    {
        ExecuteCsharpCompiledRequest request = context.Request;
        ExpertSettings expert = Services.Settings.Current.EffectiveExpert;
        string documentKey = DocumentKey(context.Document);
        bool trusted = expert.Mode == ExpertMode.TrustUntilRevitCloses
            && _session.IsTrusted(documentKey, () => ActiveDocumentKey(context.Call.Application));
        string label;
        if (!trusted)
        {
            // The approval card of the BIMproxy window (top-right, same as every approval): the server shows it and waits
            // without blocking Revit, then replays the call. Only a click of the user issues the single-use grant consumed
            // here. In "trust" mode the first script on a document that is not trusted yet asks too, and its approval
            // gives trust to that document.
            if (Services.Approvals?.TryConsumeGrant(context.CallId, Descriptor.Name, ScriptSeal.ApprovalHash(request.Code, request.InputJson)) != true)
            {
                throw ApprovalRequired(request);
            }

            label = ApprovedLabel;
            if (expert.Mode == ExpertMode.TrustUntilRevitCloses)
            {
                _session.Trust(documentKey);
            }
        }
        else
        {
            label = TrustedLabel;
        }

        // What the user approved or trusted is not counted again in the cumulative thresholds.
        context.UserConfirmed = true;
        context.Call.SetApprovalDecision(label);
        return new PolicyDecision(PolicyAction.Run, RiskLevel.Script, null, Reversible: false);
    }

    /// <inheritdoc />
    protected override ExecuteCsharpResult Apply(WriteContext<ExecuteCsharpCompiledRequest> context)
    {
        ExecuteCsharpCompiledRequest request = context.Request;
        byte[] assembly = DecodeAssembly(request.Assembly);
        // The aliases of the string literals of THIS code and of the strings of its input, resolved before the run into a plain
        // dictionary: only those the alias table of the document knows.
        var aliasMap = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string token in request.AliasTokens ?? [])
        {
            bool written = request.Code.Contains(token, StringComparison.Ordinal) || request.InputJson?.Contains(token, StringComparison.Ordinal) == true;
            if (Aliases.AliasPattern.IsMatch(token) && written && context.Egress.TryResolveAlias(token, out string real))
            {
                aliasMap[token] = real;
            }
        }

        bool write = request.Mode == "write";

        // A deleted element can no longer be read: its category and unique id are listed before a write script runs.
        ElementCatalogue catalogue = write
            ? ElementCatalogue.Capture(context.Document.Document, withUniqueIds: context.Call.Own?.HasAny == true)
            : new ElementCatalogue();

        // Self-protection (always, even with "Start programs")
        SettingsSnapshot before = SettingsSnapshot.Take(Services);
        ScriptRunOutcome outcome;
        try
        {
            outcome = ScriptRunner.Run(
                context.Call.Application,
                context.Document.Document,
                assembly,
                TimeSpan.FromSeconds(request.TimeoutSeconds),
                ExecuteCsharpTool.MaxResultBytes,
                aliasMap,
                request.InputJson,
                context.FailurePolicy,
                text => context.Egress.FilterFreeText(text),
                context.CancellationToken);
        }
        finally
        {
            VerifyUntouched(before, context);
        }

        WriteChangeSnapshot changes = context.ChangeLog.Snapshot();
        bool changed = changes.Created.Count + changes.Modified.Count + changes.Deleted.Count > 0;
        if (changed && write)
        {
            // Before anything is kept: above the threshold the whole group is rolled back (the pipeline does it when Apply throws).
            context.HandlerState = EnforceDeletionThreshold(context, changes, catalogue);

            // The script committed its own transactions: keep them.
            context.NoteTransactionsCommittedByScript();
            if (changes.Modified.Count > 0 || changes.Deleted.Count > 0)
            {
                context.Warn(UseRevitUndoReason, "The script changed or deleted existing elements: undo_action cannot restore them. The user can undo it with Ctrl+Z in Revit (one entry).");
            }
        }
        else if (write)
        {
            context.Warn("no_recorded_changes", "The script was run in write mode but BIMproxy recorded no change: nothing is kept and there is nothing to undo. If it did change the model, check the result in Revit.");
        }
        else if (changed)
        {
            context.Warn("read_mode_changes_rolled_back", "The script was run in read mode but changed the model: every change was rolled back. Use mode 'write' to keep changes.");
        }

        if (outcome.TransactionsRolledBack > 0)
        {
            context.Warn("revit_error_rolled_back", outcome.TransactionsRolledBack.ToString(CultureInfo.InvariantCulture) + " transaction(s) of the script were rolled back by Revit: see failures.");
        }

        IReadOnlyList<ScriptFailure> failures = ReportFailures(context, outcome);
        IReadOnlyList<ScriptCategoryChange> categoryChanges = [];
        if (write)
        {
            categoryChanges = ScriptChangeReport.Build(context.Document.Document, changes, catalogue, out int droppedCategories);
            if (droppedCategories > 0)
            {
                context.Warn("changes_truncated", "Only the " + ExecuteCsharpTool.MaxReportedItems.ToString(CultureInfo.InvariantCulture) + " largest categories are listed in changes.");
            }
        }

        if (outcome.FamilyDocumentsClosed > 0)
        {
            context.Warn("family_documents_closed", outcome.FamilyDocumentsClosed.ToString(CultureInfo.InvariantCulture) + " family document(s) opened by the script and left open were closed without saving.");
        }

        if (outcome.FamilyDocumentsLeftOpen > 0)
        {
            context.Warn("family_documents_left_open", outcome.FamilyDocumentsLeftOpen.ToString(CultureInfo.InvariantCulture) + " family document(s) opened by the script could not be closed: the user can close them in Revit without saving.");
        }

        if (!outcome.Unloadable)
        {
            context.Warn("script_not_unloaded", "On Revit 2024 a script assembly stays in memory until Revit closes.");
        }

        IReadOnlyList<ModelText> logs = outcome.Logs.Take(ExecuteCsharpTool.MaxLogLines).Select(line => new ModelText(line, false, DataClass.Technical, null, 0, isFiltered: true)).ToArray();
        if (outcome.Logs.Count > ExecuteCsharpTool.MaxLogLines)
        {
            context.Warn("logs_truncated", "Only the first " + ExecuteCsharpTool.MaxLogLines.ToString(CultureInfo.InvariantCulture) + " log lines are returned.");
        }

        ModelText? result = outcome.ResultJson is null
            ? null
            : new ModelText(outcome.ResultJson, isTruncated: false, DataClass.Technical, aliasCategory: null, renderLimit: ExecuteCsharpTool.MaxResultBytes, isFiltered: true);
        return new ExecuteCsharpResult(
            request.Mode,
            Compiled: true,
            Executed: true,
            Approval: string.Equals(context.Call.ApprovalDecision, ApprovedLabel, StringComparison.Ordinal) ? "approved" : "trusted",
            DurationMs: (long)outcome.Duration.TotalMilliseconds,
            Result: result,
            ResultBytes: outcome.ResultJson is null ? 0 : Encoding.UTF8.GetByteCount(outcome.ResultJson),
            Logs: logs,
            Notes: request.Notes ?? [])
        {
            Failures = failures,
            Changes = categoryChanges,
        };
    }

    /// <inheritdoc />
    protected override void OnCommitted(WriteContext<ExecuteCsharpCompiledRequest> context)
    {
        // The deletions of a script count in the window like those of any call: splitting them over scripts asks all the same.
        if (context.HandlerState is DeletionTally tally && Services.Safety is { } safety)
        {
            safety.Cumulative.Record(context.Document.Id, 0, tally.Deleted, 0, tally.Own);
        }
    }

    /// <inheritdoc />
    protected override UndoAvailability BuildUndoHook(WriteContext<ExecuteCsharpCompiledRequest> context, WriteChangeSnapshot changes)
    {
        if (context.IsDryRun)
        {
            return UndoAvailability.Unavailable(UndoUnavailableReasons.DryRun);
        }

        if (changes.Created.Count == 0 && changes.Modified.Count == 0 && changes.Deleted.Count == 0)
        {
            return UndoAvailability.Unavailable(UndoUnavailableReasons.NoChanges);
        }

        // undo_action deletes what the script created and restores values it recorded: a script records none, so only a script
        // that purely created elements is undone completely that way. Anything else is one Ctrl+Z entry in Revit.
        return changes.Modified.Count == 0 && changes.Deleted.Count == 0 && context.Request.Mode == "write"
            ? UndoAvailability.ForCall(context.CallId)
            : UndoAvailability.Unavailable(UseRevitUndoReason);
    }

    /// <inheritdoc />
    protected override bool RequiresVerifiedRollback(WriteContext<ExecuteCsharpCompiledRequest> context) =>
        string.Equals(context.Request.Mode, "read", StringComparison.Ordinal);

    /// <inheritdoc />
    protected override bool RequiresVerifiedCommit(WriteContext<ExecuteCsharpCompiledRequest> context) =>
        string.Equals(context.Request.Mode, "write", StringComparison.Ordinal);

    // A write script deletes at most the threshold of elements the session did not create: more rolls everything back and asks.
    private DeletionTally EnforceDeletionThreshold(WriteContext<ExecuteCsharpCompiledRequest> context, WriteChangeSnapshot changes, ElementCatalogue catalogue)
    {
        long[] ids = [.. changes.Deleted.Select(static deleted => deleted.Id)];
        int own = context.Call.Own is { HasAny: true } view ? view.Count(catalogue.UniqueIdsOf(ids)) : 0;

        WriteThresholds thresholds = Services.Settings.Current.EffectiveThresholds;
        RecentWrites recent = Services.Safety is { } safety
            ? safety.Cumulative.GetRecentWrites(context.Document.Id, thresholds.CumulativeWindow)
            : default;
        long counted = Math.Max(0, (long)ids.Length - own) + Math.Max(0, (long)recent.Deleted - recent.OwnDeleted);
        if (counted <= thresholds.MaxDeleteWithoutConfirm)
        {
            return new DeletionTally(ids.Length, own);
        }

        throw new BimproxyException(
            ErrorCodes.ConfirmationRequired,
            string.Format(
                CultureInfo.InvariantCulture,
                "The script deleted {0} element(s) ({1} created by this session, {2} deleted by earlier calls in the last {3} minute(s)), which exceeds the confirmation threshold of {4}. Every change was rolled back.",
                ids.Length,
                own,
                recent.Deleted,
                thresholds.CumulativeWindowMinutes,
                thresholds.MaxDeleteWithoutConfirm),
            "A script cannot delete more than the threshold of elements it did not create, in any mode. Delete fewer per call, or use delete_elements, which the user confirms.",
            ErrorDetails.Technical(
                ("summary", "Run a C# script (write mode)."),
                ("createCount", "0"),
                ("modifyCount", "0"),
                ("deleteCount", ids.Length.ToString(CultureInfo.InvariantCulture)),
                ("ownDeleteCount", own.ToString(CultureInfo.InvariantCulture)),
                ("cumulativeDeleteCount", recent.Deleted.ToString(CultureInfo.InvariantCulture)),
                ("threshold", thresholds.MaxDeleteWithoutConfirm.ToString(CultureInfo.InvariantCulture)),
                ("reversible", "false"),
                ("effectiveRisk", "destructive"),
                ("tool", ExecuteCsharpTool.Name)));
    }

    private static ScriptFailure[] ReportFailures(WriteContext<ExecuteCsharpCompiledRequest> context, ScriptRunOutcome outcome)
    {
        foreach (ScriptFailureEntry entry in outcome.Failures)
        {
            // The record the write pipeline keeps, so that qa_check last_write sees these failures like any other.
            RevitFailureRecord failure = entry.Failure;
            context.RaisedFailures.Add(new LastWriteFailure(failure.Severity, Handled: failure.Kept, failure.Description, failure.ElementIds, context.BatchStep, failure.FailureId, failure.FailureName, failure.Kept));
        }

        if (outcome.FailuresDropped > 0 || outcome.Failures.Count > ExecuteCsharpTool.MaxReportedItems)
        {
            context.Warn("failures_truncated", "Only the first " + ExecuteCsharpTool.MaxReportedItems.ToString(CultureInfo.InvariantCulture) + " failures are listed.");
        }

        return outcome.Failures
            .Take(ExecuteCsharpTool.MaxReportedItems)
            .Select(entry => new ScriptFailure(
                entry.Failure.Severity,
                entry.Failure.FailureId.ToString("D"),
                entry.Failure.FailureName,

                // Revit's text may embed an element or family name: free text, filtered here.
                new ModelText(context.Egress.FilterFreeText(entry.Failure.Description), isTruncated: false, DataClass.FreeText, aliasCategory: null, renderLimit: 0, isFiltered: true),
                entry.Failure.ElementIds,
                entry.RolledBack ? "rolled_back" : "kept"))
            .ToArray();
    }

    private static bool IsValidInput(string? json)
    {
        if (json is null)
        {
            return true;
        }

        if (Encoding.UTF8.GetByteCount(json) > ExecuteCsharpTool.MaxInputBytes)
        {
            return false;
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(json);
            return document.RootElement.ValueKind == JsonValueKind.Object;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    // Trust belongs to one open of one document.
    private string DocumentKey(ResolvedDocument document) => document.Id + "|" + Services.Versions.GetOpenGeneration(document);

    private string? ActiveDocumentKey(Autodesk.Revit.UI.UIApplication application)
    {
        if (application.ActiveUIDocument is null)
        {
            return null;
        }

        try
        {
            return DocumentKey(Services.Documents.Resolve(application, null));
        }
        catch (BimproxyException)
        {
            // The active view is not a project (a family, a start page): being in front trusts no document.
            return null;
        }
    }

    // What the user decided (expert mode, approval mode, folders, thresholds, central actions) and what is waiting for the user must be the same
    // after the script: otherwise it is put back, the attempt is journaled, and the call fails (the pipeline rolls the model
    // back).
    private void VerifyUntouched(SettingsSnapshot before, WriteContext<ExecuteCsharpCompiledRequest> context)
    {
        SettingsSnapshot after = SettingsSnapshot.Take(Services);
        if (before.SameAs(after))
        {
            return;
        }

        before.Restore(Services.Settings);
        _journal.Append(new AuditEntry
        {
            Timestamp = DateTimeOffset.UtcNow,
            SessionId = _identity.InstanceId,
            CallId = context.CallId,
            Tool = "script_tamper",
            ToolVersion = 1,
            Risk = "Script",
            Approval = "refused-self-protection",
            ArgumentsJson = "{}",
            ResponseJson = "{\"restored\":true}",
            IsError = true,
            ErrorCode = ErrorCodes.ScriptRefused,
            AffectedElements = Array.Empty<ElementRef>(),
            DurationMs = 0,
            PrivacyLevel = Services.Settings.Current.PrivacyLevel.ToString().ToLowerInvariant(),
        });
        throw new BimproxyException(
            ErrorCodes.ScriptRefused,
            "The script changed the BIMproxy settings or approvals. They were put back, and every change of the script was rolled back.",
            "A script can never change what the user decided in the BIMproxy panel.");
    }

    private sealed record SettingsSnapshot(ExpertSettings Expert, ApprovalModeSettings Approval, FilesSettings Files, WriteThresholds Thresholds, PrivacyLevel Privacy, PrivacyLevel RequestedPrivacy, bool CentralActions, int PendingApprovals)
    {
        public static SettingsSnapshot Take(ToolHandlerServices services)
        {
            BimproxySettings current = services.Settings.Current;
            return new SettingsSnapshot(
                current.EffectiveExpert,
                current.EffectiveApprovalMode,
                current.EffectiveFiles,
                current.EffectiveThresholds,
                current.PrivacyLevel,
                services.Settings.RequestedPrivacyLevel,
                current.CentralActionsEnabled,
                services.Approvals?.PendingCount ?? 0);
        }

        public bool SameAs(SettingsSnapshot other) =>
            Expert.Equals(other.Expert)
            && Approval.Equals(other.Approval)
            && Files.Folders.SequenceEqual(other.Files.Folders)
            && Thresholds.Equals(other.Thresholds)
            && Privacy == other.Privacy
            && RequestedPrivacy == other.RequestedPrivacy
            && CentralActions == other.CentralActions;

        public void Restore(BimproxySettingsStore store)
        {
            _ = store.UpdateExpert(Expert);
            _ = store.UpdateApprovalMode(Approval);
            _ = store.UpdateFiles(Files);
            _ = store.UpdateThresholds(Thresholds);
            _ = store.RestorePrivacyLevel(Privacy);
            _ = store.RestoreRequestedPrivacyLevel(RequestedPrivacy);
            _ = store.UpdateCentralActionsEnabled(CentralActions);
        }
    }

    private static BimproxyException ApprovalRequired(ExecuteCsharpCompiledRequest request) =>
        new(
            ErrorCodes.ConfirmationRequired,
            "The user must approve this script in the BIMproxy window before it runs.",
            "Waiting for the user to approve or refuse this script in the BIMproxy window in Revit.",
            ErrorDetails.Technical(
                ("summary", "Run a C# script (" + request.Mode + " mode)."),
                ("createCount", "0"),
                ("modifyCount", "0"),
                ("deleteCount", "0"),
                ("reversible", "false"),
                ("effectiveRisk", "script"),
                ("reason", string.Join(",", request.Notes ?? [])),
                ("tool", ExecuteCsharpTool.Name),
                ("approvalTarget", ApprovalProtocol.RevitApprovalTarget)));

    private static byte[] DecodeAssembly(string base64)
    {
        try
        {
            byte[] bytes = Convert.FromBase64String(base64);
            return bytes.Length is > 0 and <= MaxAssemblyBytes ? bytes : throw NotPrepared();
        }
        catch (FormatException)
        {
            throw NotPrepared();
        }
    }

    private static BimproxyException NotPrepared() =>
        new(
            ErrorCodes.InvalidArguments,
            "The script was not prepared by the BIMproxy server (missing or invalid compiled assembly or seal). Nothing was run.",
            "Call execute_csharp on its own through run_write_tool with 'code', 'purpose' and 'mode'; never inside execute_batch.");
}
