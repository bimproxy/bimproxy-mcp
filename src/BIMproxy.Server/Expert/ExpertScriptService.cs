// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools.Expert;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Expert;
using BIMproxy.Core.Writes;
using BIMproxy.Server.Tools;
using BIMproxy.Core.Privacy;

namespace BIMproxy.Server.Expert;

/// <summary>Where the server asks Revit to run a compiled script (the call to the add-in, with the deadline of the bridge).</summary>
internal delegate Task<ToolCallResult> RunInRevit(JsonElement Arguments, CancellationToken CancellationToken);

/// <summary>Shows the approval card in the BIMproxy window (non-blocking for Revit) and waits for the decision.</summary>
internal delegate Task<ApprovalWaitOutcome> RequestScriptApproval(ApprovalRequestMessage Request, CancellationToken CancellationToken);

/// <summary>
/// Server side of <c>execute_csharp</c> (ADR 0027): checks that expert mode is on, compiles and checks the code
/// with Roslyn against the Revit installation, answers the AI itself for a dry run, a compile error or a
/// refusal, and otherwise sends the sealed assembly to Revit
/// </summary>
internal sealed class ExpertScriptService
{
    private readonly Func<ExpertSettings> _settings;
    private readonly Func<CancellationToken, Task<SessionInfo>> _session;
    private readonly Func<SessionInfo, int, ScriptCompiler?> _compilerFor;
    private readonly EgressFilter _egress;
    private readonly ScriptModuleStore? _modules;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="settings">Reads the expert settings the user chose</param>
    /// <param name="session">Gets the session of the Revit the server talks to</param>
    /// <param name="compilerFor">Gets the compiler for a Revit session and year</param>
    /// <param name="egress">The server's egress filter (errors and dry runs never contain model text)</param>
    /// <param name="modules">The saved script modules (read only here); null when modules are not available</param>
    public ExpertScriptService(
        Func<ExpertSettings> settings,
        Func<CancellationToken, Task<SessionInfo>> session,
        Func<SessionInfo, int, ScriptCompiler?> compilerFor,
        EgressFilter egress,
        ScriptModuleStore? modules = null)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _compilerFor = compilerFor ?? throw new ArgumentNullException(nameof(compilerFor));
        _egress = egress ?? throw new ArgumentNullException(nameof(egress));
        _modules = modules;
    }

    /// <summary>Runs a script call.</summary>
    /// <param name="arguments">Arguments given by the AI</param>
    /// <param name="callId">Correlation id</param>
    /// <param name="clientName">Raw MCP client name, shown on the approval card</param>
    /// <param name="runInRevit">Sends the arguments built for the add-in</param>
    /// <param name="requestApproval">Shows the approval card and waits; null refuses every script that needs approval</param>
    /// <param name="cancellationToken">Cancellation token</param>
    public async Task<ToolCallResult> ExecuteAsync(
        JsonElement arguments,
        string callId,
        string? clientName,
        RunInRevit runInRevit,
        RequestScriptApproval? requestApproval,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(runInRevit);
        try
        {
            return await ExecuteCoreAsync(arguments, callId, clientName, runInRevit, requestApproval, cancellationToken).ConfigureAwait(false);
        }
        catch (BimproxyException ex)
        {
            return _egress.Failure(ex, callId);
        }
    }

    private async Task<ToolCallResult> ExecuteCoreAsync(
        JsonElement arguments,
        string callId,
        string? clientName,
        RunInRevit runInRevit,
        RequestScriptApproval? requestApproval,
        CancellationToken cancellationToken)
    {
        ExecuteCsharpRequest request = Parse(arguments);
        int timeout = request.TimeoutSeconds ?? ExecuteCsharpTool.DefaultTimeoutSeconds;
        ScriptToRun script = Resolve(request);
        Validate(script, timeout);
        string? inputJson = ReadInput(request, arguments);

        (SessionInfo session, ScriptPolicy policy, ScriptCompilation compiled) = await CompileAsync(script.Code, cancellationToken).ConfigureAwait(false);

        if (inputJson is not null && !compiled.SupportsInput)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "This Revit does not give System.Text.Json to scripts, so 'input' is not available. Nothing was sent to Revit.",
                "Leave 'input' out and write the data into the code.");
        }

        if (request.DryRun)
        {
            return DryRunResult(script.Mode, compiled.Notes);
        }

        byte[] assembly = compiled.Assembly!;
        string seal = ScriptSeal.Compute(session.Token, script.Code, assembly, script.Mode, policy.AllowFilesAndNetwork, policy.AllowPrograms, inputJson, script.Module?.Name);
        var forRevit = new ExecuteCsharpCompiledRequest
        {
            Code = script.Code,
            Purpose = script.Purpose,
            Mode = script.Mode,
            Module = script.Module?.Name,
            ModuleSha256 = script.Module?.CodeSha256,
            TimeoutSeconds = timeout,
            Assembly = Convert.ToBase64String(assembly),
            AllowFilesAndNetwork = policy.AllowFilesAndNetwork,
            AllowPrograms = policy.AllowPrograms,
            Notes = compiled.Notes,
            AliasTokens = inputJson is null
                ? ScriptLiteralAliases.FindTokens(script.Code)
                : [.. System.Linq.Enumerable.Union(ScriptLiteralAliases.FindTokens(script.Code), ScriptLiteralAliases.FindTokensInJson(inputJson), StringComparer.Ordinal)],
            InputJson = inputJson,
            Seal = seal,
            DocumentId = request.DocumentId,
            IdempotencyKey = request.IdempotencyKey,
            ModelVersion = request.ModelVersion,
            OnWarning = request.OnWarning,
            AcceptWarnings = request.AcceptWarnings,
            Confirm = false,
            DryRun = false,
        };
        JsonElement payload = JsonSerializer.SerializeToElement(forRevit, ContractsJsonContext.Default.ExecuteCsharpCompiledRequest);
        // The card says in the user's language that this is a saved module, approved on a date and unchanged (data, not a sentence).
        string cardPurpose = script.Module is null || string.IsNullOrWhiteSpace(request.Purpose)
            ? script.Purpose
            : script.Purpose + " " + request.Purpose.Trim();
        return await ApproveAndRunAsync(
            payload,
            callId,
            clientName,
            ExecuteCsharpTool.Name,
            cardPurpose,
            cardPurpose,
            ApprovalText(script.Code, inputJson),
            ScriptSeal.ApprovalHash(script.Code, inputJson),
            compiled.Notes,
            "run the script",
            runInRevit,
            requestApproval,
            cancellationToken,
            script.Module?.Name,
            script.Module?.SavedAtUtc).ConfigureAwait(false);
    }

    /// <summary>
    /// Sends the call to Revit; when Revit asks for the user's approval, shows the card and, on a click, sends the call again
    /// (Revit consumes the grant bound to this code). Anything else Revit answers is returned as it is.
    /// </summary>
    private async Task<ToolCallResult> ApproveAndRunAsync(
        JsonElement payload,
        string callId,
        string? clientName,
        string tool,
        string summary,
        string purpose,
        string code,
        string codeHash,
        IReadOnlyList<string> notes,
        string action,
        RunInRevit runInRevit,
        RequestScriptApproval? requestApproval,
        CancellationToken cancellationToken,
        string? module = null,
        DateTimeOffset? moduleApprovedAtUtc = null)
    {
        ToolCallResult result = await runInRevit(payload, cancellationToken).ConfigureAwait(false);
        if (!ConfirmationFlow.TryExtractConfirmationDetails(result, out ConfirmationPromptInfo? prompt)
            || !string.Equals(prompt!.ApprovalTarget, ApprovalProtocol.RevitApprovalTarget, StringComparison.Ordinal))
        {
            return result;
        }

        DateTimeOffset now = DateTimeOffset.UtcNow;
        var card = new ApprovalRequestMessage(
            ApprovalId: Guid.NewGuid().ToString("N"),
            CallId: callId,
            Tool: tool,
            Summary: summary,
            CreateCount: 0,
            ModifyCount: 0,
            DeleteCount: 0,
            Reversible: false,
            EffectiveRisk: "script",
            Reason: string.Join(",", notes),
            RequestedAtUtc: now,
            ExpiresAtUtc: now,
            ClientName: clientName,
            Code: code,
            CodeHash: codeHash,
            Purpose: purpose,
            Module: module,
            ModuleApprovedAtUtc: moduleApprovedAtUtc);
        ApprovalWaitOutcome outcome = requestApproval is null
            ? ApprovalWaitOutcome.Unavailable
            : await requestApproval(card, cancellationToken).ConfigureAwait(false);
        if (outcome != ApprovalWaitOutcome.Approved)
        {
            throw new BimproxyException(
                ErrorCodes.UserRefused,
                outcome == ApprovalWaitOutcome.Refused
                    ? "The user refused to " + action + ". Nothing was changed."
                    : "The user did not approve it (no answer in time, or the approval card could not be shown). Nothing was done.",
                "Do not retry the same call. Ask the user what they want instead, or use another BIMproxy tool.");
        }

        ToolCallResult replayed = await runInRevit(payload, cancellationToken).ConfigureAwait(false);
        return ConfirmationFlow.TryExtractConfirmationDetails(replayed, out _)
            ? _egress.Failure(new BimproxyException(ErrorCodes.UserRefused, "The approval was not accepted by Revit. Nothing was done.", "Ask the user to try again."), callId)
            : replayed;
    }

    /// <summary>The script a call runs: the code of the AI, or the code of a module the user approved.</summary>
    internal sealed record ScriptToRun(string Code, string Purpose, string Mode, ScriptModule? Module);

    // The code, purpose and mode of the call: given by the AI, or read from the module (checked again: signature and hash).
    private ScriptToRun Resolve(ExecuteCsharpRequest request)
    {
        if (request.Module is null)
        {
            if (request.Code is null || request.Purpose is null || request.Mode is null)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "'code', 'purpose' and 'mode' are required (or 'module', to run a saved module).",
                    "Send the code, the purpose and the mode, or the name of a module from manage_script_modules list.");
            }

            return new ScriptToRun(request.Code, request.Purpose.Trim(), request.Mode, null);
        }

        if (request.Code is not null)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'module' and 'code' are exclusive.",
                "Run a module with 'module' (and 'input'), or a new script with 'code'. To keep a new script, use manage_script_modules save.");
        }

        if (_modules is null)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "Script modules are not available.", "Send the code of the script.");
        }

        ScriptModuleProblem problem = _modules.TryGet(request.Module, out ScriptModule? module);
        if (problem == ScriptModuleProblem.Unreadable && !_modules.Exists(request.Module))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "There is no module with this name.",
                "Call manage_script_modules with operation 'list' to see the saved modules, or send the code of the script.");
        }

        if (module is null)
        {
            throw new BimproxyException(
                ErrorCodes.ScriptRefused,
                "This module does not verify: its file was changed outside BIMproxy, so it is not run.",
                "Tell the user. They can delete the module in the BIMproxy panel (Settings, Expert mode), and you can save the script again with manage_script_modules save.");
        }

        if (request.Mode is not null && !string.Equals(request.Mode, module.Mode, StringComparison.Ordinal))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "The mode of a module cannot be changed: this module is '" + module.Mode + "'.",
                "Leave 'mode' out: it comes from the module.");
        }

        if (request.Purpose is not null && (HasInvisibleCharacters(request.Purpose) || request.Purpose.Length > ExecuteCsharpTool.MaxPurposeLength))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "The purpose of this run is too long or contains an invisible character.",
                "Leave 'purpose' out (the module has its own), or say in one sentence what this run does.");
        }

        return new ScriptToRun(module.Code, module.Purpose, module.Mode, module);
    }

    /// <summary>
    /// Saves a script as a module (<c>manage_script_modules</c> <c>save</c>): compiles and checks the code with the settings of
    /// this moment like a dry run, then asks Revit, which stores it only after the user approved it on a card that shows the code,
    /// in every mode.
    /// </summary>
    /// <param name="arguments">Arguments given by the AI</param>
    /// <param name="callId">Correlation id</param>
    /// <param name="clientName">Raw MCP client name, shown on the approval card</param>
    /// <param name="runInRevit">Sends the arguments built for the add-in</param>
    /// <param name="requestApproval">Shows the approval card and waits; null refuses</param>
    /// <param name="cancellationToken">Cancellation token</param>
    public async Task<ToolCallResult> SaveModuleAsync(
        JsonElement arguments,
        string callId,
        string? clientName,
        RunInRevit runInRevit,
        RequestScriptApproval? requestApproval,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(runInRevit);
        try
        {
            ManageScriptModulesRequest request = ParseModules(arguments);
            if (!string.Equals(request.Operation, "save", StringComparison.Ordinal))
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "This path only saves.", "Use operation 'save'.");
            }

            if (!ScriptModuleStore.IsValidName(request.Name))
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "The module name must be " + ManageScriptModulesTool.MinNameLength.ToString(CultureInfo.InvariantCulture) + " to " + ManageScriptModulesTool.MaxNameLength.ToString(CultureInfo.InvariantCulture) + " characters: lower-case letters, digits and dashes.",
                    "Choose a name such as 'number-doors'.");
            }

            if (request.Code is null || request.Purpose is null || request.Mode is null)
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "'save' needs 'name', 'purpose', 'mode' and 'code'.", "Send all four.");
            }

            string purpose = request.Purpose.Trim();
            ValidateScript(request.Code, purpose, request.Mode);
            if (Encoding.UTF8.GetByteCount(request.Code) > ManageScriptModulesTool.MaxCodeBytes)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "The code is larger than " + (ManageScriptModulesTool.MaxCodeBytes / 1024).ToString(CultureInfo.InvariantCulture) + " KB.",
                    "Split the script, or keep only the part that is worth reusing.");
            }

            (SessionInfo session, ScriptPolicy policy, ScriptCompilation compiled) = await CompileAsync(request.Code, cancellationToken).ConfigureAwait(false);
            var forRevit = new ManageScriptModulesWireRequest
            {
                Operation = "save",
                Name = request.Name,
                Purpose = purpose,
                Mode = request.Mode,
                Code = request.Code,
                AllowFilesAndNetwork = policy.AllowFilesAndNetwork,
                AllowPrograms = policy.AllowPrograms,
                Notes = compiled.Notes,
                Seal = ScriptSeal.ComputeModule(session.Token, request.Name!, purpose, request.Mode, request.Code, policy.AllowFilesAndNetwork, policy.AllowPrograms),
            };
            JsonElement payload = JsonSerializer.SerializeToElement(forRevit, ContractsJsonContext.Default.ManageScriptModulesWireRequest);
            string summary = "Save as module " + request.Name + " (" + request.Mode + ").";
            return await ApproveAndRunAsync(
                payload,
                callId,
                clientName,
                ManageScriptModulesTool.Name,
                summary,
                purpose,
                request.Code,
                ScriptSeal.ModuleSaveApprovalHash(request.Code, request.Name!, request.Mode),
                compiled.Notes,
                "save the module",
                runInRevit,
                requestApproval,
                cancellationToken,
                request.Name).ConfigureAwait(false);
        }
        catch (BimproxyException ex)
        {
            return _egress.Failure(ex, callId);
        }
    }

    // Expert mode on, then the code compiled and checked against the Revit installation with the settings of this moment.
    private async Task<(SessionInfo Session, ScriptPolicy Policy, ScriptCompilation Compiled)> CompileAsync(string code, CancellationToken cancellationToken)
    {
        ExpertSettings settings = _settings();
        if (!settings.ScriptsEnabled)
        {
            throw new BimproxyException(
                ErrorCodes.ExpertModeOff,
                "Expert mode is off, so no script can run.",
                "Ask the user to turn on expert mode in the BIMproxy panel in Revit (Settings, Expert mode). You cannot change this setting. Use the other BIMproxy tools meanwhile.");
        }

        SessionInfo session = await _session(cancellationToken).ConfigureAwait(false);
        int year = ParseYear(session.HostVersion);
        ScriptCompiler compiler = _compilerFor(session, year)
            ?? throw new BimproxyException(
                ErrorCodes.RevitUnavailable,
                "BIMproxy could not find the Revit installation to compile the script against.",
                "Check that Revit is still running, then retry. If it keeps failing, ask the user to restart Revit.");

        var policy = new ScriptPolicy(settings.AllowFilesAndNetwork, settings.AllowPrograms);
        ScriptCompilation compiled = compiler.Compile(code, policy);
        if (compiled.Errors.Count > 0)
        {
            throw CompileError(compiled.Errors);
        }

        if (compiled.Violations.Count > 0)
        {
            throw Refusal(compiled.Violations, settings);
        }

        return (session, policy, compiled);
    }

    private static ManageScriptModulesRequest ParseModules(JsonElement arguments)
    {
        try
        {
            return arguments.Deserialize(ContractsJsonContext.Default.ManageScriptModulesRequest)
                ?? throw new BimproxyException(ErrorCodes.InvalidArguments, "Arguments must be a JSON object.");
        }
        catch (JsonException ex)
        {
            throw ArgumentErrors.Describe(ex, arguments, ContractsJsonContext.Default.ManageScriptModulesRequest, ManageScriptModulesTool.Name);
        }
    }

    private static ExecuteCsharpRequest Parse(JsonElement arguments)
    {
        try
        {
            return arguments.Deserialize(ContractsJsonContext.Default.ExecuteCsharpRequest)
                ?? throw new BimproxyException(ErrorCodes.InvalidArguments, "Arguments must be a JSON object.");
        }
        catch (JsonException ex)
        {
            throw ArgumentErrors.Describe(ex, arguments, ContractsJsonContext.Default.ExecuteCsharpRequest, ExecuteCsharpTool.Name);
        }
    }

    /// <summary>Longest part of the input shown on the approval card, in characters.</summary>
    internal const int MaxInputShown = 2000;

    /// <summary>The text of the approval card: the code, then the input as the AI sent it (aliases), cut when long.</summary>
    internal static string ApprovalText(string code, string? inputJson)
    {
        if (inputJson is null)
        {
            return code;
        }

        string shown = inputJson.Length <= MaxInputShown
            ? inputJson
            : string.Concat(inputJson.AsSpan(0, MaxInputShown), "…(", (inputJson.Length - MaxInputShown).ToString(CultureInfo.InvariantCulture), " more chars)");
        return code + "\n\n// input (as sent by the AI):\n" + shown;
    }

    // The JSON text of 'input' as the client sent it, or null when there is none; the seal covers exactly this text.
    private static string? ReadInput(ExecuteCsharpRequest request, JsonElement arguments)
    {
        if (request.Input is null)
        {
            return null;
        }

        foreach (JsonProperty property in arguments.EnumerateObject())
        {
            if (!string.Equals(property.Name, "input", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string json = property.Value.GetRawText();
            if (Encoding.UTF8.GetByteCount(json) > ExecuteCsharpTool.MaxInputBytes)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "'input' is larger than " + (ExecuteCsharpTool.MaxInputBytes / 1024).ToString(CultureInfo.InvariantCulture) + " KB.",
                    "Send less data, or let the script read it from the model.");
            }

            return json;
        }

        return null;
    }

    // Invisible and direction-changing characters let the code shown to the user differ from the code that runs.
    private static bool HasInvisibleCharacters(string text)
    {
        foreach (Rune rune in text.EnumerateRunes())
        {
            if (IsInvisible(rune))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsInvisible(Rune rune)
    {
        int value = rune.Value;
        if (value is '\t' or '\r' or '\n')
        {
            return false;
        }

        if (value is 0xFFFD or 0x115F or 0x1160 or 0x3164 or 0xFFA0 or 0x2800 or 0x034F or 0x17B4 or 0x17B5
            || value is >= 0xE0000 and <= 0xE007F
            || value is >= 0xFE00 and <= 0xFE0F
            || value is >= 0xE0100 and <= 0xE01EF
            || value is >= 0x180B and <= 0x180F)
        {
            return true;
        }

        return Rune.GetUnicodeCategory(rune) is UnicodeCategory.Format or UnicodeCategory.Control;
    }

    private static void Validate(ScriptToRun script, int timeout)
    {
        ValidateScript(script.Code, script.Purpose, script.Mode);
        if (timeout < 1 || timeout > ExecuteCsharpTool.MaxTimeoutSeconds)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "The time limit is out of range.",
                "Use 'timeoutSeconds' between 1 and " + ExecuteCsharpTool.MaxTimeoutSeconds.ToString(CultureInfo.InvariantCulture) + ".");
        }
    }

    // What the user reads must be what runs, and the size limits of the code and of the purpose.
    private static void ValidateScript(string code, string purpose, string mode)
    {
        if (HasInvisibleCharacters(code ?? string.Empty) || HasInvisibleCharacters(purpose ?? string.Empty))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "The code or the purpose contains an invisible or direction-changing character.",
                "Remove control, zero-width and bidirectional characters (only tab, CR and LF are accepted): what the user reads must be what runs.");
        }

        if (string.IsNullOrWhiteSpace(code) || code.Length > ExecuteCsharpTool.MaxCodeLength)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "The code is empty or too long.",
                "Send between 1 and " + ExecuteCsharpTool.MaxCodeLength.ToString(CultureInfo.InvariantCulture) + " characters of C#.");
        }

        if (string.IsNullOrWhiteSpace(purpose) || purpose.Length > ExecuteCsharpTool.MaxPurposeLength)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "The purpose is empty or too long.",
                "Say in one sentence (at most " + ExecuteCsharpTool.MaxPurposeLength.ToString(CultureInfo.InvariantCulture) + " characters) what the script does: the user reads it before approving.");
        }

        if (mode is not ("read" or "write"))
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "The mode must be 'read' or 'write'.", "Use 'read' when the script must not change the model, otherwise 'write'.");
        }
    }

    private static int ParseYear(string hostVersion) =>
        int.TryParse(hostVersion, NumberStyles.None, CultureInfo.InvariantCulture, out int year) ? year : 0;

    private static BimproxyException CompileError(IReadOnlyList<ScriptDiagnostic> errors)
    {
        var pairs = new List<(string Key, string Value)>(errors.Count + 1)
        {
            ("errorCount", errors.Count.ToString(CultureInfo.InvariantCulture)),
        };
        for (int i = 0; i < errors.Count; i++)
        {
            ScriptDiagnostic error = errors[i];
            pairs.Add(("error" + (i + 1).ToString(CultureInfo.InvariantCulture), string.Format(CultureInfo.InvariantCulture, "line {0}, column {1}: {2} {3}", error.Line, error.Column, error.Id, error.Message)));
        }

        return new BimproxyException(
            ErrorCodes.ScriptCompileFailed,
            "The script does not compile. Nothing was sent to Revit.",
            "Fix the errors (line and column refer to your code) and call again. Statements are the body of Execute(ScriptContext ctx); 'ctx', Autodesk.Revit.DB, Autodesk.Revit.UI, System, System.Linq and System.Collections.Generic are available.",
            ErrorDetails.Technical(pairs.ToArray()));
    }

    private static BimproxyException Refusal(IReadOnlyList<ScriptViolation> violations, ExpertSettings settings)
    {
        var pairs = new List<(string Key, string Value)>(violations.Count + 1)
        {
            ("violationCount", violations.Count.ToString(CultureInfo.InvariantCulture)),
        };
        for (int i = 0; i < Math.Min(violations.Count, 20); i++)
        {
            ScriptViolation violation = violations[i];
            pairs.Add(("violation" + (i + 1).ToString(CultureInfo.InvariantCulture), string.Format(CultureInfo.InvariantCulture, "line {0}, column {1} [{2}]: {3}", violation.Line, violation.Column, violation.Rule, violation.Message)));
        }

        IReadOnlyList<ScriptRuleGroup> groups = ScriptStaticChecker.GroupsOf(violations);
        string hint = System.Linq.Enumerable.Contains(groups, ScriptRuleGroup.Programs)
            ? "Rewrite the script with the Revit API, strings, numbers, collections and Linq only; reflection, threads, windows, events and anything outside the allow-list are refused, and only the user can lift that by turning on 'Start programs' (full trust, no check at all) in the BIMproxy panel: you cannot change it"
            : "Rewrite the script without files, network and Revit save/export/import/open methods; only the user can allow them in the BIMproxy panel (Settings, Expert mode): you cannot change it";
        hint += settings.AllowFilesAndNetwork || settings.AllowPrograms ? " (the user already allowed part of it)." : ".";
        return new BimproxyException(
            ErrorCodes.ScriptRefused,
            "The script uses something the checks refuse. Nothing was sent to Revit.",
            hint,
            ErrorDetails.Technical(pairs.ToArray()));
    }

    private ToolCallResult DryRunResult(string mode, IReadOnlyList<string> notes)
    {
        var data = new WriteResult<ExecuteCsharpResult>(
            new ExecuteCsharpResult(mode, Compiled: true, Executed: false, Approval: "not_run", DurationMs: 0, Result: null, ResultBytes: 0, Logs: [], Notes: notes),
            DryRun: true,
            Summary: "The script compiled and passed the static checks; it was not run (dry run).",
            Created: [],
            Modified: [],
            Deleted: [],
            Changes: [],
            TotalChanges: 0,
            Undo: UndoAvailability.Unavailable(UndoUnavailableReasons.DryRun));
        var response = new ToolResponse<WriteResult<ExecuteCsharpResult>>(
            data,
            Document: null,
            ModelVersion: null,
            Units: null,
            UntrustedFields: ExecuteCsharpTool.Descriptor.UntrustedFields,
            Warnings: []);
        return _egress.Success(response, ContractsJsonContext.Default.ToolResponseWriteResultExecuteCsharpResult);
    }
}
