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
/// <param name="Arguments">Arguments of <c>execute_csharp</c> for the add-in.</param>
/// <param name="CancellationToken">Cancellation token.</param>
internal delegate Task<ToolCallResult> RunInRevit(JsonElement Arguments, CancellationToken CancellationToken);

/// <summary>Shows the approval card in the BIMproxy window (non-blocking for Revit) and waits for the decision, with the timeout of every approval.</summary>
/// <param name="Request">What the card shows.</param>
/// <param name="CancellationToken">Cancellation token.</param>
internal delegate Task<ApprovalWaitOutcome> RequestScriptApproval(ApprovalRequestMessage Request, CancellationToken CancellationToken);

/// <summary>
/// Server side of <c>execute_csharp</c> (ADR 0027): checks that expert mode is on, compiles and checks the code with Roslyn against the
/// Revit installation, answers the AI itself for a dry run, a compile error or a refusal, and otherwise sends the sealed assembly to Revit.
/// The settings are read from what the user chose; the add-in checks them again (it holds the live settings, the server only a copy).
/// </summary>
internal sealed class ExpertScriptService
{
    private readonly Func<ExpertSettings> _settings;
    private readonly Func<CancellationToken, Task<SessionInfo>> _session;
    private readonly Func<SessionInfo, int, ScriptCompiler?> _compilerFor;
    private readonly EgressFilter _egress;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="settings">Reads the expert settings the user chose (the settings file of the user).</param>
    /// <param name="session">Gets the session of the Revit the server talks to (its token, process id and version).</param>
    /// <param name="compilerFor">Gets the compiler for a Revit session and year, or null when its installation cannot be found.</param>
    /// <param name="egress">The server's egress filter (errors and dry runs never contain model text).</param>
    public ExpertScriptService(
        Func<ExpertSettings> settings,
        Func<CancellationToken, Task<SessionInfo>> session,
        Func<SessionInfo, int, ScriptCompiler?> compilerFor,
        EgressFilter egress)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _compilerFor = compilerFor ?? throw new ArgumentNullException(nameof(compilerFor));
        _egress = egress ?? throw new ArgumentNullException(nameof(egress));
    }

    /// <summary>Runs a script call.</summary>
    /// <param name="arguments">Arguments given by the AI.</param>
    /// <param name="callId">Correlation id.</param>
    /// <param name="clientName">Raw MCP client name, shown on the approval card.</param>
    /// <param name="runInRevit">Sends the arguments built for the add-in.</param>
    /// <param name="requestApproval">Shows the approval card and waits; null refuses every script that needs approval.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The result for the AI.</returns>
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
        Validate(request, timeout);

        // Off is the first answer: nothing is compiled, nothing is shown to the user, nothing reaches Revit.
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
        ScriptCompilation compiled = compiler.Compile(request.Code, policy);
        if (compiled.Errors.Count > 0)
        {
            throw CompileError(compiled.Errors);
        }

        if (compiled.Violations.Count > 0)
        {
            throw Refusal(compiled.Violations, settings);
        }

        if (request.DryRun)
        {
            return DryRunResult(request.Mode, compiled.Notes);
        }

        byte[] assembly = compiled.Assembly!;
        string seal = ScriptSeal.Compute(session.Token, request.Code, assembly, request.Mode, policy.AllowFilesAndNetwork, policy.AllowPrograms);
        var forRevit = new ExecuteCsharpCompiledRequest
        {
            Code = request.Code,
            Purpose = request.Purpose.Trim(),
            Mode = request.Mode,
            TimeoutSeconds = timeout,
            Assembly = Convert.ToBase64String(assembly),
            AllowFilesAndNetwork = policy.AllowFilesAndNetwork,
            AllowPrograms = policy.AllowPrograms,
            Notes = compiled.Notes,
            AliasTokens = ScriptLiteralAliases.FindTokens(request.Code),
            Seal = seal,
            DocumentId = request.DocumentId,
            IdempotencyKey = request.IdempotencyKey,
            ModelVersion = request.ModelVersion,
            Confirm = false,
            DryRun = false,
        };
        JsonElement payload = JsonSerializer.SerializeToElement(forRevit, ContractsJsonContext.Default.ExecuteCsharpCompiledRequest);
        ToolCallResult result = await runInRevit(payload, cancellationToken).ConfigureAwait(false);
        if (!ConfirmationFlow.TryExtractConfirmationDetails(result, out ConfirmationPromptInfo? prompt)
            || !string.Equals(prompt!.ApprovalTarget, ApprovalProtocol.RevitApprovalTarget, StringComparison.Ordinal))
        {
            return result;
        }

        // "Ask each time": the card of the BIMproxy window shows the purpose and, on demand, the code. Revit stays free while the user reads
        // (the call is not running in Revit meanwhile). Only the user's click issues the grant the add-in checks when the call is replayed.
        DateTimeOffset now = DateTimeOffset.UtcNow;
        var card = new ApprovalRequestMessage(
            ApprovalId: Guid.NewGuid().ToString("N"),
            CallId: callId,
            Tool: ExecuteCsharpTool.Name,
            Summary: request.Purpose.Trim(),
            CreateCount: 0,
            ModifyCount: 0,
            DeleteCount: 0,
            Reversible: false,
            EffectiveRisk: "script",
            Reason: string.Join(",", compiled.Notes),
            RequestedAtUtc: now,
            ExpiresAtUtc: now,
            ClientName: clientName,
            Code: request.Code,
            CodeHash: ScriptSeal.CodeHash(request.Code),
            Purpose: request.Purpose.Trim());
        ApprovalWaitOutcome outcome = requestApproval is null
            ? ApprovalWaitOutcome.Unavailable
            : await requestApproval(card, cancellationToken).ConfigureAwait(false);
        if (outcome != ApprovalWaitOutcome.Approved)
        {
            throw new BimproxyException(
                ErrorCodes.UserRefused,
                outcome == ApprovalWaitOutcome.Refused
                    ? "The user refused to run the script. Nothing was changed."
                    : "The user did not approve the script (no answer in time, or the approval card could not be shown). Nothing was run.",
                "Do not retry the same script. Ask the user what they want instead, or use another BIMproxy tool.");
        }

        ToolCallResult replayed = await runInRevit(payload, cancellationToken).ConfigureAwait(false);
        return ConfirmationFlow.TryExtractConfirmationDetails(replayed, out _)
            ? _egress.Failure(new BimproxyException(ErrorCodes.UserRefused, "The approval was not accepted by Revit. Nothing was run.", "Ask the user to try again."), callId)
            : replayed;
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
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Arguments do not match the tool input schema (unknown property, wrong type or missing value).",
                "Pass 'code', 'purpose' and 'mode' ('read' or 'write'); get the schema with describe_tool.",
                ErrorDetails.Technical(("path", ex.Path ?? "$")));
        }
    }

    // Invisible and direction-changing characters let the code shown to the user differ from the code that runs. The text is read one Unicode scalar at a
    // time (a tag character is a surrogate pair in UTF-16): Cf and Cc except tab, CR and LF (zero-width, bidi controls, tag characters U+E0000-E007F), the
    // blank fillers (Hangul fillers U+115F, U+1160, U+3164, U+FFA0, Braille blank U+2800, Khmer inherent vowels U+17B4-17B5, combining grapheme joiner
    // U+034F), the variation selectors (U+FE00-FE0F, U+E0100-E01EF, Mongolian U+180B-180F), and a lone surrogate (read as U+FFFD).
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

    private static void Validate(ExecuteCsharpRequest request, int timeout)
    {
        if (HasInvisibleCharacters(request.Code ?? string.Empty) || HasInvisibleCharacters(request.Purpose ?? string.Empty))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "The code or the purpose contains an invisible or direction-changing character.",
                "Remove control, zero-width and bidirectional characters (only tab, CR and LF are accepted): what the user reads must be what runs.");
        }

        if (string.IsNullOrWhiteSpace(request.Code) || request.Code.Length > ExecuteCsharpTool.MaxCodeLength)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "The code is empty or too long.",
                "Send between 1 and " + ExecuteCsharpTool.MaxCodeLength.ToString(CultureInfo.InvariantCulture) + " characters of C#.");
        }

        if (string.IsNullOrWhiteSpace(request.Purpose) || request.Purpose.Length > ExecuteCsharpTool.MaxPurposeLength)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "The purpose is empty or too long.",
                "Say in one sentence (at most " + ExecuteCsharpTool.MaxPurposeLength.ToString(CultureInfo.InvariantCulture) + " characters) what the script does: the user reads it before approving.");
        }

        if (request.Mode is not ("read" or "write"))
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "The mode must be 'read' or 'write'.", "Use 'read' when the script must not change the model, otherwise 'write'.");
        }

        if (timeout < 1 || timeout > ExecuteCsharpTool.MaxTimeoutSeconds)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "The time limit is out of range.",
                "Use 'timeoutSeconds' between 1 and " + ExecuteCsharpTool.MaxTimeoutSeconds.ToString(CultureInfo.InvariantCulture) + ".");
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
