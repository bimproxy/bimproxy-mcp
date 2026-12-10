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
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Meta;
using BIMproxy.Core;
using BIMproxy.Core.Chains;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Privacy;
using BIMproxy.Core.Writes;

namespace BIMproxy.Server.Tools;

/// <summary>The ordinary batch built from a read prefix, and what the read did.</summary>
/// <param name="Arguments">Arguments of the expanded <c>execute_batch</c>, as Revit receives them.</param>
/// <param name="Summary">Rows and inner calls of the read.</param>
internal sealed record PreparedBatch(JsonElement Arguments, ExecuteBatchReadSummary Summary);

/// <summary>
/// The read prefix of <c>execute_batch</c> (ADR 0030 phase 2): runs the read steps with the machinery of <c>read_chain</c>,
/// expands the operations from the rows (<see cref="BatchReadExpander"/>) and builds an ordinary batch with the model
/// version of the read. Revit receives a normal <c>execute_batch</c>: confirmation, dry run, plan fingerprint and the
/// single undo work as for any batch. The rows never leave the server except as write arguments sent to the add-in.
/// </summary>
internal sealed class BatchReadPrefix
{
    private const string ReadProperty = "read";
    private const string OperationsProperty = "operations";
    private const string ModelVersionProperty = "modelVersion";
    private const string DocumentIdProperty = "documentId";

    private static readonly string[] ReadSyntaxMarkers = [BatchReadExpander.ForEachMember, "$read", "$item"];

    private readonly McpToolCatalog _catalog;
    private readonly ReadChainRunner _runner;
    private readonly BimproxyLimits _limits;

    public BatchReadPrefix(McpToolCatalog catalog, ReadChainRunner runner, BimproxyLimits limits)
    {
        _catalog = catalog;
        _runner = runner;
        _limits = limits;
    }

    /// <summary>Whether the arguments of <c>execute_batch</c> carry a read prefix.</summary>
    public static bool HasRead(JsonElement arguments) =>
        arguments.ValueKind == JsonValueKind.Object
        && arguments.TryGetProperty(ReadProperty, out JsonElement read)
        && read.ValueKind != JsonValueKind.Null;

    /// <summary>
    /// In a batch without read prefix, refuses the forms that need one. A batch that does not even contain their markers is
    /// not parsed: it goes to Revit exactly as before.
    /// </summary>
    /// <param name="arguments">Arguments of <c>execute_batch</c>.</param>
    public static void CheckWithoutRead(JsonElement arguments)
    {
        string raw = arguments.GetRawText();
        if (!ReadSyntaxMarkers.Any(marker => raw.Contains(marker, StringComparison.Ordinal)))
        {
            return;
        }

        ExecuteBatchRequest? request;
        try
        {
            request = arguments.Deserialize(ContractsJsonContext.Default.ExecuteBatchRequest);
        }
        catch (JsonException)
        {
            // Malformed: the add-in refuses it as today.
            return;
        }

        BatchReadExpander.RefuseWithoutRead(request?.Operations);
    }

    /// <summary>Runs the read and builds the ordinary batch. Errors are returned (never thrown), except the cancellation of the client.</summary>
    /// <param name="arguments">Arguments of <c>execute_batch</c> as the AI sent them (AI-supplied confirm already removed when elicitation is used).</param>
    /// <param name="chainId">Call id of <c>execute_batch</c>, the chain id of every inner read.</param>
    /// <param name="callInner">Makes one inner read through the bridge (refused while the circuit is open, never counted).</param>
    /// <param name="reportProgressAsync">Progress callback of the client, or null.</param>
    /// <param name="failure">Builds the error result of an exception.</param>
    /// <param name="cancellationToken">Cancelled by the client.</param>
    /// <returns>The prepared batch, or the error to return.</returns>
    public async Task<(PreparedBatch? Batch, ToolCallResult? Error)> PrepareAsync(
        JsonElement arguments,
        string chainId,
        Func<ChainInnerCall, CancellationToken, Task<ToolCallResult>> callInner,
        Func<int, int, CancellationToken, ValueTask>? reportProgressAsync,
        Func<BimproxyException, ToolCallResult> failure,
        CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(_limits.LongCallTimeout);
        try
        {
            return await PrepareCoreAsync(arguments, chainId, callInner, reportProgressAsync, deadline.Token).ConfigureAwait(false);
        }
        catch (BimproxyException ex)
        {
            return (null, failure(ex));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return (null, failure(new BimproxyException(
                ErrorCodes.Timeout,
                "The read of the batch did not complete in time; nothing was changed.",
                "Revit may be busy, or the read is too large: ask the user whether Revit shows a dialog, or narrow the read steps (filters, category, level), then retry.",
                ErrorDetails.Technical(("timeoutSeconds", ((int)_limits.LongCallTimeout.TotalSeconds).ToString(CultureInfo.InvariantCulture))))));
        }
    }

    private async Task<(PreparedBatch? Batch, ToolCallResult? Error)> PrepareCoreAsync(
        JsonElement arguments,
        string chainId,
        Func<ChainInnerCall, CancellationToken, Task<ToolCallResult>> callInner,
        Func<int, int, CancellationToken, ValueTask>? reportProgressAsync,
        CancellationToken cancellationToken)
    {
        ExecuteBatchRequest request = ParseRequest(arguments);
        (IReadOnlyList<ReadChainStep> steps, JsonElement? returnClause) = ParseRead(request.Read!);
        ChainReturnSpec? spec = returnClause is { } clause ? ChainReturnSpec.Parse(clause) : null;

        // Today's checks of the operations (tools, per-step fields, references between operations), before any read.
        _ = BatchReferenceResolver.ValidateOperations(request.Operations, Lookup);
        steps = WithBatchDocument(steps, request.DocumentId);
        IReadOnlyList<ToolDescriptor> descriptors = _runner.ValidateSteps([.. steps.Select(s => new ChainStep(s.Tool, s.Arguments))]);

        // The definition journaled with the first inner read is the read prefix as the AI sent it, never results.
        ChainReadOutcome read = await _runner.ReadAsync(steps, ReadDefinition(arguments), chainId, callInner, reportProgressAsync, descriptors, cancellationToken).ConfigureAwait(false);
        if (read.Error is not null)
        {
            return (null, read.Error);
        }

        JsonElement? returned = spec is null ? null : ReadChainRunner.Evaluate(spec, read).Data;
        BatchExpansion expansion = BatchReadExpander.Expand(
            request.Operations,
            new BatchReadRows(read.Envelopes, [.. read.Descriptors.Select(d => d.Name)], returned),
            MaxItems);

        // The expanded batch passes the same checks as a batch written by the AI.
        _ = BatchReferenceResolver.ValidateOperations(
            [.. expansion.Operations.Select(o => new ExecuteBatchOperation { Tool = o.Tool, Arguments = ToDictionary(o.Arguments) })],
            Lookup);

        string? modelVersion = read.State.ModelVersion;
        if (modelVersion is not null && request.ModelVersion is { Length: > 0 } given && !string.Equals(given, modelVersion, StringComparison.Ordinal))
        {
            throw new BimproxyException(
                ErrorCodes.StaleModelVersion,
                "The model changed since the 'modelVersion' you passed; nothing was changed.",
                "Leave out 'modelVersion' (the batch uses the one of its read), or read the model again and retry.",
                ErrorDetails.Technical(("expected", given), ("actual", modelVersion)));
        }

        JsonElement expanded = BuildBatch(arguments, expansion.Operations, modelVersion);
        return (new PreparedBatch(expanded, new ExecuteBatchReadSummary(expansion.Rows, read.InnerCalls)), null);
    }

    private ToolDescriptor? Lookup(string name) => _catalog.TryGet(name, out ToolDescriptor descriptor) ? descriptor : null;

    /// <summary>The <c>maxItems</c> of an argument in the full input schema of a tool, or null.</summary>
    internal int? MaxItems(string tool, IReadOnlyList<string> path)
    {
        if (!_catalog.TryGetProtocolTool(tool, out ModelContextProtocol.Protocol.Tool protocolTool))
        {
            return null;
        }

        JsonElement node = protocolTool.InputSchema;
        foreach (string segment in path)
        {
            if (node.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            if (string.Equals(segment, "[]", StringComparison.Ordinal))
            {
                if (!node.TryGetProperty("items", out node))
                {
                    return null;
                }
            }
            else if (!node.TryGetProperty("properties", out JsonElement properties)
                || properties.ValueKind != JsonValueKind.Object
                || !properties.TryGetProperty(segment, out node))
            {
                return null;
            }
        }

        return node.ValueKind == JsonValueKind.Object
            && node.TryGetProperty("maxItems", out JsonElement max)
            && max.TryGetInt32(out int value)
            && value >= 1
                ? value
                : null;
    }

    /// <summary>Read steps that name no document read the document of the batch, when the tool accepts <c>documentId</c>.</summary>
    private List<ReadChainStep> WithBatchDocument(IReadOnlyList<ReadChainStep> steps, string? documentId)
    {
        var result = new List<ReadChainStep>(steps.Count);
        foreach (ReadChainStep step in steps)
        {
            if (string.IsNullOrEmpty(documentId)
                || step?.Arguments is null
                || step.Arguments.ContainsKey(DocumentIdProperty)
                || !AcceptsDocumentId(step.Tool))
            {
                result.Add(step!);
                continue;
            }

            var arguments = new Dictionary<string, JsonElement>(step.Arguments, StringComparer.Ordinal)
            {
                [DocumentIdProperty] = StringElement(documentId),
            };
            result.Add(step with { Arguments = arguments });
        }

        return result;
    }

    private static JsonElement StringElement(string value)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStringValue(value);
        }

        using JsonDocument document = JsonDocument.Parse(buffer.ToArray());
        return document.RootElement.Clone();
    }

    private bool AcceptsDocumentId(string? tool) =>
        tool is not null
        && _catalog.TryGetProtocolTool(tool.Trim(), out ModelContextProtocol.Protocol.Tool protocolTool)
        && protocolTool.InputSchema.ValueKind == JsonValueKind.Object
        && protocolTool.InputSchema.TryGetProperty("properties", out JsonElement properties)
        && properties.ValueKind == JsonValueKind.Object
        && properties.TryGetProperty(DocumentIdProperty, out _);

    private static ExecuteBatchRequest ParseRequest(JsonElement arguments)
    {
        try
        {
            ExecuteBatchRequest? request = arguments.Deserialize(ContractsJsonContext.Default.ExecuteBatchRequest);
            if (request?.Operations is not null && request.Read is not null)
            {
                return request;
            }
        }
        catch (JsonException)
        {
            // Mapped to a structured invalid_arguments error below.
        }

        throw new BimproxyException(
            ErrorCodes.InvalidArguments,
            "Invalid arguments for execute_batch.",
            "Pass {\"read\": {\"steps\": [...], \"return\": {...}}, \"operations\": [{\"tool\": \"<write tool>\", \"arguments\": {...}}, ...]}; see the tool description.",
            ErrorDetails.Technical());
    }

    /// <summary>Parses <c>read</c>: <c>steps</c> (as in read_chain) and an optional <c>return</c>; any other member is refused.</summary>
    private static (IReadOnlyList<ReadChainStep> Steps, JsonElement? Return) ParseRead(IReadOnlyDictionary<string, JsonElement> read)
    {
        JsonElement? returnClause = null;
        JsonElement? steps = null;
        foreach (KeyValuePair<string, JsonElement> member in read)
        {
            switch (member.Key)
            {
                case "steps":
                    steps = member.Value;
                    break;
                case "return" when member.Value.ValueKind != JsonValueKind.Null:
                    returnClause = member.Value;
                    break;
                case "return":
                    break;
                default:
                    throw InvalidRead(string.Format(CultureInfo.InvariantCulture, "Unknown member '{0}' in 'read'.", member.Key));
            }
        }

        if (steps is not { ValueKind: JsonValueKind.Array } array)
        {
            throw InvalidRead("'read' needs 'steps': 1 to 10 read steps.");
        }

        // Parsed with the contract of read_chain (strict members), the return clause apart.
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WritePropertyName("steps");
            array.WriteTo(writer);
            writer.WriteStartObject("return");
            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        try
        {
            ReadChainRequest? parsed = JsonSerializer.Deserialize(buffer.ToArray(), ContractsJsonContext.Default.ReadChainRequest);
            if (parsed?.Steps is not null)
            {
                return (parsed.Steps, returnClause);
            }
        }
        catch (JsonException)
        {
            // Refused below.
        }

        throw InvalidRead("Invalid 'read.steps'.");
    }

    private static BimproxyException InvalidRead(string message) =>
        new(
            ErrorCodes.InvalidArguments,
            message,
            "Pass \"read\": {\"steps\": [{\"tool\": \"<read tool>\", \"arguments\": {...}}], \"return\": {...}} with the steps and the optional return of read_chain.",
            ErrorDetails.Technical(("tool", ExecuteBatchTool.Name)));

    private static string ReadDefinition(JsonElement arguments) => arguments.GetProperty(ReadProperty).GetRawText();

    private static Dictionary<string, JsonElement> ToDictionary(JsonElement arguments) =>
        arguments.EnumerateObject().ToDictionary(p => p.Name, p => p.Value, StringComparer.Ordinal);

    /// <summary>The ordinary batch: the AI arguments without <c>read</c>, with the expanded operations and the model version of the read.</summary>
    private static JsonElement BuildBatch(JsonElement arguments, IReadOnlyList<ExpandedBatchOperation> operations, string? modelVersion)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            bool wroteVersion = false;
            foreach (JsonProperty property in arguments.EnumerateObject())
            {
                switch (property.Name)
                {
                    case ReadProperty:
                        break;
                    case OperationsProperty:
                        writer.WriteStartArray(OperationsProperty);
                        foreach (ExpandedBatchOperation operation in operations)
                        {
                            writer.WriteStartObject();
                            writer.WriteString("tool", operation.Tool);
                            writer.WritePropertyName("arguments");
                            operation.Arguments.WriteTo(writer);
                            writer.WriteEndObject();
                        }

                        writer.WriteEndArray();
                        break;
                    case ModelVersionProperty when modelVersion is not null:
                        writer.WriteString(ModelVersionProperty, modelVersion);
                        wroteVersion = true;
                        break;
                    default:
                        property.WriteTo(writer);
                        break;
                }
            }

            if (!wroteVersion && modelVersion is not null)
            {
                writer.WriteString(ModelVersionProperty, modelVersion);
            }

            writer.WriteEndObject();
        }

        using JsonDocument document = JsonDocument.Parse(buffer.ToArray());
        return document.RootElement.Clone();
    }

    /// <summary>
    /// The envelope of a successful response of the expanded batch with <c>data.data.read</c> (rows and inner calls, technical
    /// numbers) added, or null when the text is not such an envelope.
    /// </summary>
    public static string? AddSummary(string text, ExecuteBatchReadSummary summary)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(text);
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("data", out JsonElement data)
                || data.ValueKind != JsonValueKind.Object
                || !data.TryGetProperty("data", out JsonElement inner)
                || inner.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            using var buffer = new MemoryStream();
            using (var writer = new Utf8JsonWriter(buffer))
            {
                writer.WriteStartObject();
                foreach (JsonProperty property in root.EnumerateObject())
                {
                    if (!string.Equals(property.Name, "data", StringComparison.Ordinal))
                    {
                        property.WriteTo(writer);
                        continue;
                    }

                    writer.WriteStartObject("data");
                    foreach (JsonProperty member in data.EnumerateObject())
                    {
                        if (!string.Equals(member.Name, "data", StringComparison.Ordinal))
                        {
                            member.WriteTo(writer);
                            continue;
                        }

                        writer.WriteStartObject("data");
                        foreach (JsonProperty field in inner.EnumerateObject())
                        {
                            if (!string.Equals(field.Name, ReadProperty, StringComparison.Ordinal))
                            {
                                field.WriteTo(writer);
                            }
                        }

                        writer.WriteStartObject(ReadProperty);
                        writer.WriteNumber("rows", summary.Rows);
                        writer.WriteNumber("innerCalls", summary.InnerCalls);
                        writer.WriteEndObject();
                        writer.WriteEndObject();
                    }

                    writer.WriteEndObject();
                }

                writer.WriteEndObject();
            }

            return System.Text.Encoding.UTF8.GetString(buffer.ToArray());
        }
        catch (JsonException)
        {
            // Not a JSON envelope: left as it is.
            return null;
        }
    }
}
