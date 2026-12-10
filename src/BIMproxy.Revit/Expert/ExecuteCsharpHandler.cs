// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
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
using BIMproxy.Revit.Hosting;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Expert;

/// <summary>
/// <c>execute_csharp</c> (toolset <c>expert</c>, ADR 0027): runs the script the server compiled and sealed, inside the write pipeline (one assimilated
/// <c>TransactionGroup</c>, one undo entry, audit entry with the code). The add-in does not trust the server blindly: expert mode must be on in the
/// live settings, the seal must match the code and the assembly, and "Ask each time" shows the code to the user and waits for Run.
/// </summary>
public sealed class ExecuteCsharpHandler : RevitWriteHandler<ExecuteCsharpCompiledRequest, ExecuteCsharpResult>
{
    /// <summary>Reason given when a script changed existing elements: <c>undo_action</c> only deletes what a script created.</summary>
    public const string UseRevitUndoReason = "use_revit_undo";

    /// <summary>Approval label recorded when the user pressed Run.</summary>
    public const string ApprovedLabel = "approved-script";

    /// <summary>Approval label recorded when the user trusted scripts until Revit closes.</summary>
    public const string TrustedLabel = "trusted-script";

    private const int MaxAssemblyBytes = 8 * 1024 * 1024;

    private readonly ExpertSession _session;
    private readonly IAuditJournal _journal;
    private readonly HostIdentity _identity;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    /// <param name="text">Model text factory.</param>
    /// <param name="session">Expert session (seal key).</param>
    /// <param name="journal">Audit journal (a script that tampers with the settings is journaled).</param>
    /// <param name="identity">Host identity.</param>
    public ExecuteCsharpHandler(ToolHandlerServices services, ModelTextFactory text, ExpertSession session, IAuditJournal journal, HostIdentity identity)
        : base(services)
    {
        _ = text ?? throw new ArgumentNullException(nameof(text));
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _journal = journal ?? throw new ArgumentNullException(nameof(journal));
        _identity = identity ?? throw new ArgumentNullException(nameof(identity));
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
            || request.Assembly.Length > MaxAssemblyBytes * 4 / 3 + 8)
        {
            throw NotPrepared();
        }

        // The user's setting is read live here, not from what the server believed: the user may have switched it off a moment ago.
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
        if (token is null || !ScriptSeal.Verify(token, request.Code, assembly, request.Mode, request.AllowFilesAndNetwork, request.AllowPrograms, request.Seal))
        {
            throw NotPrepared();
        }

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

    /// <inheritdoc />
    protected override PolicyDecision PolicyHook(WriteContext<ExecuteCsharpCompiledRequest> context, WritePlan plan)
    {
        ExecuteCsharpCompiledRequest request = context.Request;
        ExpertSettings expert = Services.Settings.Current.EffectiveExpert;
        string label;
        if (expert.Mode == ExpertMode.AskEachTime)
        {
            // The approval card of the BIMproxy window (top-right, same as every approval): the server shows it and waits without blocking
            // Revit, then replays the call. Only a click of the user issues the single-use grant consumed here.
            if (Services.Approvals?.TryConsumeGrant(context.CallId, Descriptor.Name, ScriptSeal.CodeHash(request.Code)) != true)
            {
                throw ApprovalRequired(request);
            }

            label = ApprovedLabel;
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
        // The aliases of the string literals of THIS code, resolved before the run into a plain dictionary: the script never gets an object of BIMproxy.
        var aliasMap = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string token in request.AliasTokens ?? [])
        {
            if (Aliases.AliasPattern.IsMatch(token) && request.Code.Contains(token, StringComparison.Ordinal) && context.Egress.TryResolveAlias(token, out string real))
            {
                aliasMap[token] = real;
            }
        }

        // Self-protection (always, even with "Start programs"): what the user decided must be the same after the script.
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
                text => context.Egress.FilterFreeText(text),
                context.CancellationToken);
        }
        finally
        {
            VerifyUntouched(before, context);
        }

        WriteChangeSnapshot changes = context.ChangeLog.Snapshot();
        bool changed = changes.Created.Count + changes.Modified.Count + changes.Deleted.Count > 0;
        bool write = request.Mode == "write";
        if (changed && write)
        {
            // The script committed its own transactions: keep them (without this the pipeline would roll the group back).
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

        if (outcome.WarningsDeleted > 0)
        {
            context.Warn("revit_warning", outcome.WarningsDeleted.ToString(CultureInfo.InvariantCulture) + " Revit warning(s) raised by the script's transactions were dismissed.");
        }

        if (outcome.ErrorsRolledBack > 0)
        {
            context.Warn("revit_error_rolled_back", outcome.ErrorsRolledBack.ToString(CultureInfo.InvariantCulture) + " transaction(s) of the script were rolled back by Revit because of an error.");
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
            Notes: request.Notes ?? []);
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

        // undo_action deletes what the script created and restores values it recorded: a script records none, so only a script that
        // purely created elements is undone completely that way. Anything else is one Ctrl+Z entry in Revit.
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

    // What the user decided (expert mode, approval mode, folders, thresholds) and what is waiting for the user must be the same after the script:
    // otherwise it is put back, the attempt is journaled, and the call fails (the pipeline rolls the model back).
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

    private sealed record SettingsSnapshot(ExpertSettings Expert, ApprovalModeSettings Approval, FilesSettings Files, WriteThresholds Thresholds, PrivacyLevel Privacy, PrivacyLevel RequestedPrivacy, int PendingApprovals)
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
                services.Approvals?.PendingCount ?? 0);
        }

        public bool SameAs(SettingsSnapshot other) =>
            Expert.Equals(other.Expert)
            && Approval.Equals(other.Approval)
            && Files.Folders.SequenceEqual(other.Files.Folders)
            && Thresholds.Equals(other.Thresholds)
            && Privacy == other.Privacy
            && RequestedPrivacy == other.RequestedPrivacy;

        public void Restore(BimproxySettingsStore store)
        {
            _ = store.UpdateExpert(Expert);
            _ = store.UpdateApprovalMode(Approval);
            _ = store.UpdateFiles(Files);
            _ = store.UpdateThresholds(Thresholds);
            _ = store.RestorePrivacyLevel(Privacy);
            _ = store.RestoreRequestedPrivacyLevel(RequestedPrivacy);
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
