// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Tools;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Privacy;
using BIMproxy.Core.References;

namespace BIMproxy.Core.Chains;

/// <summary>One step of a read chain: a read tool and its raw arguments (references not resolved yet).</summary>
/// <param name="Tool">MCP name of a read tool.</param>
/// <param name="Arguments">Raw arguments; string values may be <c>$&lt;step&gt;.&lt;path&gt;</c> references.</param>
public sealed record ChainStep(string Tool, IReadOnlyDictionary<string, JsonElement>? Arguments);

/// <summary>
/// Pure validation and reference resolution of the steps of <c>read_chain</c> (ADR 0030 §1). Reuses the path grammar
/// of <c>execute_batch</c> (<see cref="Writes.BatchReferenceResolver"/>) and adds <c>[*]</c>: every item of an array.
/// </summary>
/// <remarks>
/// A reference is always a whole JSON string value, resolved against the response envelope of an earlier step
/// (<c>$1.data.items[*].element.id</c>). There is no string building: a reference inside a longer string is refused.
/// A reference with <c>[*]</c> becomes a JSON array of every value it reaches; as an item of an array it is spliced
/// into that array (<c>"ids": ["$1.data.items[*].hostId", 42]</c>). Resolved values are copied as they are and never
/// scanned again for references, so a value read from the model can never act as a reference.
/// </remarks>
public static class ChainReferenceResolver
{
    /// <summary>Name of the argument that is split to the maximum of the tool.</summary>
    public const string IdsArgument = "ids";

    private const int MaxJsonDepth = 32;

    private static readonly HashSet<string> ForbiddenStepProperties = new(StringComparer.Ordinal)
    {
        "cursor",
    };

    private static readonly Regex EmbeddedReferencePattern = new(
        @"(?<escape>\\)?\$(?<step>[0-9]+)(?<path>(?:\.[A-Za-z_][A-Za-z0-9_]*|\[(?:\d+|\*)\])+)",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex AttemptedWholeReferencePattern = new(
        @"^\$[0-9]+(?:\.$|\.[A-Za-z_\.]|\[)",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex EscapedWholeReferencePattern = new(
        @"^\\\$(?<step>[0-9]+)(?<path>(?:\.[A-Za-z_][A-Za-z0-9_]*|\[(?:\d+|\*)\])+)$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex ValidWholeReferencePattern = new(
        @"^\$(?<step>[0-9]+)(?<path>(?:\.[A-Za-z_][A-Za-z0-9_]*|\[(?:\d+|\*)\])+)$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>
    /// Validates the chain: 1 to <see cref="BimproxyLimits.MaxChainSteps"/> steps, each a known <see cref="RiskLevel.Read"/>
    /// tool that runs in Revit (no view, write, script or server-side meta tool, so no nested chain), an arguments object
    /// without <c>cursor</c> (the server follows pages itself), and references that are well formed and target an
    /// earlier step.
    /// </summary>
    /// <param name="steps">Requested steps.</param>
    /// <param name="resolveDescriptor">Looks up a catalog descriptor by tool name, null when unknown.</param>
    /// <returns>The descriptor of each step, in order.</returns>
    public static IReadOnlyList<ToolDescriptor> ValidateSteps(
        IReadOnlyList<ChainStep?>? steps,
        Func<string, ToolDescriptor?> resolveDescriptor)
    {
        if (resolveDescriptor is null)
        {
            throw new ArgumentNullException(nameof(resolveDescriptor));
        }

        if (steps is null || steps.Count == 0 || steps.Count > BimproxyLimits.MaxChainSteps)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                string.Format(
                    CultureInfo.InvariantCulture,
                    "'steps' must contain 1 to {0} read steps.",
                    BimproxyLimits.MaxChainSteps),
                "Pass 1 to 10 steps; split a longer request into several chains.");
        }

        var descriptors = new List<ToolDescriptor>(steps.Count);
        for (int i = 0; i < steps.Count; i++)
        {
            int stepNumber = i + 1;
            ChainStep? step = steps[i];
            string toolName = step?.Tool?.Trim() ?? string.Empty;
            if (step is null || toolName.Length == 0)
            {
                throw StepInvalid(stepNumber, string.Empty, "'tool' must not be empty.", "Give the name of a read tool for every step.");
            }

            ToolDescriptor? descriptor = resolveDescriptor(toolName);
            if (descriptor is null)
            {
                throw StepInvalid(
                    stepNumber,
                    toolName,
                    string.Format(CultureInfo.InvariantCulture, "Unknown tool '{0}'.", toolName),
                    "Use read tools of any toolset; see describe_capabilities.");
            }

            if (descriptor.Risk != RiskLevel.Read || descriptor.ExecutesInServer)
            {
                throw StepInvalid(
                    stepNumber,
                    toolName,
                    string.Format(CultureInfo.InvariantCulture, "Tool '{0}' cannot be called inside read_chain.", toolName),
                    "Only read tools that run in Revit are allowed in a chain: no view, write, script or meta tool.");
            }

            if (step.Arguments is null)
            {
                throw StepInvalid(stepNumber, toolName, "'arguments' must be a JSON object.", "Provide an 'arguments' object for every step.");
            }

            foreach (KeyValuePair<string, JsonElement> pair in step.Arguments)
            {
                if (ForbiddenStepProperties.Contains(pair.Key) && pair.Value.ValueKind != JsonValueKind.Null)
                {
                    throw StepInvalid(
                        stepNumber,
                        toolName,
                        string.Format(CultureInfo.InvariantCulture, "Per-step '{0}' is not allowed inside read_chain.", pair.Key),
                        "Leave out 'cursor': the server reads every page of a step itself.");
                }

                ValidateElement(stepNumber, toolName, pair.Value, depth: 1);
            }

            descriptors.Add(descriptor);
        }

        return descriptors;
    }

    /// <summary>
    /// Resolves every reference of the raw arguments of step <paramref name="currentStep"/> against the response
    /// envelopes of the earlier steps (after pages and splits were merged by the caller).
    /// </summary>
    /// <param name="currentStep">1-based number of the step being prepared.</param>
    /// <param name="toolName">Tool of the step, for messages.</param>
    /// <param name="rawArguments">Raw arguments of the step.</param>
    /// <param name="priorStepResults">Anonymized response envelopes of steps <c>1 .. currentStep - 1</c>.</param>
    /// <returns>The resolved arguments object.</returns>
    public static JsonElement ResolveArguments(
        int currentStep,
        string toolName,
        IReadOnlyDictionary<string, JsonElement> rawArguments,
        IReadOnlyList<JsonElement> priorStepResults)
    {
        if (currentStep < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(currentStep), "Step index must be 1-based.");
        }

        if (toolName is null)
        {
            throw new ArgumentNullException(nameof(toolName));
        }

        if (rawArguments is null)
        {
            throw new ArgumentNullException(nameof(rawArguments));
        }

        if (priorStepResults is null)
        {
            throw new ArgumentNullException(nameof(priorStepResults));
        }

        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            foreach (KeyValuePair<string, JsonElement> pair in rawArguments)
            {
                writer.WritePropertyName(pair.Key);
                WriteResolved(writer, currentStep, toolName, pair.Value, priorStepResults, depth: 1, inArray: false);
            }

            writer.WriteEndObject();
        }

        using JsonDocument parsed = JsonDocument.Parse(buffer.ToArray());
        return parsed.RootElement.Clone();
    }

    /// <summary>
    /// Splits resolved arguments whose <c>ids</c> array is longer than the maximum of the tool into several calls of at
    /// most <paramref name="maxIdsPerCall"/> ids each, in order, duplicates removed (first occurrence kept). Arguments
    /// without an <c>ids</c> array are returned as one call. An empty <c>ids</c> array gives no call at all: the
    /// step has nothing to read and its result is empty.
    /// </summary>
    /// <param name="currentStep">1-based step number, for messages.</param>
    /// <param name="toolName">Tool of the step, for messages.</param>
    /// <param name="resolvedArguments">Arguments returned by <see cref="ResolveArguments"/>.</param>
    /// <param name="maxIdsPerCall">Most ids the tool accepts in one call.</param>
    /// <returns>The argument objects of the inner calls, in order.</returns>
    public static IReadOnlyList<JsonElement> SplitIds(int currentStep, string toolName, JsonElement resolvedArguments, int maxIdsPerCall)
    {
        if (maxIdsPerCall < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxIdsPerCall), "A tool accepts at least one id per call.");
        }

        if (resolvedArguments.ValueKind != JsonValueKind.Object
            || !resolvedArguments.TryGetProperty(IdsArgument, out JsonElement ids)
            || ids.ValueKind != JsonValueKind.Array)
        {
            return [resolvedArguments];
        }

        var unique = new List<JsonElement>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (JsonElement id in ids.EnumerateArray())
        {
            if (seen.Add(ChainValues.KeyOf(id) ?? id.GetRawText()))
            {
                unique.Add(id);
            }
        }

        if (unique.Count > BimproxyLimits.MaxChainItemsPerStep)
        {
            throw new BimproxyException(
                ErrorCodes.LimitExceeded,
                string.Format(
                    CultureInfo.InvariantCulture,
                    "Step {0} ({1}) failed: {2} ids exceed the limit of {3} items per step.",
                    currentStep,
                    toolName,
                    unique.Count,
                    BimproxyLimits.MaxChainItemsPerStep),
                "Narrow the earlier step (filters, category, level) so that each step handles at most this many items.",
                ErrorDetails.Technical(("step", currentStep.ToString(CultureInfo.InvariantCulture)), ("tool", toolName)));
        }

        if (unique.Count == ids.GetArrayLength() && unique.Count <= maxIdsPerCall)
        {
            return unique.Count == 0 ? [] : [resolvedArguments];
        }

        var calls = new List<JsonElement>();
        for (int start = 0; start < unique.Count; start += maxIdsPerCall)
        {
            calls.Add(WithIds(resolvedArguments, unique, start, Math.Min(maxIdsPerCall, unique.Count - start)));
        }

        return calls;
    }

    private static JsonElement WithIds(JsonElement arguments, List<JsonElement> ids, int start, int count)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            foreach (JsonProperty property in arguments.EnumerateObject())
            {
                writer.WritePropertyName(property.Name);
                if (string.Equals(property.Name, IdsArgument, StringComparison.Ordinal))
                {
                    writer.WriteStartArray();
                    for (int i = start; i < start + count; i++)
                    {
                        ids[i].WriteTo(writer);
                    }

                    writer.WriteEndArray();
                }
                else
                {
                    property.Value.WriteTo(writer);
                }
            }

            writer.WriteEndObject();
        }

        using JsonDocument parsed = JsonDocument.Parse(buffer.ToArray());
        return parsed.RootElement.Clone();
    }

    private static void ValidateElement(int currentStep, string toolName, JsonElement element, int depth)
    {
        if (depth > MaxJsonDepth)
        {
            throw StepInvalid(currentStep, toolName, "Arguments exceed the maximum nesting depth.", "Simplify the arguments object to at most 32 nested levels.");
        }

        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (JsonProperty property in element.EnumerateObject())
                {
                    ValidateElement(currentStep, toolName, property.Value, depth + 1);
                }

                break;

            case JsonValueKind.Array:
                foreach (JsonElement item in element.EnumerateArray())
                {
                    ValidateElement(currentStep, toolName, item, depth + 1);
                }

                break;

            case JsonValueKind.String:
                _ = ParseString(currentStep, toolName, element.GetString() ?? string.Empty);
                break;
        }
    }

    private static void WriteResolved(
        Utf8JsonWriter writer,
        int currentStep,
        string toolName,
        JsonElement element,
        IReadOnlyList<JsonElement> priorStepResults,
        int depth,
        bool inArray)
    {
        if (depth > MaxJsonDepth)
        {
            throw StepInvalid(currentStep, toolName, "Arguments exceed the maximum nesting depth.", "Simplify the arguments object to at most 32 nested levels.");
        }

        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (JsonProperty property in element.EnumerateObject())
                {
                    writer.WritePropertyName(property.Name);
                    WriteResolved(writer, currentStep, toolName, property.Value, priorStepResults, depth + 1, inArray: false);
                }

                writer.WriteEndObject();
                break;

            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (JsonElement item in element.EnumerateArray())
                {
                    WriteResolved(writer, currentStep, toolName, item, priorStepResults, depth + 1, inArray: true);
                }

                writer.WriteEndArray();
                break;

            case JsonValueKind.String:
                WriteResolvedString(writer, currentStep, toolName, element.GetString() ?? string.Empty, priorStepResults, inArray);
                break;

            default:
                element.WriteTo(writer);
                break;
        }
    }

    private static void WriteResolvedString(
        Utf8JsonWriter writer,
        int currentStep,
        string toolName,
        string text,
        IReadOnlyList<JsonElement> priorStepResults,
        bool inArray)
    {
        ParsedString parsed = ParseString(currentStep, toolName, text);
        if (parsed.Reference is null)
        {
            writer.WriteStringValue(parsed.Literal);
            return;
        }

        ChainReference reference = parsed.Reference;
        ReferenceErrors errors = Errors(currentStep, toolName);
        JsonElement root = ReferencePath.StepRoot(reference.Raw, reference.Step, priorStepResults, errors);
        if (!ReferencePath.HasWildcard(reference.Segments))
        {
            ReferencePath.EvaluateSingle(reference.Raw, reference.Step, reference.Segments, root, errors).WriteTo(writer);
            return;
        }

        List<JsonElement> values = ReferencePath.EvaluateAll(
            reference.Raw,
            reference.Step,
            reference.Segments,
            root,
            BimproxyLimits.MaxChainItemsPerStep,
            errors);
        if (!inArray)
        {
            writer.WriteStartArray();
        }

        foreach (JsonElement value in values)
        {
            value.WriteTo(writer);
        }

        if (!inArray)
        {
            writer.WriteEndArray();
        }
    }

    private static ParsedString ParseString(int currentStep, string toolName, string text)
    {
        if (text.IndexOf('$') < 0)
        {
            return new ParsedString(text, null);
        }

        Match escapedWhole = EscapedWholeReferencePattern.Match(text);
        if (escapedWhole.Success)
        {
            return new ParsedString(text.Substring(1), null);
        }

        Match whole = ValidWholeReferencePattern.Match(text);
        if (whole.Success)
        {
            return new ParsedString(text, Parse(currentStep, toolName, text, whole.Groups["step"].Value, whole.Groups["path"].Value));
        }

        if (AttemptedWholeReferencePattern.IsMatch(text))
        {
            throw StepInvalid(
                currentStep,
                toolName,
                string.Format(CultureInfo.InvariantCulture, "Malformed chain reference '{0}'.", text),
                "Use '$<step>.<path>' with a 1-based earlier step number, property names, '[n]' or '[*]' (for example '$1.data.items[*].element.id').",
                ("reference", text));
        }

        foreach (Match match in EmbeddedReferencePattern.Matches(text))
        {
            if (!match.Groups["escape"].Success)
            {
                throw StepInvalid(
                    currentStep,
                    toolName,
                    string.Format(CultureInfo.InvariantCulture, "Reference '{0}' must be the whole value, not part of a longer text.", match.Value),
                    "read_chain builds no strings: pass the reference as the entire value, or escape it as '\\$' to keep it as text.",
                    ("reference", match.Value));
            }
        }

        string literal = EmbeddedReferencePattern.Replace(text, match => "$" + match.Groups["step"].Value + match.Groups["path"].Value);
        return new ParsedString(literal, null);
    }

    private static ChainReference Parse(int currentStep, string toolName, string raw, string stepDigits, string rawPath)
    {
        if (!int.TryParse(stepDigits, NumberStyles.None, CultureInfo.InvariantCulture, out int targetStep) || targetStep < 1)
        {
            throw StepInvalid(
                currentStep,
                toolName,
                string.Format(CultureInfo.InvariantCulture, "Chain step references are 1-based; '{0}' is invalid.", raw),
                "Use '$1' for the first step, '$2' for the second, and so on.",
                ("reference", raw));
        }

        if (targetStep >= currentStep)
        {
            throw StepInvalid(
                currentStep,
                toolName,
                string.Format(
                    CultureInfo.InvariantCulture,
                    "Reference '{0}' targets step {1}, which has not run before step {2}.",
                    raw,
                    targetStep,
                    currentStep),
                currentStep == 1
                    ? "Step 1 cannot reference any earlier step."
                    : string.Format(CultureInfo.InvariantCulture, "Step {0} can only reference earlier steps ($1 to ${1}).", currentStep, currentStep - 1),
                ("reference", raw));
        }

        return new ChainReference(raw, targetStep, ReferencePath.Parse(raw, rawPath, allowWildcard: true, Errors(currentStep, toolName)));
    }

    private static ReferenceErrors Errors(int currentStep, string toolName) => new(
        (reason, hint, rawReference) => StepInvalid(currentStep, toolName, reason, hint, ("reference", rawReference)),
        Syntax: "Use '$<step>.<path>' such as '$1.data.items[*].element.id'.",
        IndexSyntax: "Use '[n]' or '[*]' array segments such as '$1.data.items[0].element.id'.",
        IndexValue: "Use a non-negative integer array index such as '[0]', or '[*]' for every item.",
        ArrayShape: "Inspect the earlier step's response shape (describe_tool gives it); '[n]' and '[*]' apply to arrays only.",
        PropertyShape: "Check the path into the earlier step's response envelope (for example '$1.data.items[*].element.id').",
        MissingProperty: "Use fields of the earlier step's response envelope: data.<toolField>, document or modelVersion.");

    private static BimproxyException StepInvalid(
        int step,
        string toolName,
        string reason,
        string hint,
        params (string Key, string Value)[] extraDetails)
    {
        var details = new List<(string Key, string Value)>(extraDetails.Length + 2)
        {
            ("step", step.ToString(CultureInfo.InvariantCulture)),
        };
        if (toolName.Length > 0)
        {
            details.Add(("tool", toolName));
        }

        details.AddRange(extraDetails);
        string message = toolName.Length > 0
            ? string.Format(CultureInfo.InvariantCulture, "Step {0} ({1}) failed: {2}", step, toolName, reason)
            : string.Format(CultureInfo.InvariantCulture, "Step {0} failed: {1}", step, reason);
        return new BimproxyException(ErrorCodes.InvalidArguments, message, hint, ErrorDetails.Technical(details.ToArray()));
    }

    private sealed record ChainReference(string Raw, int Step, IReadOnlyList<ReferenceSegment> Segments);

    private sealed record ParsedString(string Literal, ChainReference? Reference);
}
