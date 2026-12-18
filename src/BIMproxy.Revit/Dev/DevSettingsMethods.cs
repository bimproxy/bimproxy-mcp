// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

#if DEBUG
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Core.Access;
using BIMproxy.Core.Expert;
using BIMproxy.Core.Settings;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.Expert;
using BIMproxy.Revit.UI;
using BIMproxy.Transport.Rpc;

namespace BIMproxy.Revit.Dev;

/// <summary>
/// Sets what the user sets in the panel (tests only: no tool can do it) and reports it: AI access, allowed folders,
/// approval mode and expert mode.
/// </summary>
internal sealed class DevSettingsMethods
{
    private readonly BimproxySettingsStore _settingsStore;
    private readonly PanelViewModel _panelViewModel;
    private readonly ApprovalStateMachine _approvals;
    private readonly DialogAnswerService _dialogs;
    private readonly IAiAccessGate _accessGate;

    public DevSettingsMethods(
        BimproxySettingsStore settingsStore,
        PanelViewModel panelViewModel,
        ApprovalStateMachine approvals,
        DialogAnswerService dialogs,
        IAiAccessGate accessGate)
    {
        _settingsStore = settingsStore;
        _panelViewModel = panelViewModel;
        _approvals = approvals;
        _dialogs = dialogs;
        _accessGate = accessGate;
    }

    public SetAiAccessResult SetAiAccess(SetAiAccessParams request)
    {
        _accessGate.SetEnabled(request.Enabled);
        return new SetAiAccessResult(_accessGate.IsEnabled);
    }

    /// <summary>Sets the allowed folders (tests only; the caller restores the previous ones) or reports them.</summary>
    public DevFilesResult HandleFiles(DevFilesParams request)
    {
        if (request.Folders is not null)
        {
            if (!FilesSettings.TryCreate(request.Folders.Select(f => new AllowedFolder(f.Alias, f.Path, f.Write)), out FilesSettings? files, out string? error))
            {
                throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, error ?? "Invalid folders.");
            }

            _ = _settingsStore.UpdateFiles(files!);
        }

        return new DevFilesResult(_settingsStore.Current.EffectiveFiles.Folders.Select(f => new DevFolder(f.Alias, f.Path, f.Write)).ToList());
    }

    public async Task<DevApprovalModeResult> HandleApprovalModeAsync(DevApprovalModeParams request, CancellationToken cancellationToken)
    {
        string action = string.IsNullOrWhiteSpace(request.Action) ? "status" : request.Action!;
        bool acted = false;
        switch (action)
        {
            case "status":
                break;

            case "configure":
                ApprovalModeSettings current = _settingsStore.Current.EffectiveApprovalMode;
                ApprovalModeSettings updated = current with
                {
                    Enabled = request.Enabled ?? current.Enabled,
                    Write = request.Write ?? current.Write,
                    Destructive = request.Destructive ?? current.Destructive,
                    Script = request.Script ?? current.Script,
                };
                acted = _settingsStore.UpdateApprovalMode(updated);
                if (request.CentralActions is { } central)
                {
                    acted = _settingsStore.UpdateCentralActionsEnabled(central) && acted;
                }

                break;

            case "approve":
                acted = await _panelViewModel.ApproveActiveAsync(cancellationToken).ConfigureAwait(false);
                break;

            case "refuse":
                acted = await _panelViewModel.RefuseActiveAsync(cancellationToken).ConfigureAwait(false);
                break;

            default:
                throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, "Unknown action; expected 'status', 'configure', 'approve' or 'refuse'.");
        }

        ApprovalModeSettings settings = _settingsStore.Current.EffectiveApprovalMode;
        PendingApproval? active = _approvals.ActiveApproval;
        return new DevApprovalModeResult(
            settings.Enabled,
            settings.Write,
            settings.Destructive,
            settings.Script,
            _approvals.PendingCount,
            active?.ApprovalId,
            active?.Tool,
            active?.Summary,
            active?.CreateCount ?? 0,
            active?.ModifyCount ?? 0,
            active?.DeleteCount ?? 0,
            active?.Reversible ?? false,
            acted);
    }

    public DevExpertModeResult HandleExpertMode(DevExpertModeParams request)
    {
        ExpertSettings current = _settingsStore.Current.EffectiveExpert;
        ExpertMode mode = request.Mode?.ToLowerInvariant() switch
        {
            "ask" => ExpertMode.AskEachTime,
            "trust" => ExpertMode.TrustUntilRevitCloses,
            "off" => ExpertMode.Off,
            _ => current.Mode,
        };
        DialogAnswerMode dialogs = request.DialogAnswers?.ToLowerInvariant() switch
        {
            "rules" => DialogAnswerMode.WithMyRules,
            "ai" => DialogAnswerMode.AsTheAiDecides,
            "never" => DialogAnswerMode.Never,
            _ => current.DialogAnswers,
        };
        IReadOnlyList<DialogRule> rules = request.Rules is null
            ? current.DialogRules
            : request.Rules.Select(r => new DialogRule(r.Pattern, r.Button)).ToArray();
        _ = _settingsStore.UpdateExpert(new ExpertSettings(
            mode,
            request.AllowFilesAndNetwork ?? current.AllowFilesAndNetwork,
            request.AllowPrograms ?? current.AllowPrograms,
            dialogs,
            rules));

        ExpertSettings now = _settingsStore.Current.EffectiveExpert;
        return new DevExpertModeResult(
            now.Mode.ToString(),
            now.AllowFilesAndNetwork,
            now.AllowPrograms,
            now.DialogAnswers.ToString(),
            now.DialogRules.Count,
            _dialogs.RecentDialogs);
    }
}

internal sealed record SetAiAccessParams(bool Enabled);

internal sealed record SetAiAccessResult(bool Enabled);

internal sealed record DevFolder(string Alias, string Path, bool Write);

internal sealed record DevFilesParams(IReadOnlyList<DevFolder>? Folders = null);

internal sealed record DevFilesResult(IReadOnlyList<DevFolder> Folders);

internal sealed record DevApprovalModeParams(
    string? Action = null,
    bool? Enabled = null,
    bool? Write = null,
    bool? Destructive = null,
    bool? Script = null,
    bool? CentralActions = null);

internal sealed record DevApprovalModeResult(
    bool Enabled,
    bool Write,
    bool Destructive,
    bool Script,
    int PendingCount,
    string? ActiveApprovalId,
    string? ActiveTool,
    string? ActiveSummary,
    int CreateCount,
    int ModifyCount,
    int DeleteCount,
    bool Reversible,
    bool Acted);

internal sealed record DevExpertRule(string Pattern, string Button);

internal sealed record DevExpertModeParams(
    string? Mode = null,
    bool? AllowFilesAndNetwork = null,
    bool? AllowPrograms = null,
    string? DialogAnswers = null,
    List<DevExpertRule>? Rules = null);

internal sealed record DevExpertModeResult(
    string Mode,
    bool AllowFilesAndNetwork,
    bool AllowPrograms,
    string DialogAnswers,
    int RuleCount,
    IReadOnlyList<string> RecentDialogs);
#endif
