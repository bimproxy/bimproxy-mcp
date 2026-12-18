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
using BIMproxy.Core.Errors;
using BIMproxy.Core.Expert;
using BIMproxy.Core.Privacy;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.Commands.Documents;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Expert;

/// <summary>
/// <c>manage_script_modules</c> (toolset <c>expert</c>, ADR 0037 section 4). The only writer of the module store besides the
/// panel's delete: a module is stored after the user's click on a card that showed its code, in every mode, and only for code
/// the server compiled and checked (seal).
/// </summary>
public sealed class ManageScriptModulesHandler : SessionToolHandler<ManageScriptModulesWireRequest, ManageScriptModulesResult>
{
    private readonly ScriptModuleStore _store;
    private readonly ExpertSession _session;

    /// <summary>Initializes a new instance.</summary>
    public ManageScriptModulesHandler(ToolHandlerServices services, ScriptModuleStore store, ExpertSession session)
        : base(services)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _session = session ?? throw new ArgumentNullException(nameof(session));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => ManageScriptModulesTool.Descriptor;

    /// <inheritdoc />
    protected override JsonTypeInfo<ManageScriptModulesWireRequest> RequestTypeInfo => ContractsJsonContext.Default.ManageScriptModulesWireRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<ManageScriptModulesResult>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseManageScriptModulesResult;

    /// <inheritdoc />
    internal override ManageScriptModulesResult Execute(SessionCall<ManageScriptModulesWireRequest> call)
    {
        // The user's setting is read live: with expert mode off nothing is listed, read or kept.
        if (!Services.Settings.Current.EffectiveExpert.ScriptsEnabled)
        {
            throw new BimproxyException(
                ErrorCodes.ExpertModeOff,
                "Expert mode is off, so script modules cannot be used.",
                "Ask the user to turn on expert mode in the BIMproxy panel in Revit (Settings, Expert mode). You cannot change this setting.");
        }

        ManageScriptModulesWireRequest request = call.Request;
        return request.Operation switch
        {
            "list" => new ManageScriptModulesResult("list", false, _store.List().Select(Info).ToArray(), null),
            "get" => Get(request),
            "delete" => Delete(call),
            "save" => Save(call),
            _ => throw new BimproxyException(ErrorCodes.InvalidArguments, "Unknown operation.", "Use save, list, get or delete."),
        };
    }

    private static ScriptModuleInfo Info(ScriptModuleEntry entry) =>
        entry.Module is { } module
            ? new ScriptModuleInfo(Name(module.Name), Text(module.Purpose), module.Mode, module.SavedAtUtc.ToString("O", CultureInfo.InvariantCulture), "ok")
            : new ScriptModuleInfo(Name(entry.Name), Text(string.Empty), null, null, "invalid");

    // A module name is validated to lower-case letters, digits and dashes: technical.
    private static ModelText Name(string value) => new(value, isTruncated: false, DataClass.Technical);

    // Purposes and code were written by an AI: free text, filtered by the egress like any model text.
    private static ModelText Text(string value) =>
        new(value, isTruncated: false, DataClass.FreeText, aliasCategory: null, renderLimit: ManageScriptModulesTool.MaxCodeBytes);

    private ManageScriptModulesResult Get(ManageScriptModulesWireRequest request)
    {
        string name = RequireName(request);
        ScriptModuleProblem problem = _store.TryGet(name, out ScriptModule? module);
        if (problem == ScriptModuleProblem.Unreadable && !_store.Exists(name))
        {
            throw NoSuchModule();
        }

        // A file that does not verify is reported, and its code is never returned.
        return module is null
            ? new ManageScriptModulesResult("get", false, [Info(new ScriptModuleEntry(name, null, problem))], null)
            : new ManageScriptModulesResult("get", false, [Info(new ScriptModuleEntry(name, module, ScriptModuleProblem.None))], Text(module.Code));
    }

    private ManageScriptModulesResult Delete(SessionCall<ManageScriptModulesWireRequest> call)
    {
        ManageScriptModulesWireRequest request = call.Request;
        string name = RequireName(request);
        if (!_store.Exists(name))
        {
            throw NoSuchModule();
        }

        // The AI sets 'confirm' itself: with "Approve in Revit" on, only the user's click in the BIMproxy window counts.
        bool needsApproval = Services.Settings.Current.EffectiveApprovalMode.RequiresApproval(RiskLevel.Destructive);
        bool approved = needsApproval && Services.Approvals?.TryConsumeGrant(call.CallId, Descriptor.Name) == true;
        if (needsApproval ? !approved : !request.Confirm)
        {
            var details = new List<(string Key, string Value)>
            {
                ("summary", "Delete the script module " + name + "."),
                ("createCount", "0"),
                ("modifyCount", "0"),
                ("deleteCount", "1"),
                ("reversible", "false"),
                ("effectiveRisk", "script"),
                ("reason", "module_delete"),
                ("tool", ManageScriptModulesTool.Name),
            };
            if (needsApproval)
            {
                details.Add(("approvalTarget", ApprovalProtocol.RevitApprovalTarget));
            }

            throw new BimproxyException(
                ErrorCodes.ConfirmationRequired,
                "Deleting a saved module needs the user's agreement.",
                needsApproval
                    ? "Waiting for the user to approve or refuse this deletion in the BIMproxy window in Revit."
                    : "Ask the user to confirm that module " + name + " is deleted, then retry with confirm: true.",
                ErrorDetails.Technical(details.ToArray()));
        }

        if (approved)
        {
            call.ApprovalDecision = ExecuteCsharpHandler.ApprovedLabel;
        }

        return new ManageScriptModulesResult("delete", _store.Delete(name), [], null);
    }

    private ManageScriptModulesResult Save(SessionCall<ManageScriptModulesWireRequest> call)
    {
        ManageScriptModulesWireRequest request = call.Request;
        string name = RequireName(request);
        if (request.Purpose is null || request.Mode is null || request.Code is null
            || string.IsNullOrWhiteSpace(request.Purpose) || request.Purpose.Length > ExecuteCsharpTool.MaxPurposeLength
            || request.Mode is not ("read" or "write")
            || string.IsNullOrWhiteSpace(request.Code) || Encoding.UTF8.GetByteCount(request.Code) > ManageScriptModulesTool.MaxCodeBytes)
        {
            throw NotPrepared();
        }

        // Only code the server compiled and checked with the settings of this moment can be kept.
        string? token = _session.GetToken();
        string purpose = request.Purpose.Trim();
        if (token is null || !ScriptSeal.VerifyModule(token, name, purpose, request.Mode, request.Code, request.AllowFilesAndNetwork, request.AllowPrograms, request.Seal))
        {
            throw NotPrepared();
        }

        ExpertSettings expert = Services.Settings.Current.EffectiveExpert;
        if ((request.AllowFilesAndNetwork && !expert.AllowFilesAndNetwork) || (request.AllowPrograms && !expert.AllowPrograms))
        {
            throw new BimproxyException(
                ErrorCodes.ScriptRefused,
                "The user changed what scripts may do since this code was checked. Nothing was saved.",
                "Call manage_script_modules save again: the code is checked again against the current settings.");
        }

        // What cannot be saved is refused before the user is asked.
        if (_store.Exists(name))
        {
            _ = _store.TryGet(name, out ScriptModule? current);
            if (current is not null
                && string.Equals(current.Code, request.Code, StringComparison.Ordinal)
                && string.Equals(current.Mode, request.Mode, StringComparison.Ordinal)
                && string.Equals(current.Purpose, purpose, StringComparison.Ordinal))
            {
                call.Warn("module_unchanged", "This module was already saved with the same code, mode and purpose: nothing was changed.");
                return new ManageScriptModulesResult("save", false, [Info(new ScriptModuleEntry(name, current, ScriptModuleProblem.None))], null);
            }

            throw NameTaken(name);
        }

        if (_store.List().Count >= ManageScriptModulesTool.MaxModules)
        {
            throw TooMany();
        }

        // In every mode, "trust" included: the user's click on the code is what stores a module.
        if (Services.Approvals?.TryConsumeGrant(call.CallId, Descriptor.Name, ScriptSeal.ModuleSaveApprovalHash(request.Code, name, request.Mode)) != true)
        {
            throw ApprovalRequired(name, request);
        }

        call.ApprovalDecision = ExecuteCsharpHandler.ApprovedLabel;
        switch (_store.Save(name, purpose, request.Mode, request.Code))
        {
            case ScriptModuleSaveOutcome.Saved:
                _ = _store.TryGet(name, out ScriptModule? saved);
                return new ManageScriptModulesResult(
                    "save",
                    true,
                    saved is null ? [] : [Info(new ScriptModuleEntry(name, saved, ScriptModuleProblem.None))],
                    null);
            case ScriptModuleSaveOutcome.NameTaken or ScriptModuleSaveOutcome.Unchanged:
                throw NameTaken(name);
            case ScriptModuleSaveOutcome.TooMany:
                throw TooMany();
            case ScriptModuleSaveOutcome.Invalid:
                throw NotPrepared();
            default:
                throw new BimproxyException(
                    ErrorCodes.InternalError,
                    "The module could not be stored: it could not be signed or written.",
                    "Tell the user. Expert mode must have been turned on at least once in this Windows account, and the BIMproxy settings folder must be writable.");
        }
    }

    private static string RequireName(ManageScriptModulesWireRequest request) =>
        ScriptModuleStore.IsValidName(request.Name)
            ? request.Name!
            : throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "The module name must be " + ManageScriptModulesTool.MinNameLength.ToString(CultureInfo.InvariantCulture) + " to " + ManageScriptModulesTool.MaxNameLength.ToString(CultureInfo.InvariantCulture) + " characters: lower-case letters, digits and dashes.",
                "Call manage_script_modules with operation 'list' to see the names.");

    private static BimproxyException NoSuchModule() =>
        new(ErrorCodes.InvalidArguments, "There is no module with this name.", "Call manage_script_modules with operation 'list' to see the saved modules.");

    private static BimproxyException NameTaken(string name) =>
        new(
            ErrorCodes.InvalidArguments,
            "A module named " + name + " already exists with other code, mode or purpose, or its file does not verify. A module cannot be changed.",
            "Choose another name, or delete the module first (operation 'delete') and save again: the user approves each save.");

    private static BimproxyException TooMany() =>
        new(
            ErrorCodes.LimitExceeded,
            "There are already " + ManageScriptModulesTool.MaxModules.ToString(CultureInfo.InvariantCulture) + " modules.",
            "Delete a module that is no longer useful (operation 'delete'), then save again.");

    private static BimproxyException NotPrepared() =>
        new(
            ErrorCodes.InvalidArguments,
            "The module was not prepared by the BIMproxy server (missing or invalid seal, or a field out of range). Nothing was saved.",
            "Call manage_script_modules save with 'name', 'purpose', 'mode' and 'code' through run_write_tool.");

    private static BimproxyException ApprovalRequired(string name, ManageScriptModulesWireRequest request) =>
        new(
            ErrorCodes.ConfirmationRequired,
            "The user must approve saving this module in the BIMproxy window before it is stored.",
            "Waiting for the user to approve or refuse the module in the BIMproxy window in Revit.",
            ErrorDetails.Technical(
                ("summary", "Save the script module " + name + " (" + request.Mode + " mode)."),
                ("createCount", "0"),
                ("modifyCount", "0"),
                ("deleteCount", "0"),
                ("reversible", "false"),
                ("effectiveRisk", "script"),
                ("reason", string.Join(",", request.Notes ?? [])),
                ("tool", ManageScriptModulesTool.Name),
                ("approvalTarget", ApprovalProtocol.RevitApprovalTarget)));
}
