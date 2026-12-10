// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Documents;
using BIMproxy.Contracts.Tools.Expert;
using BIMproxy.Contracts.Tools.Meta;
using BIMproxy.Core;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Execution;
using BIMproxy.Core.Idempotency;
using BIMproxy.Core.Privacy;
using BIMproxy.Core.Writes;
using BIMproxy.Server.Expert;
using BIMproxy.Server.Revit;
using ModelContextProtocol.Protocol;

namespace BIMproxy.Server.Tools;

/// <summary>
/// Translates MCP <c>tools/call</c> requests into server-side executions or IPC calls and maps results back to MCP.
/// The content produced by the add-in is passed through as it is, with one exception: the <c>active_document_changed</c>
/// warning of <see cref="ActiveDocumentWatch"/> is added to the envelope of the response that reveals a change of active document.
/// </summary>
internal sealed class ToolCallBridge
{
    private readonly McpToolCatalog _catalog;
    private readonly RevitGateway _gateway;
    private readonly ServerToolExecutor _serverTools;
    private readonly BimproxyLimits _limits;
    private readonly EgressFilter _egress;
    private readonly ConfirmationFlow _confirmation;
    private readonly IdempotencyCoordinator _idempotency;
    private readonly CircuitBreaker _circuitBreaker;
    private readonly ServerApprovalWaiter _approvalWaiter;
    private readonly CursorBinder _cursors;
    private readonly ExpertScriptService? _expert;
    private readonly ReadChainRunner _chains;
    private readonly BatchReadPrefix _batchReads;

    // A call without idempotencyKey is remembered for its timeout plus this margin: a retry after a timeout replays.
    private static readonly TimeSpan AutoKeyMargin = TimeSpan.FromMinutes(1);

    // A read over the page budget is asked again with a smaller page at most this many times.
    private const int MaxPageShrinkAttempts = 2;

    public ToolCallBridge(
        McpToolCatalog catalog,
        RevitGateway gateway,
        ServerToolExecutor serverTools,
        BimproxyLimits limits,
        EgressFilter egress,
        ConfirmationFlow? confirmation = null,
        IdempotencyCoordinator? idempotency = null,
        CircuitBreaker? circuitBreaker = null,
        ServerApprovalWaiter? approvalWaiter = null,
        CursorBinder? cursors = null,
        ExpertScriptService? expert = null)
    {
        _catalog = catalog;
        _gateway = gateway;
        _serverTools = serverTools;
        _limits = limits;
        _egress = egress;
        _confirmation = confirmation ?? new ConfirmationFlow(egress);
        _idempotency = idempotency ?? new IdempotencyCoordinator(new InMemoryIdempotencyStore(), egress);
        _circuitBreaker = circuitBreaker ?? new CircuitBreaker();
        _approvalWaiter = approvalWaiter ?? new ServerApprovalWaiter();
        _cursors = cursors ?? new CursorBinder();
        _expert = expert;
        _chains = new ReadChainRunner(catalog, egress, limits);
        _batchReads = new BatchReadPrefix(catalog, _chains, limits);
    }

    public async Task<CallToolResult> CallAsync(
        string name,
        IDictionary<string, JsonElement>? arguments,
        ToolsetSessionState session,
        string? clientName,
        CancellationToken cancellationToken,
        Func<ElicitRequestParams, CancellationToken, ValueTask<ElicitResult>>? elicitAsync = null,
        Func<int, int, CancellationToken, ValueTask>? reportProgressAsync = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        string callId = Guid.NewGuid().ToString("N");
        bool viaGateway = false;
        if (name is GatewayTools.RunToolName or GatewayTools.RunWriteToolName)
        {
            ToolError? gatewayError = OptionalToolGateway.TryUnwrap(_catalog, name, arguments, callId, out string innerName, out IDictionary<string, JsonElement>? innerArguments);
            if (gatewayError is not null)
            {
                await RecordOutcomeAndNotifyAsync(name, isError: true, cancellationToken).ConfigureAwait(false);
                return ToMcp(_egress.Error(gatewayError));
            }

            name = innerName;
            arguments = innerArguments;
            viaGateway = true;
        }

        JsonElement jsonArgs = ToJsonObject(arguments);
        (ToolDescriptor? descriptor, ToolCallResult? refusal, string argumentsHash) = await CheckCallAllowedAsync(name, jsonArgs, viaGateway, callId, cancellationToken).ConfigureAwait(false);
        if (refusal is not null)
        {
            return ToMcp(refusal);
        }

        if (string.Equals(descriptor!.Name, ReadChainTool.Name, StringComparison.Ordinal))
        {
            // ADR 0030: every inner call goes through the same checks and path as a gateway call (CallChainStepAsync).
            ToolCallResult chain = await _chains.RunAsync(
                jsonArgs,
                callId,
                (inner, ct) => CallChainStepAsync(inner, session, clientName, ct),
                reportProgressAsync,
                cancellationToken).ConfigureAwait(false);
            chain = ApplyResponseCap(name, chain, callId, isWrite: false, ChainTooLargeHint);
            await RecordOutcomeAndNotifyAsync(name, chain.IsError, cancellationToken).ConfigureAwait(false);
            return ToMcp(chain);
        }

        if (descriptor.ExecutesInServer)
        {
            ServerToolExecutionResult execution = await _serverTools.ExecuteAsync(descriptor, jsonArgs, callId, cancellationToken).ConfigureAwait(false);
            await RecordOutcomeAndNotifyAsync(name, execution.Result.IsError, cancellationToken).ConfigureAwait(false);
            return ToMcp(execution.Result);
        }

        if (string.Equals(descriptor.Name, ExecuteBatchTool.Name, StringComparison.Ordinal))
        {
            if (BatchReadPrefix.HasRead(jsonArgs))
            {
                return await CallBatchWithReadAsync(descriptor, jsonArgs, argumentsHash, callId, session, clientName, elicitAsync, reportProgressAsync, cancellationToken).ConfigureAwait(false);
            }

            try
            {
                BatchReadPrefix.CheckWithoutRead(jsonArgs);
            }
            catch (BimproxyException ex)
            {
                await RecordOutcomeAndNotifyAsync(name, isError: true, cancellationToken).ConfigureAwait(false);
                return ToMcp(_egress.Failure(ex, callId));
            }
        }

        return await CallRevitToolAsync(descriptor, jsonArgs, argumentsHash, callId, session, clientName, elicitAsync, reportProgressAsync, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// <c>execute_batch</c> with a read prefix (ADR 0030 phase 2): the path of any write, with the read and the expansion run
    /// inside the idempotency coordinator, so the key derives from the arguments as the AI sent them and a retry replays the
    /// stored result without reading again. The inner reads take the path of <c>read_chain</c> (refused while the circuit is
    /// open, never counted): the batch counts once. Revit receives an ordinary batch; a confirmation the server replays
    /// itself replays that batch without reading again. Progress continues through the read, then the write.
    /// </summary>
    private async Task<CallToolResult> CallBatchWithReadAsync(
        ToolDescriptor descriptor,
        JsonElement jsonArgs,
        string argumentsHash,
        string callId,
        ToolsetSessionState session,
        string? clientName,
        Func<ElicitRequestParams, CancellationToken, ValueTask<ElicitResult>>? elicitAsync,
        Func<int, int, CancellationToken, ValueTask>? reportProgressAsync,
        CancellationToken cancellationToken)
    {
        int readCalls = 0;
        Func<int, int, CancellationToken, ValueTask>? writeProgress = reportProgressAsync is null
            ? null
            : (done, total, ct) => reportProgressAsync(readCalls + done, readCalls + total, ct);

        async Task<(PreparedBatch? Batch, ToolCallResult? Error)> PrepareAsync(JsonElement arguments, CancellationToken ct)
        {
            (PreparedBatch? batch, ToolCallResult? error) = await _batchReads.PrepareAsync(
                arguments,
                callId,
                (inner, innerToken) => CallChainStepAsync(inner, session, clientName, innerToken),
                reportProgressAsync,
                ex => _egress.Failure(ex, callId),
                ct).ConfigureAwait(false);
            readCalls = batch?.Summary.InnerCalls ?? 0;
            return (batch, error);
        }

        return await CallRevitToolAsync(descriptor, jsonArgs, argumentsHash, callId, session, clientName, elicitAsync, writeProgress, cancellationToken, prepare: PrepareAsync).ConfigureAwait(false);
    }

    private const string ChainTooLargeHint =
        "Return less: add 'limit', 'select' fewer fields, or group and count instead of listing rows.";

    /// <summary>
    /// One inner call of <c>read_chain</c>: the path of a gateway call (depth, bound cursors, page budget, the add-in's egress
    /// filter, journal and history under the inner tool name), with the chain id and step sent to the add-in for the journal.
    /// The circuit breaker refuses it while open but does not count it: the <c>read_chain</c> call counts once, and the chain
    /// keeps its own caps (ADR 0030). The client's progress is reported by the runner.
    /// </summary>
    private async Task<ToolCallResult> CallChainStepAsync(ChainInnerCall inner, ToolsetSessionState session, string? clientName, CancellationToken cancellationToken)
    {
        string callId = Guid.NewGuid().ToString("N");
        string name = inner.Descriptor.Name;
        (ToolDescriptor? descriptor, ToolCallResult? refusal, string argumentsHash) =
            await CheckCallAllowedAsync(name, inner.Arguments, viaGateway: true, callId, cancellationToken, chainStep: true).ConfigureAwait(false);
        if (refusal is not null)
        {
            return refusal;
        }

        CallToolResult result = await CallRevitToolAsync(
            descriptor!,
            inner.Arguments,
            argumentsHash,
            callId,
            session,
            clientName,
            elicitAsync: null,
            reportProgressAsync: null,
            cancellationToken,
            new ChainCallInfo(inner.ChainId, inner.Step, inner.ChainDefinition)).ConfigureAwait(false);
        return FromMcp(result);
    }

    /// <summary>The text of an MCP result as the IPC result the runner reads (inner chain calls return text only).</summary>
    private static ToolCallResult FromMcp(CallToolResult result)
    {
        var blocks = new List<Contracts.Ipc.ContentBlock>();
        foreach (ModelContextProtocol.Protocol.ContentBlock block in result.Content)
        {
            if (block is TextContentBlock { Text: { } text })
            {
                blocks.Add(Contracts.Ipc.ContentBlock.FromText(text));
            }
        }

        return new ToolCallResult(blocks, result.IsError == true);
    }

    /// <summary>
    /// The checks every call passes before anything runs: depth of the arguments, circuit breaker, known tool, toolset listed.
    /// Returns the refusal to send to the AI, or the descriptor of the tool to run. An inner call of <c>read_chain</c>
    /// (<paramref name="chainStep"/>) is refused while the circuit is open but never counted in it.
    /// </summary>
    private async Task<(ToolDescriptor? Descriptor, ToolCallResult? Refusal, string ArgumentsHash)> CheckCallAllowedAsync(
        string name,
        JsonElement jsonArgs,
        bool viaGateway,
        string callId,
        CancellationToken cancellationToken,
        bool chainStep = false)
    {
        if (JsonDepth.Of(jsonArgs) > _limits.MaxArgumentDepth)
        {
            await RecordOutcomeAndNotifyAsync(name, isError: true, cancellationToken, counted: !chainStep).ConfigureAwait(false);
            return (null, _egress.Error(new ToolError(
                ErrorCodes.InvalidArguments,
                "The arguments are nested too deeply.",
                $"Flatten the arguments: at most {_limits.MaxArgumentDepth} levels of objects and arrays are accepted.",
                ErrorDetails.Technical(("tool", name), ("maxDepth", _limits.MaxArgumentDepth.ToString(CultureInfo.InvariantCulture))),
                callId)), string.Empty);
        }

        string argumentsHash = CircuitBreaker.ComputeArgumentsHash(jsonArgs);

        CircuitBreakerDecision breakerDecision = chainStep
            ? _circuitBreaker.CheckOpen()
            : _circuitBreaker.EvaluateBeforeCall(name, argumentsHash);
        if (!breakerDecision.IsAllowed)
        {
            if (breakerDecision.JustTripped && breakerDecision.Trip is { } tripped)
            {
                await _gateway.NotifyCircuitStateAsync(tripped.ToOpenNotification(), cancellationToken).ConfigureAwait(false);
            }

            return (null, _egress.Error(CircuitBreaker.CreateOpenError(breakerDecision, callId)), argumentsHash);
        }

        if (!_catalog.TryGet(name, out ToolDescriptor descriptor))
        {
            await RecordOutcomeAndNotifyAsync(name, isError: true, cancellationToken, counted: !chainStep).ConfigureAwait(false);
            return (null, _egress.Error(new ToolError(
                ErrorCodes.ToolNotFound,
                "Unknown tool.",
                "Call tools/list to see the available tools.",
                null,
                callId)), argumentsHash);
        }

        if (!viaGateway && !ToolsetSessionState.IsEnabled(descriptor.Toolset))
        {
            await RecordOutcomeAndNotifyAsync(name, isError: true, cancellationToken, counted: !chainStep).ConfigureAwait(false);
            return (null, _egress.Error(new ToolError(
                ErrorCodes.ToolNotFound,
                "This tool is not listed directly: it belongs to an optional toolset.",
                OptionalToolGateway.CallHint(descriptor),
                ErrorDetails.Technical(("tool", descriptor.Name), ("toolset", descriptor.Toolset)),
                callId)), argumentsHash);
        }

        return (descriptor, null, argumentsHash);
    }

    /// <summary>Runs a tool of the add-in: cursor check, confirmation, idempotency for writes, response size, progress, outcome.</summary>
    private async Task<CallToolResult> CallRevitToolAsync(
        ToolDescriptor descriptor,
        JsonElement jsonArgs,
        string argumentsHash,
        string callId,
        ToolsetSessionState session,
        string? clientName,
        Func<ElicitRequestParams, CancellationToken, ValueTask<ElicitResult>>? elicitAsync,
        Func<int, int, CancellationToken, ValueTask>? reportProgressAsync,
        CancellationToken cancellationToken,
        ChainCallInfo? chain = null,
        Func<JsonElement, CancellationToken, Task<(PreparedBatch? Batch, ToolCallResult? Error)>>? prepare = null)
    {
        string name = descriptor.Name;

        // The cursor is checked and the AI-supplied confirm removed before anything reaches Revit.
        JsonElement aiArguments = jsonArgs;
        if (_cursors.TryUnbind(name, jsonArgs, session.ActiveDocument.LastActiveDocumentId, callId, out jsonArgs) is { } cursorError)
        {
            await RecordOutcomeAndNotifyAsync(name, isError: true, cancellationToken, counted: chain is null).ConfigureAwait(false);
            return ToMcp(_egress.Error(cursorError));
        }

        if (elicitAsync is not null && DeclaresConfirm(name))
        {
            jsonArgs = ConfirmationFlow.StripAiConfirm(name, jsonArgs);
        }

        bool isWrite = descriptor.Risk is RiskLevel.Write or RiskLevel.Destructive or RiskLevel.Script;
        bool isScript = string.Equals(name, ExecuteCsharpTool.Name, StringComparison.Ordinal);
        var call = new RemoteCall(
            descriptor,
            callId,
            clientName,
            elicitAsync,
            descriptor.LongRunning ? _limits.LongCallTimeout : _limits.CallTimeout,
            isWrite,
            isScript,
            CheckActiveDocument: isWrite && (descriptor.Risk != RiskLevel.Script || isScript) && IsLiveWrite(jsonArgs),
            session)
        {
            Chain = chain,
        };

        Channel<(int Done, int Total)>? progressChannel = null;
        Task? progressPump = null;
        if (reportProgressAsync is not null)
        {
            progressChannel = Channel.CreateUnbounded<(int Done, int Total)>(new UnboundedChannelOptions { SingleReader = true });
            progressPump = PumpProgressAsync(progressChannel.Reader, reportProgressAsync, cancellationToken);
            Channel<(int Done, int Total)> channel = progressChannel;
            call = call with { OnProgress = (done, total) => _ = channel.Writer.TryWrite((done, total)) };
        }

        try
        {
            ToolCallResult result = isWrite
                ? ApplyResponseCap(name, await _idempotency.ExecuteAsync(
                    name,
                    jsonArgs,
                    callId,
                    ct => prepare is null ? RunRemoteOnceAsync(call, jsonArgs, ct) : RunPreparedAsync(call, jsonArgs, prepare, ct),
                    cancellationToken,
                    call.Timeout + AutoKeyMargin,
                    ReadDocumentScope(jsonArgs) ?? session.ActiveDocument.LastActiveDocumentId).ConfigureAwait(false), callId, isWrite: true)
                : await ReadWithinBudgetAsync(call, jsonArgs, cancellationToken).ConfigureAwait(false);

            if (progressChannel is not null && progressPump is not null)
            {
                _ = progressChannel.Writer.TryComplete();
                await progressPump.ConfigureAwait(false);
            }

            CallToolResult mcpResult = ToMcp(result);
            if (!result.IsError)
            {
                AnnotateActiveDocumentChange(mcpResult, session);
                AnnotateAutoSelectedInstance(mcpResult);
                BindCursors(mcpResult, name, aiArguments, session);
                if (isWrite)
                {
                    _circuitBreaker.NotifyModelChanged(name, argumentsHash);
                }

                if (string.Equals(name, UndoActionTool.Name, StringComparison.Ordinal))
                {
                    // A change repeated after an undo is a new change, not a replay of the one that was undone.
                    _idempotency.InvalidateAutoKeys();
                }
            }

            await RecordOutcomeAndNotifyAsync(name, result.IsError, cancellationToken, counted: chain is null).ConfigureAwait(false);
            return mcpResult;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            await RecordOutcomeAndNotifyAsync(name, isError: true, cancellationToken, counted: chain is null).ConfigureAwait(false);
            return ToMcp(_egress.Error(new ToolError(
                ErrorCodes.Timeout,
                "The tool did not complete in time.",
                isWrite
                    ? "The change may have been applied: read the model to check, then retry with the same idempotencyKey (the retry never applies it twice). Revit may be busy: ask the user whether it shows a dialog."
                    : "Revit may be busy. Ask the user whether Revit shows a dialog, then retry with a smaller request.",
                null,
                callId)));
        }
        finally
        {
            progressChannel?.Writer.TryComplete();
        }
    }

    /// <summary>One execution of a call in Revit: the active document check, then the script path or the confirmation flow.</summary>
    private async Task<ToolCallResult> RunRemoteOnceAsync(RemoteCall call, JsonElement jsonArgs, CancellationToken ct)
    {
        string name = call.Descriptor.Name;

        // Inside the idempotency coordinator: a replay of an already applied write does not need the check.
        if (call.CheckActiveDocument
            && await CheckActiveDocumentUnchangedAsync(name, call.Session, call.ClientName, call.Timeout, call.CallId, ct).ConfigureAwait(false) is { } changed)
        {
            return changed;
        }

        if (call.IsScript && _expert is not null)
        {
            // The code is compiled and checked here; only what passes is sent to Revit (ADR 0027).
            return await _expert.ExecuteAsync(
                jsonArgs,
                call.CallId,
                call.ClientName,
                (payload, token) => CallGatewayWithTimeoutAsync(name, payload, call.CallId, call.ClientName, call.OnProgress, call.Timeout, token),
                (card, token) => _approvalWaiter.WaitForApprovalAsync(
                    card with { RequestedAtUtc = DateTimeOffset.UtcNow, ExpiresAtUtc = DateTimeOffset.UtcNow + _approvalWaiter.Timeout },
                    _gateway.RequestApprovalAsync,
                    _gateway.CancelApprovalAsync,
                    token),
                ct).ConfigureAwait(false);
        }

        return await RunWithConfirmationAsync(name, jsonArgs, call.CallId, call.ClientName, call.ElicitAsync, call.OnProgress, call.Timeout, ct, call.Chain).ConfigureAwait(false);
    }

    /// <summary>
    /// Builds the call to send (the expanded batch of a read prefix), runs it, and adds what the read did to a successful
    /// response. An error of the read or of the expansion is returned before anything reaches Revit.
    /// </summary>
    private async Task<ToolCallResult> RunPreparedAsync(
        RemoteCall call,
        JsonElement jsonArgs,
        Func<JsonElement, CancellationToken, Task<(PreparedBatch? Batch, ToolCallResult? Error)>> prepare,
        CancellationToken ct)
    {
        (PreparedBatch? batch, ToolCallResult? error) = await prepare(jsonArgs, ct).ConfigureAwait(false);
        if (batch is null)
        {
            return error!;
        }

        ToolCallResult result = await RunRemoteOnceAsync(call, batch.Arguments, ct).ConfigureAwait(false);
        if (result.IsError || result.Content.Count == 0 || result.Content[0].Text is not { Length: > 0 } text
            || BatchReadPrefix.AddSummary(text, batch.Summary) is not { } annotated)
        {
            return result;
        }

        // The envelope built by the add-in's egress filter, with two technical numbers added (like the active document warning).
        var content = new List<Contracts.Ipc.ContentBlock>(result.Content) { [0] = Contracts.Ipc.ContentBlock.FromText(annotated) };
        return result with { Content = content };
    }

    /// <summary>
    /// Runs a read. A paged read whose response is over the budget is asked again with a smaller <c>limit</c> (the page then
    /// carries <c>nextCursor</c>) instead of failing; any other oversized response is refused by the hard cap.
    /// </summary>
    private async Task<ToolCallResult> ReadWithinBudgetAsync(RemoteCall call, JsonElement jsonArgs, CancellationToken cancellationToken)
    {
        string name = call.Descriptor.Name;
        ToolCallResult result = await RunRemoteOnceAsync(call, jsonArgs, cancellationToken).ConfigureAwait(false);
        for (int attempt = 0; attempt < MaxPageShrinkAttempts && !result.IsError; attempt++)
        {
            long chars = CountChars(result);
            if (chars <= _limits.ResponseBudgetChars
                || !AcceptsLimit(name)
                || ShrunkLimit(result, chars, _limits.ResponseBudgetChars) is not { } smaller)
            {
                break;
            }

            result = await RunRemoteOnceAsync(call, JsonObjects.WithInt(jsonArgs, "limit", smaller), cancellationToken).ConfigureAwait(false);
        }

        return ApplyResponseCap(name, result, call.CallId, isWrite: false);
    }

    private bool AcceptsLimit(string toolName) =>
        _catalog.TryGetProtocolTool(toolName, out ModelContextProtocol.Protocol.Tool tool)
        && tool.InputSchema.ValueKind == JsonValueKind.Object
        && tool.InputSchema.TryGetProperty("properties", out JsonElement properties)
        && properties.ValueKind == JsonValueKind.Object
        && properties.TryGetProperty("limit", out _);

    /// <summary>
    /// The page size that brings a paged response under the budget (a little less than proportional), or null when the response is
    /// not a page of at least two items.
    /// </summary>
    internal static int? ShrunkLimit(ToolCallResult result, long chars, int budgetChars)
    {
        if (result.Content.Count == 0 || string.IsNullOrEmpty(result.Content[0].Text))
        {
            return null;
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(result.Content[0].Text!);
            if (document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("data", out JsonElement data)
                && data.ValueKind == JsonValueKind.Object
                && data.TryGetProperty("items", out JsonElement items)
                && items.ValueKind == JsonValueKind.Array)
            {
                int count = items.GetArrayLength();
                if (count >= 2)
                {
                    int target = (int)(count * (budgetChars * 0.8) / chars);
                    return Math.Clamp(target, 1, count - 1);
                }
            }
        }
        catch (JsonException)
        {
            // Not a JSON envelope: the response cannot be paged down, the hard cap decides.
        }

        return null;
    }

    private static string? ReadDocumentScope(JsonElement arguments) =>
        arguments.ValueKind == JsonValueKind.Object
        && arguments.TryGetProperty("documentId", out JsonElement id)
        && id.ValueKind == JsonValueKind.String
        && !string.IsNullOrEmpty(id.GetString())
            ? id.GetString()
            : null;

    private static long CountChars(ToolCallResult result)
    {
        long chars = 0;
        foreach (Contracts.Ipc.ContentBlock block in result.Content)
        {
            chars += block.Text?.Length ?? 0;
        }

        return chars;
    }

    /// <summary>The settings of one call to a tool of the add-in, shared by the steps of <see cref="CallRevitToolAsync"/>.</summary>
    private sealed record RemoteCall(
        ToolDescriptor Descriptor,
        string CallId,
        string? ClientName,
        Func<ElicitRequestParams, CancellationToken, ValueTask<ElicitResult>>? ElicitAsync,
        TimeSpan Timeout,
        bool IsWrite,
        bool IsScript,
        bool CheckActiveDocument,
        ToolsetSessionState Session)
    {
        public Action<int, int>? OnProgress { get; init; }

        /// <summary>Gets the chain this call is an inner call of (journal only), or null.</summary>
        public ChainCallInfo? Chain { get; init; }
    }

    /// <summary>
    /// Reads a resource: calls its read tool with fixed arguments through the normal IPC path (same queue, egress filter and
    /// journal), without the toolset check (a resource is not a tool call of the AI) and without the circuit breaker.
    /// </summary>
    public async Task<CallToolResult> ReadResourceAsync(string toolName, JsonElement arguments, string? clientName, CancellationToken cancellationToken)
    {
        if (!_catalog.TryGet(toolName, out ToolDescriptor descriptor) || descriptor.Risk != RiskLevel.Read || descriptor.ExecutesInServer)
        {
            throw new InvalidOperationException("A resource must be served by a read tool of the add-in.");
        }

        string callId = Guid.NewGuid().ToString("N");
        try
        {
            ToolCallResult result = await CallGatewayWithTimeoutAsync(toolName, arguments, callId, clientName, null, _limits.CallTimeout, cancellationToken).ConfigureAwait(false);
            return ToMcp(ApplyResponseCap(toolName, result, callId, isWrite: false));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return ToMcp(_egress.Error(new ToolError(
                ErrorCodes.Timeout,
                "The resource could not be read in time.",
                "Revit may be busy. Ask the user whether Revit shows a dialog, then retry.",
                null,
                callId)));
        }
    }

    private async Task RecordOutcomeAndNotifyAsync(string tool, bool isError, CancellationToken cancellationToken, bool counted = true)
    {
        if (counted && _circuitBreaker.RecordOutcome(tool, isError) is { } tripped)
        {
            await _gateway.NotifyCircuitStateAsync(tripped.ToOpenNotification(), cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Calls the add-in with a deadline. Every progress notification of the call restarts the deadline, so a long export
    /// that keeps reporting progress is not cut while a call that goes silent is.
    /// </summary>
    private async Task<ToolCallResult> CallGatewayWithTimeoutAsync(
        string name,
        JsonElement jsonArgs,
        string callId,
        string? clientName,
        Action<int, int>? onProgress,
        TimeSpan timeout,
        CancellationToken cancellationToken,
        bool isInternal = false,
        ChainCallInfo? chain = null)
    {
        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);

        void Extend(int done, int total)
        {
            try
            {
                deadline.CancelAfter(timeout);
            }
            catch (ObjectDisposedException)
            {
                // The call already finished: a late progress notification has nothing to extend.
            }

            onProgress?.Invoke(done, total);
        }

        return await _gateway.CallToolAsync(name, jsonArgs, callId, clientName, deadline.Token, Extend, isInternal, chain).ConfigureAwait(false);
    }

    private async Task<ToolCallResult> RunWithConfirmationAsync(
        string name,
        JsonElement jsonArgs,
        string callId,
        string? clientName,
        Func<ElicitRequestParams, CancellationToken, ValueTask<ElicitResult>>? elicitAsync,
        Action<int, int>? onProgress,
        TimeSpan timeout,
        CancellationToken cancellationToken,
        ChainCallInfo? chain = null)
    {
        ToolCallResult result = await CallGatewayWithTimeoutAsync(name, jsonArgs, callId, clientName, onProgress, timeout, cancellationToken, chain: chain).ConfigureAwait(false);
        return await _confirmation.HandleIfRequiredAsync(
            result,
            jsonArgs,
            callId,
            elicitAsync,
            (confirmedArgs, ct) => CallGatewayWithTimeoutAsync(name, confirmedArgs, callId, clientName, onProgress, timeout, ct),
            cancellationToken,
            (prompt, cid, ct) => RequestRevitApprovalAsync(name, prompt, cid, clientName, ct)).ConfigureAwait(false);
    }

    private bool DeclaresConfirm(string toolName) =>
        _catalog.TryGetProtocolTool(toolName, out ModelContextProtocol.Protocol.Tool tool)
        && tool.InputSchema.ValueKind == JsonValueKind.Object
        && tool.InputSchema.TryGetProperty("properties", out JsonElement properties)
        && properties.ValueKind == JsonValueKind.Object
        && properties.TryGetProperty("confirm", out _);

    private static bool IsLiveWrite(JsonElement arguments)
    {
        if (arguments.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        bool hasDocument = arguments.TryGetProperty("documentId", out JsonElement document)
            && document.ValueKind == JsonValueKind.String
            && !string.IsNullOrEmpty(document.GetString());
        bool dryRun = arguments.TryGetProperty("dryRun", out JsonElement dry) && dry.ValueKind == JsonValueKind.True;
        return !hasDocument && !dryRun;
    }

    /// <summary>
    /// Before a write that does not name its document, checks that the active document is still the one this session last saw:
    /// the user may have switched documents since the AI read the model. Returns the refusal, or null to go on (also when
    /// the check itself cannot tell).
    /// </summary>
    private async Task<ToolCallResult?> CheckActiveDocumentUnchangedAsync(
        string tool,
        ToolsetSessionState session,
        string? clientName,
        TimeSpan timeout,
        string callId,
        CancellationToken cancellationToken)
    {
        string? last = session.ActiveDocument.LastActiveDocumentId;
        if (last is null)
        {
            return null;
        }

        using JsonDocument empty = JsonDocument.Parse("{}");
        ToolCallResult probe = await CallGatewayWithTimeoutAsync(
            ListDocumentsTool.Name,
            empty.RootElement.Clone(),
            Guid.NewGuid().ToString("N"),
            clientName,
            null,
            timeout,
            cancellationToken,
            isInternal: true).ConfigureAwait(false);
        string? active = ActiveDocumentWatch.TryReadActiveDocumentFromList(probe);
        if (active is null || string.Equals(active, last, StringComparison.Ordinal))
        {
            return null;
        }

        session.ActiveDocument.Observe(active);
        return _egress.Error(new ToolError(
            ErrorCodes.InvalidArguments,
            "The active Revit document changed since your last call; nothing was changed.",
            "Pass 'documentId' to target the intended document (see list_documents; the active one is now '" + active + "'), or ask the user which document to modify, then retry.",
            ErrorDetails.Technical(("tool", tool), ("activeDocumentId", active), ("previousDocumentId", last)),
            callId));
    }

    private ToolCallResult ApplyResponseCap(string tool, ToolCallResult result, string callId, bool isWrite, string? readHint = null)
    {
        long chars = CountChars(result);
        if (chars <= _limits.MaxResponseChars)
        {
            return result;
        }

        return _egress.Error(new ToolError(
            ErrorCodes.LimitExceeded,
            isWrite ? "The change was applied, but the response is too large to return." : "The response is too large to return.",
            isWrite
                ? "Do not repeat the call: read the model to check the result (the change can be undone with undo_action). Next time send fewer elements per call."
                : readHint ?? "Use a smaller 'limit', ask for fewer 'fields' or a narrower filter, and follow 'nextCursor' to page through the rest.",
            ErrorDetails.Technical(
                ("tool", tool),
                ("responseChars", chars.ToString(CultureInfo.InvariantCulture)),
                ("maxResponseChars", _limits.MaxResponseChars.ToString(CultureInfo.InvariantCulture))),
            callId));
    }

    private void BindCursors(CallToolResult result, string tool, JsonElement aiArguments, ToolsetSessionState session)
    {
        for (int i = 0; i < result.Content.Count; i++)
        {
            if (result.Content[i] is TextContentBlock { Text: { } text })
            {
                string bound = _cursors.BindResponse(tool, aiArguments, session.ActiveDocument.LastActiveDocumentId, text);
                if (!ReferenceEquals(bound, text))
                {
                    result.Content[i] = new TextContentBlock { Text = bound };
                }

                return;
            }
        }
    }

    private Task<ApprovalWaitOutcome> RequestRevitApprovalAsync(
        string toolName,
        ConfirmationPromptInfo prompt,
        string callId,
        string? clientName,
        CancellationToken cancellationToken)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        var request = new ApprovalRequestMessage(
            ApprovalId: Guid.NewGuid().ToString("N"),
            CallId: callId,
            Tool: string.IsNullOrWhiteSpace(prompt.Tool) ? toolName : prompt.Tool!,
            Summary: _egress.FilterTechnicalText(prompt.Summary),
            CreateCount: ParseCount(prompt.CreateCount),
            ModifyCount: ParseCount(prompt.ModifyCount),
            DeleteCount: ParseCount(prompt.DeleteCount),
            Reversible: prompt.Reversible,
            EffectiveRisk: string.IsNullOrWhiteSpace(prompt.EffectiveRisk) ? "write" : prompt.EffectiveRisk!,
            Reason: string.IsNullOrWhiteSpace(prompt.Reason) ? null : _egress.FilterTechnicalText(prompt.Reason!),
            RequestedAtUtc: now,
            ExpiresAtUtc: now + _approvalWaiter.Timeout,
            ClientName: clientName);
        return _approvalWaiter.WaitForApprovalAsync(
            request,
            _gateway.RequestApprovalAsync,
            _gateway.CancelApprovalAsync,
            cancellationToken);
    }

    private static int ParseCount(string raw) =>
        int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) && parsed >= 0
            ? parsed
            : 0;

    private static async Task PumpProgressAsync(
        ChannelReader<(int Done, int Total)> reader,
        Func<int, int, CancellationToken, ValueTask> reportProgressAsync,
        CancellationToken cancellationToken)
    {
        try
        {
            await foreach ((int done, int total) in reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                await reportProgressAsync(done, total, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Client cancelled the call; stop forwarding queued progress notifications.
        }
    }

    /// <summary>Adds the <c>revit_instance_auto_selected</c> warning to the first response after the gateway chose an instance by its open documents.</summary>
    private void AnnotateAutoSelectedInstance(CallToolResult result)
    {
        int processId = _gateway.TakeAutoSelectedProcessId();
        if (processId == 0)
        {
            return;
        }

        for (int i = 0; i < result.Content.Count; i++)
        {
            if (result.Content[i] is TextContentBlock { Text: { } text })
            {
                string? annotated = RevitGateway.AddAutoSelectionWarning(text, processId);
                if (annotated is not null)
                {
                    result.Content[i] = new TextContentBlock { Text = annotated };
                }

                return;
            }
        }
    }

    private static void AnnotateActiveDocumentChange(CallToolResult result, ToolsetSessionState session)
    {
        for (int i = 0; i < result.Content.Count; i++)
        {
            if (result.Content[i] is TextContentBlock { Text: { } text })
            {
                string? annotated = session.ActiveDocument.Annotate(text);
                if (annotated is not null)
                {
                    result.Content[i] = new TextContentBlock { Text = annotated };
                }

                return;
            }
        }
    }

    internal static JsonElement ToJsonObject(IDictionary<string, JsonElement>? arguments) =>
        JsonObjects.FromDictionary(arguments);

    internal static CallToolResult ToMcp(ToolCallResult result)
    {
        var content = new List<ModelContextProtocol.Protocol.ContentBlock>(result.Content.Count);
        foreach (Contracts.Ipc.ContentBlock block in result.Content)
        {
            if (string.Equals(block.Type, "image", StringComparison.Ordinal) && block.Data is not null && block.MimeType is not null)
            {
                content.Add(ImageContentBlock.FromBytes(Convert.FromBase64String(block.Data), block.MimeType));
            }
            else
            {
                content.Add(new TextContentBlock { Text = block.Text ?? string.Empty });
            }
        }

        return new CallToolResult { Content = content, IsError = result.IsError };
    }
}
