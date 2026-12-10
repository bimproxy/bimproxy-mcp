// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Elements;
using BIMproxy.Contracts.Tools.Meta;
using BIMproxy.Core;
using BIMproxy.Core.Chains;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Privacy;

namespace BIMproxy.Server.Tools;

/// <summary>One inner call of a chain, as the runner asks the bridge to make it.</summary>
/// <param name="Descriptor">Tool of the step.</param>
/// <param name="Arguments">Resolved arguments (with the bound cursor of the next page, when paging).</param>
/// <param name="ChainId">Identifier of the chain (the call id of <c>read_chain</c>).</param>
/// <param name="Step">1-based step.</param>
/// <param name="ChainDefinition">The chain definition, on the first inner call only (journal).</param>
internal sealed record ChainInnerCall(ToolDescriptor Descriptor, JsonElement Arguments, string ChainId, int Step, string? ChainDefinition);

/// <summary>What an inner call of a chain tells the add-in for the audit journal (ADR 0030 §5).</summary>
/// <param name="ChainId">Identifier of the chain.</param>
/// <param name="Step">1-based step.</param>
/// <param name="Definition">The chain definition, on the first inner call only.</param>
internal sealed record ChainCallInfo(string ChainId, int Step, string? Definition);

/// <summary>What the read steps of a chain gave.</summary>
/// <param name="Error">The error of the inner call that failed (annotated with its step), or null.</param>
/// <param name="Envelopes">Merged envelope of each step that ran, in order.</param>
/// <param name="Descriptors">Tool of each step.</param>
/// <param name="State">Model version, privacy level and what the responses share.</param>
/// <param name="InnerCalls">Inner calls made (pages and splits included).</param>
internal sealed record ChainReadOutcome(
    ToolCallResult? Error,
    IReadOnlyList<JsonElement> Envelopes,
    IReadOnlyList<ToolDescriptor> Descriptors,
    ReadChainRunner.ChainState State,
    int InnerCalls)
{
    /// <summary>Gets the privacy level of the responses (strict when none was read).</summary>
    public string Privacy => State.Privacy ?? "strict";
}

/// <summary>
/// Runs <c>read_chain</c> (ADR 0030 phase 1) in the server: validates the steps and the return clause, makes every inner
/// call through the bridge like a gateway call (one by one, refused while the circuit breaker is open but not counted in
/// it, since read_chain counts once; journaled by the add-in under the inner tool name), follows <c>nextCursor</c>, splits <c>ids</c>, merges pages and splits into one
/// envelope per step, checks that every response carries the model version of the first one, evaluates the return
/// clause and hands the result to the derived-result entry of the egress filter.
/// </summary>
internal sealed class ReadChainRunner
{
    private const string CursorArgument = "cursor";

    // Read tools whose 'ids' carry no [ItemCount] bound in their schema but have a documented maximum.
    private static readonly Dictionary<string, int> KnownIdMaximums = new(StringComparer.Ordinal)
    {
        [GetElementTool.Name] = GetElementTool.MaxBatchSize,
    };

    private readonly McpToolCatalog _catalog;
    private readonly EgressFilter _egress;
    private readonly BimproxyLimits _limits;

    public ReadChainRunner(McpToolCatalog catalog, EgressFilter egress, BimproxyLimits limits)
    {
        _catalog = catalog;
        _egress = egress;
        _limits = limits;
    }

    /// <summary>Runs a chain. Errors are returned (never thrown), except the cancellation asked by the client.</summary>
    /// <param name="arguments">Arguments of <c>read_chain</c>.</param>
    /// <param name="chainId">Call id of <c>read_chain</c>, also the chain id of every inner call.</param>
    /// <param name="callInner">Makes one inner call through the bridge.</param>
    /// <param name="reportProgressAsync">Progress callback of the client, or null.</param>
    /// <param name="cancellationToken">Cancelled by the client.</param>
    /// <returns>The result to send, already built by the egress filter.</returns>
    public async Task<ToolCallResult> RunAsync(
        JsonElement arguments,
        string chainId,
        Func<ChainInnerCall, CancellationToken, Task<ToolCallResult>> callInner,
        Func<int, int, CancellationToken, ValueTask>? reportProgressAsync,
        CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(_limits.LongCallTimeout);
        try
        {
            return await RunCoreAsync(arguments, chainId, callInner, reportProgressAsync, deadline.Token).ConfigureAwait(false);
        }
        catch (BimproxyException ex)
        {
            return _egress.Failure(ex, chainId);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return _egress.Error(new ToolError(
                ErrorCodes.Timeout,
                "The chain did not complete in time.",
                "Revit may be busy, or the chain reads too much: ask the user whether Revit shows a dialog, or narrow the steps (filters, category, level), then retry.",
                ErrorDetails.Technical(("timeoutSeconds", ((int)_limits.LongCallTimeout.TotalSeconds).ToString(CultureInfo.InvariantCulture))),
                chainId));
        }
    }

    private async Task<ToolCallResult> RunCoreAsync(
        JsonElement arguments,
        string chainId,
        Func<ChainInnerCall, CancellationToken, Task<ToolCallResult>> callInner,
        Func<int, int, CancellationToken, ValueTask>? reportProgressAsync,
        CancellationToken cancellationToken)
    {
        ReadChainRequest request = Parse(arguments);
        ChainReturnSpec spec = ChainReturnSpec.Parse(request.Return);

        // The definition is the request as the AI sent it: steps and return clause, never results.
        ChainReadOutcome read = await ReadAsync(request.Steps, arguments.GetRawText(), chainId, callInner, reportProgressAsync, validated: null, cancellationToken).ConfigureAwait(false);
        if (read.Error is not null)
        {
            return read.Error;
        }

        ChainReturnResult evaluated = Evaluate(spec, read);
        return _egress.ChainResult(new ChainDerivedResponse(evaluated, read.State.Sources, request.Return, read.Privacy)
        {
            Document = read.State.Document,
            ModelVersion = read.State.ModelVersion,
            Units = read.State.Units,
            Warnings = read.State.Warnings,
        });
    }

    /// <summary>Evaluates a return clause on the steps of a read, at the privacy level of its responses.</summary>
    internal static ChainReturnResult Evaluate(ChainReturnSpec spec, ChainReadOutcome read)
    {
        var stepResults = new List<ChainStepResult>(read.Envelopes.Count);
        for (int i = 0; i < read.Envelopes.Count; i++)
        {
            stepResults.Add(new ChainStepResult(read.Envelopes[i], read.Descriptors[i].ModelFields));
        }

        return ChainReturnEvaluator.Evaluate(spec, stepResults, PrivacyLevelOf(read.Privacy));
    }

    /// <summary>
    /// Validates and runs the read steps of a chain (<c>read_chain</c>, or the read prefix of <c>execute_batch</c>): every inner
    /// call through <paramref name="callInner"/>, pages followed, ids split, pages merged, model version and privacy level
    /// checked. Throws <see cref="BimproxyException"/> for a refused chain; an inner call that fails is returned in
    /// <see cref="ChainReadOutcome.Error"/>. The caller sets the deadline.
    /// </summary>
    /// <param name="requested">The steps as the AI sent them.</param>
    /// <param name="definition">The chain definition journaled with the first inner call.</param>
    /// <param name="chainId">Chain id of every inner call.</param>
    /// <param name="callInner">Makes one inner call through the bridge.</param>
    /// <param name="reportProgressAsync">Progress callback of the client, or null.</param>
    /// <param name="validated">Descriptors of the steps when the caller already validated them, else null.</param>
    /// <param name="cancellationToken">Cancelled by the client or the deadline.</param>
    /// <returns>The merged envelope of each step and what they share, or the error of an inner call.</returns>
    internal async Task<ChainReadOutcome> ReadAsync(
        IReadOnlyList<ReadChainStep?> requested,
        string? definition,
        string chainId,
        Func<ChainInnerCall, CancellationToken, Task<ToolCallResult>> callInner,
        Func<int, int, CancellationToken, ValueTask>? reportProgressAsync,
        IReadOnlyList<ToolDescriptor>? validated,
        CancellationToken cancellationToken)
    {
        var steps = requested.Select(s => s is null ? null : new ChainStep(s.Tool, s.Arguments)).ToList();
        IReadOnlyList<ToolDescriptor> descriptors = validated ?? ValidateSteps(steps);
        var budget = new ChainCallBudget();
        var state = new ChainState();
        var stepEnvelopes = new List<JsonElement>(steps.Count);
        for (int i = 0; i < steps.Count; i++)
        {
            int step = i + 1;
            ToolDescriptor descriptor = descriptors[i];
            JsonElement resolved = ChainReferenceResolver.ResolveArguments(step, descriptor.Name, steps[i]!.Arguments!, stepEnvelopes);
            IReadOnlyList<JsonElement> calls = ChainReferenceResolver.SplitIds(step, descriptor.Name, resolved, MaxIdsPerCall(descriptor));
            if (calls.Count == 0)
            {
                stepEnvelopes.Add(EmptyEnvelope(descriptor));
                continue;
            }

            budget.Reserve(step, calls.Count);
            var pages = new List<(JsonElement Envelope, bool SplitStart)>();
            foreach (JsonElement callArguments in calls)
            {
                JsonElement current = callArguments;
                bool reserved = true;
                bool splitStart = true;
                while (true)
                {
                    if (!reserved)
                    {
                        budget.Reserve(step, 1);
                    }

                    ToolCallResult result = await callInner(new ChainInnerCall(descriptor, current, chainId, step, definition), cancellationToken).ConfigureAwait(false);
                    definition = null;
                    if (reportProgressAsync is not null)
                    {
                        await reportProgressAsync(budget.Used, budget.Used + (steps.Count - step), cancellationToken).ConfigureAwait(false);
                    }

                    if (result.IsError)
                    {
                        return new ChainReadOutcome(EgressFilter.AnnotateChainStepError(result, step, descriptor.Name), stepEnvelopes, descriptors, state, budget.Used);
                    }

                    JsonElement envelope = ParseEnvelope(result, step, descriptor.Name);
                    state.Observe(envelope, step, descriptor.Name);
                    pages.Add((envelope, splitStart));
                    splitStart = false;
                    reserved = false;
                    if (NextCursorOf(envelope) is not { } cursor)
                    {
                        break;
                    }

                    current = JsonObjects.SetString(callArguments, CursorArgument, cursor);
                }
            }

            JsonElement merged = Merge(pages);
            CheckItemCap(merged, step, descriptor.Name);
            stepEnvelopes.Add(merged);
        }

        return new ChainReadOutcome(null, stepEnvelopes, descriptors, state, budget.Used);
    }

    /// <summary>Validates read steps (read tools of Revit only, no cursor, references to earlier steps).</summary>
    internal IReadOnlyList<ToolDescriptor> ValidateSteps(IReadOnlyList<ChainStep?> steps) =>
        ChainReferenceResolver.ValidateSteps(steps, name => _catalog.TryGet(name, out ToolDescriptor descriptor) ? descriptor : null);

    private static ReadChainRequest Parse(JsonElement arguments)
    {
        try
        {
            ReadChainRequest? request = arguments.Deserialize(ContractsJsonContext.Default.ReadChainRequest);
            if (request is not null && request.Steps is not null && request.Return.ValueKind == JsonValueKind.Object)
            {
                return request;
            }

            if (request is not null && request.Return.ValueKind == JsonValueKind.String)
            {
                // Some clients send an object argument as text: refused, with the shape to use.
                _ = ChainReturnSpec.Parse(request.Return);
            }
        }
        catch (JsonException)
        {
            // Mapped to a structured invalid_arguments error below.
        }

        throw new BimproxyException(
            ErrorCodes.InvalidArguments,
            "Invalid arguments for read_chain.",
            "Pass {\"steps\": [{\"tool\": \"<read tool>\", \"arguments\": {...}}, ...], \"return\": {\"from\": \"$1.data.items\", ...}}; see the tool description.",
            ErrorDetails.Technical());
    }

    /// <summary>The most ids one call of the tool accepts: the <c>maxItems</c> of its <c>ids</c> schema, a documented maximum, or no split.</summary>
    internal int MaxIdsPerCall(ToolDescriptor descriptor)
    {
        if (_catalog.TryGetProtocolTool(descriptor.Name, out ModelContextProtocol.Protocol.Tool tool)
            && tool.InputSchema.ValueKind == JsonValueKind.Object
            && tool.InputSchema.TryGetProperty("properties", out JsonElement properties)
            && properties.ValueKind == JsonValueKind.Object
            && properties.TryGetProperty(ChainReferenceResolver.IdsArgument, out JsonElement ids)
            && ids.ValueKind == JsonValueKind.Object
            && ids.TryGetProperty("maxItems", out JsonElement maxItems)
            && maxItems.TryGetInt32(out int max)
            && max >= 1)
        {
            return max;
        }

        return KnownIdMaximums.TryGetValue(descriptor.Name, out int known) ? known : BimproxyLimits.MaxChainItemsPerStep;
    }

    private static JsonElement ParseEnvelope(ToolCallResult result, int step, string tool)
    {
        string? text = result.Content.Count > 0 ? result.Content[0].Text : null;
        if (!string.IsNullOrEmpty(text))
        {
            try
            {
                using JsonDocument document = JsonDocument.Parse(text);
                if (document.RootElement.ValueKind == JsonValueKind.Object)
                {
                    return document.RootElement.Clone();
                }
            }
            catch (JsonException)
            {
                // Not a JSON envelope: refused below.
            }
        }

        throw new BimproxyException(
            ErrorCodes.InvalidArguments,
            string.Format(CultureInfo.InvariantCulture, "Step {0} ({1}) did not return a JSON response.", step, tool),
            "Use read tools that return data (not images) inside read_chain.",
            ErrorDetails.Technical(("step", step.ToString(CultureInfo.InvariantCulture)), ("tool", tool)));
    }

    private static string? NextCursorOf(JsonElement envelope) =>
        envelope.TryGetProperty("data", out JsonElement data)
        && data.ValueKind == JsonValueKind.Object
        && data.TryGetProperty("nextCursor", out JsonElement cursor)
        && cursor.ValueKind == JsonValueKind.String
        && !string.IsNullOrEmpty(cursor.GetString())
            ? cursor.GetString()
            : null;

    /// <summary>
    /// The envelope of a step whose <c>ids</c> list was empty (no call): <c>data</c> holds an empty array for every array of the
    /// tool's result, so paths such as <c>$2.data.items</c> stay valid and give no row.
    /// </summary>
    private JsonElement EmptyEnvelope(ToolDescriptor descriptor)
    {
        JsonElement schema = _catalog.GetOutputSchema(descriptor);
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteStartObject("data");
            if (schema.ValueKind == JsonValueKind.Object
                && schema.TryGetProperty("properties", out JsonElement properties)
                && properties.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty property in properties.EnumerateObject())
                {
                    if (IsArraySchema(property.Value))
                    {
                        writer.WriteStartArray(property.Name);
                        writer.WriteEndArray();
                    }
                }
            }

            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        using JsonDocument document = JsonDocument.Parse(buffer.ToArray());
        return document.RootElement.Clone();
    }

    private static bool IsArraySchema(JsonElement schema)
    {
        if (schema.ValueKind != JsonValueKind.Object || !schema.TryGetProperty("type", out JsonElement type))
        {
            return false;
        }

        return type.ValueKind switch
        {
            JsonValueKind.String => string.Equals(type.GetString(), "array", StringComparison.Ordinal),
            JsonValueKind.Array => type.EnumerateArray().Any(t => t.ValueKind == JsonValueKind.String && string.Equals(t.GetString(), "array", StringComparison.Ordinal)),
            _ => false,
        };
    }

    /// <summary>
    /// Merges the pages and splits of one step into one envelope: the first envelope, whose <c>data</c> arrays are the
    /// concatenation of every page in call order, whose dictionaries (<c>types</c>, <c>levels</c>...) are the union (first value
    /// kept), without <c>nextCursor</c>; <c>totalCount</c> is the sum of the first page of each split when all have one.
    /// </summary>
    internal static JsonElement Merge(IReadOnlyList<(JsonElement Envelope, bool SplitStart)> pages)
    {
        JsonElement first = pages[0].Envelope;
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            foreach (JsonProperty property in first.EnumerateObject())
            {
                if (!string.Equals(property.Name, "data", StringComparison.Ordinal))
                {
                    property.WriteTo(writer);
                    continue;
                }

                writer.WritePropertyName("data");
                WriteMergedData(writer, pages);
            }

            writer.WriteEndObject();
        }

        using JsonDocument document = JsonDocument.Parse(buffer.ToArray());
        return document.RootElement.Clone();
    }

    private static void WriteMergedData(Utf8JsonWriter writer, IReadOnlyList<(JsonElement Envelope, bool SplitStart)> pages)
    {
        var datas = new List<JsonElement>(pages.Count);
        foreach ((JsonElement envelope, _) in pages)
        {
            if (envelope.TryGetProperty("data", out JsonElement data))
            {
                datas.Add(data);
            }
        }

        JsonElement firstData = datas[0];
        if (firstData.ValueKind == JsonValueKind.Array)
        {
            writer.WriteStartArray();
            foreach (JsonElement data in datas.Where(d => d.ValueKind == JsonValueKind.Array))
            {
                foreach (JsonElement item in data.EnumerateArray())
                {
                    item.WriteTo(writer);
                }
            }

            writer.WriteEndArray();
            return;
        }

        if (firstData.ValueKind != JsonValueKind.Object || datas.Count == 1)
        {
            WriteWithoutCursor(writer, firstData);
            return;
        }

        var names = new List<string>();
        foreach (JsonElement data in datas.Where(d => d.ValueKind == JsonValueKind.Object))
        {
            foreach (JsonProperty property in data.EnumerateObject())
            {
                if (!names.Contains(property.Name, StringComparer.Ordinal))
                {
                    names.Add(property.Name);
                }
            }
        }

        writer.WriteStartObject();
        foreach (string name in names)
        {
            if (string.Equals(name, "nextCursor", StringComparison.Ordinal))
            {
                continue;
            }

            var values = new List<(JsonElement Value, bool SplitStart)>();
            for (int i = 0; i < pages.Count; i++)
            {
                if (pages[i].Envelope.TryGetProperty("data", out JsonElement data)
                    && data.ValueKind == JsonValueKind.Object
                    && data.TryGetProperty(name, out JsonElement value))
                {
                    values.Add((value, pages[i].SplitStart));
                }
            }

            writer.WritePropertyName(name);
            if (string.Equals(name, "totalCount", StringComparison.Ordinal))
            {
                WriteTotalCount(writer, values);
            }
            else if (values[0].Value.ValueKind == JsonValueKind.Array)
            {
                writer.WriteStartArray();
                foreach ((JsonElement value, _) in values.Where(v => v.Value.ValueKind == JsonValueKind.Array))
                {
                    foreach (JsonElement item in value.EnumerateArray())
                    {
                        item.WriteTo(writer);
                    }
                }

                writer.WriteEndArray();
            }
            else if (values[0].Value.ValueKind == JsonValueKind.Object)
            {
                var seen = new HashSet<string>(StringComparer.Ordinal);
                writer.WriteStartObject();
                foreach ((JsonElement value, _) in values.Where(v => v.Value.ValueKind == JsonValueKind.Object))
                {
                    foreach (JsonProperty member in value.EnumerateObject())
                    {
                        if (seen.Add(member.Name))
                        {
                            member.WriteTo(writer);
                        }
                    }
                }

                writer.WriteEndObject();
            }
            else
            {
                values[0].Value.WriteTo(writer);
            }
        }

        writer.WriteEndObject();
    }

    private static void WriteWithoutCursor(Utf8JsonWriter writer, JsonElement data)
    {
        if (data.ValueKind != JsonValueKind.Object)
        {
            data.WriteTo(writer);
            return;
        }

        writer.WriteStartObject();
        foreach (JsonProperty property in data.EnumerateObject())
        {
            if (!string.Equals(property.Name, "nextCursor", StringComparison.Ordinal))
            {
                property.WriteTo(writer);
            }
        }

        writer.WriteEndObject();
    }

    private static void WriteTotalCount(Utf8JsonWriter writer, List<(JsonElement Value, bool SplitStart)> values)
    {
        long total = 0;
        foreach ((JsonElement value, bool splitStart) in values)
        {
            if (!splitStart)
            {
                continue;
            }

            if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out long count))
            {
                writer.WriteNullValue();
                return;
            }

            total += count;
        }

        writer.WriteNumberValue(total);
    }

    private static void CheckItemCap(JsonElement envelope, int step, string tool)
    {
        if (!envelope.TryGetProperty("data", out JsonElement data))
        {
            return;
        }

        IEnumerable<JsonElement> arrays = data.ValueKind switch
        {
            JsonValueKind.Array => [data],
            JsonValueKind.Object => data.EnumerateObject().Select(p => p.Value).Where(v => v.ValueKind == JsonValueKind.Array),
            _ => [],
        };
        foreach (JsonElement array in arrays)
        {
            if (array.GetArrayLength() > BimproxyLimits.MaxChainItemsPerStep)
            {
                throw new BimproxyException(
                    ErrorCodes.LimitExceeded,
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "Step {0} ({1}) read {2} items; a chain step reads at most {3}.",
                        step,
                        tool,
                        array.GetArrayLength(),
                        BimproxyLimits.MaxChainItemsPerStep),
                    "Narrow the step (filters, category, level) so that it reads at most this many items.",
                    ErrorDetails.Technical(("step", step.ToString(CultureInfo.InvariantCulture)), ("tool", tool)));
            }
        }
    }

    internal static PrivacyLevel PrivacyLevelOf(string privacy) => privacy switch
    {
        "open" => PrivacyLevel.Open,
        "protected" => PrivacyLevel.Protected,
        _ => PrivacyLevel.Strict,
    };

    /// <summary>What the inner responses must share (model version, privacy level), and what the result keeps of them.</summary>
    internal sealed class ChainState
    {
        private readonly HashSet<string> _warningKeys = new(StringComparer.Ordinal);

        public List<JsonElement> Sources { get; } = [];

        public List<JsonElement> Warnings { get; } = [];

        public string? ModelVersion { get; private set; }

        public string? Privacy { get; private set; }

        public JsonElement? Document { get; private set; }

        public JsonElement? Units { get; private set; }

        public void Observe(JsonElement envelope, int step, string tool)
        {
            // A response without a model version (list_documents) reads no single model state and is not compared.
            if (envelope.TryGetProperty("modelVersion", out JsonElement version) && version.ValueKind == JsonValueKind.String)
            {
                string value = version.GetString() ?? string.Empty;
                if (ModelVersion is null)
                {
                    ModelVersion = value;
                }
                else if (!string.Equals(ModelVersion, value, StringComparison.Ordinal))
                {
                    throw Changed(step, tool, "The model changed, or another document answered, between two inner calls; nothing is returned.");
                }
            }

            string privacy = envelope.TryGetProperty("privacy", out JsonElement level) && level.ValueKind == JsonValueKind.String
                ? level.GetString() ?? "strict"
                : "strict";
            if (Privacy is null)
            {
                Privacy = privacy;
            }
            else if (!string.Equals(Privacy, privacy, StringComparison.Ordinal))
            {
                throw Changed(step, tool, "The anonymization level changed between two inner calls; nothing is returned.");
            }

            if (Document is null && envelope.TryGetProperty("document", out JsonElement document) && document.ValueKind == JsonValueKind.Object)
            {
                Document = document;
            }

            if (Units is null && envelope.TryGetProperty("units", out JsonElement units) && units.ValueKind == JsonValueKind.Object)
            {
                Units = units;
            }

            if (envelope.TryGetProperty("warnings", out JsonElement warnings) && warnings.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement warning in warnings.EnumerateArray())
                {
                    // The server followed every cursor: "resume with nextCursor" no longer applies.
                    if (warning.ValueKind == JsonValueKind.Object
                        && warning.TryGetProperty("code", out JsonElement code)
                        && !string.Equals(code.GetString(), QueryElementsTool.PartialScanWarningCode, StringComparison.Ordinal)
                        && _warningKeys.Add(warning.GetRawText()))
                    {
                        Warnings.Add(warning);
                    }
                }
            }

            Sources.Add(envelope);
        }

        private static BimproxyException Changed(int step, string tool, string message) =>
            new(
                ErrorCodes.ModelChangedDuringChain,
                message,
                "Run the same read_chain again; if it keeps failing, ask the user whether the model is being edited or the active document changed (pass 'documentId' in every step).",
                ErrorDetails.Technical(("step", step.ToString(CultureInfo.InvariantCulture)), ("tool", tool)));
    }
}
