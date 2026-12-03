// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Meta;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Privacy;

namespace BIMproxy.Core.Writes;

/// <summary>
/// Pure validation, <c>$&lt;step&gt;.&lt;path&gt;</c> reference resolution, and error-wrapping logic for
/// <c>execute_batch</c>. Runs without the Revit API so every rule is unit tested directly.
/// </summary>
public static class BatchReferenceResolver
{
    private const int MaxJsonDepth = 32;

    private static readonly HashSet<string> ForbiddenStepProperties = new(StringComparer.Ordinal)
    {
        "documentId",
        "modelVersion",
        "idempotencyKey",
        "dryRun",
        "confirm",
    };

    // Matches either an escaped reference (\$1.created[0].id) or an active reference ($1.created[0].id).
    // Property segments require a leading letter or underscore so currency strings such as "$10.50" are ignored.
    private static readonly Regex EmbeddedReferencePattern = new(
        @"(?<escape>\\)?\$(?<step>[0-9]+)(?<path>(?:\.[A-Za-z_][A-Za-z0-9_]*|\[\d+\])+)",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    // Detects strings that look like an attempted whole-string reference (including malformed ones like "$1.", "$1.created[]", "$1..id")
    // without catching currency amounts such as "$100" or "$10.50".
    private static readonly Regex AttemptedWholeReferencePattern = new(
        @"^\$[0-9]+(?:\.$|\.[A-Za-z_\.]|\[)",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex EscapedWholeReferencePattern = new(
        @"^\\\$(?<step>[0-9]+)(?<path>(?:\.[A-Za-z_][A-Za-z0-9_]*|\[\d+\])+)$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex ValidWholeReferencePattern = new(
        @"^\$(?<step>[0-9]+)(?<path>(?:\.[A-Za-z_][A-Za-z0-9_]*|\[\d+\])+)$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>
    /// Validates the batch structure, operation count (1-100), tool eligibility (Write or Destructive only,
    /// no Read/View/Script tools, no nested <c>execute_batch</c>), forbidden per-step control fields, and
    /// static reference syntax and bounds (<c>1 &lt;= refStep &lt; currentStep</c>).
    /// </summary>
    /// <param name="operations">Requested batch operations.</param>
    /// <param name="resolveDescriptor">Looks up a catalog descriptor by tool name, returning null when unknown.</param>
    /// <returns>The resolved descriptor for each operation, in order.</returns>
    public static IReadOnlyList<ToolDescriptor> ValidateOperations(
        IReadOnlyList<ExecuteBatchOperation>? operations,
        Func<string, ToolDescriptor?> resolveDescriptor)
    {
        if (resolveDescriptor is null)
        {
            throw new ArgumentNullException(nameof(resolveDescriptor));
        }

        if (operations is null || operations.Count < ExecuteBatchTool.MinOperations)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'operations' must contain at least 1 write operation.",
                "Pass 1 to 100 Write or Destructive tool operations in 'operations'.");
        }

        if (operations.Count > ExecuteBatchTool.MaxOperations)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                string.Format(
                    CultureInfo.InvariantCulture,
                    "'operations' accepts at most {0} operations per batch.",
                    ExecuteBatchTool.MaxOperations),
                "Split the changes into batches of at most 100 operations.");
        }

        var descriptors = new List<ToolDescriptor>(operations.Count);
        for (int i = 0; i < operations.Count; i++)
        {
            int step = i + 1;
            ExecuteBatchOperation? operation = operations[i];
            if (operation is null)
            {
                throw StepInvalidArguments(
                    step,
                    string.Empty,
                    "Operation entry must not be null.",
                    "Provide an object with 'tool' and 'arguments' for every step.");
            }

            string toolName = operation.Tool?.Trim() ?? string.Empty;
            if (toolName.Length == 0)
            {
                throw StepInvalidArguments(
                    step,
                    string.Empty,
                    "'tool' must not be empty.",
                    "Specify the name of a Write or Destructive tool from the BIMproxy catalog.");
            }

            if (string.Equals(toolName, ExecuteBatchTool.Name, StringComparison.Ordinal))
            {
                throw StepInvalidArguments(
                    step,
                    toolName,
                    "Nested 'execute_batch' calls are not allowed.",
                    "Flatten all write operations into the top-level 'operations' list.");
            }

            ToolDescriptor? descriptor = resolveDescriptor(toolName);
            if (descriptor is null)
            {
                throw StepInvalidArguments(
                    step,
                    toolName,
                    string.Format(CultureInfo.InvariantCulture, "Unknown tool '{0}'.", toolName),
                    "Use only Write or Destructive tools; any toolset is accepted, see describe_capabilities.");
            }

            if (descriptor.Risk is not (RiskLevel.Write or RiskLevel.Destructive))
            {
                throw StepInvalidArguments(
                    step,
                    toolName,
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "Tool '{0}' has risk '{1}' and cannot be called inside execute_batch.",
                        toolName,
                        descriptor.Risk),
                    "Only Write and Destructive tools are allowed inside execute_batch. Call read or view tools outside the batch.");
            }

            if (operation.Arguments is null)
            {
                throw StepInvalidArguments(
                    step,
                    toolName,
                    "'arguments' must be a JSON object.",
                    "Provide an 'arguments' object for every batch operation.");
            }

            foreach (KeyValuePair<string, JsonElement> pair in operation.Arguments)
            {
                if (ForbiddenStepProperties.Contains(pair.Key) && pair.Value.ValueKind != JsonValueKind.Null)
                {
                    throw StepInvalidArguments(
                        step,
                        toolName,
                        string.Format(
                            CultureInfo.InvariantCulture,
                            "Per-step '{0}' is not allowed inside execute_batch.",
                            pair.Key),
                        "Set 'documentId', 'modelVersion', 'dryRun', 'confirm', and 'idempotencyKey' on execute_batch itself.");
                }

                ValidateReferencesInElement(step, toolName, pair.Value, depth: 1);
            }

            descriptors.Add(descriptor);
        }

        return descriptors;
    }

    /// <summary>
    /// Resolves all <c>$&lt;step&gt;.&lt;path&gt;</c> references anywhere inside <paramref name="rawArguments"/>
    /// against the JSON results of earlier steps (<paramref name="priorStepResults"/>, 0-indexed for steps 1..N-1).
    /// Exact whole-string references preserve the target JSON type; embedded references interpolate primitive values.
    /// </summary>
    /// <param name="currentStep">1-based index of the step being prepared.</param>
    /// <param name="toolName">MCP tool name of the step being prepared.</param>
    /// <param name="rawArguments">Raw step arguments dictionary.</param>
    /// <param name="priorStepResults">Anonymized <c>WriteResult</c> JSON elements of steps <c>1 .. currentStep - 1</c>.</param>
    /// <returns>The resolved JSON arguments object.</returns>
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
                WriteResolvedElement(writer, currentStep, toolName, pair.Value, priorStepResults, depth: 1);
            }

            writer.WriteEndObject();
        }

        using JsonDocument parsed = JsonDocument.Parse(buffer.ToArray());
        return parsed.RootElement.Clone();
    }

    /// <summary>
    /// Wraps a <see cref="BimproxyException"/> thrown by step <paramref name="step"/> so the error message and
    /// technical details identify which step and tool failed while preserving the original error code, hint, and
    /// classified details.
    /// </summary>
    /// <param name="step">1-based step index.</param>
    /// <param name="toolName">MCP tool name of the failing step.</param>
    /// <param name="inner">Original exception thrown by the step.</param>
    /// <returns>A step-annotated <see cref="BimproxyException"/>.</returns>
    public static BimproxyException WrapStepException(int step, string toolName, BimproxyException inner)
    {
        if (inner is null)
        {
            throw new ArgumentNullException(nameof(inner));
        }

        string prefix = string.Format(CultureInfo.InvariantCulture, "Step {0} ({1}) failed: ", step, toolName);
        string message = inner.Message.StartsWith(prefix, StringComparison.Ordinal)
            ? inner.Message
            : prefix + inner.Message;

        var details = new Dictionary<string, ModelText>(StringComparer.Ordinal);
        if (inner.Details is not null)
        {
            foreach (KeyValuePair<string, ModelText> pair in inner.Details)
            {
                details[pair.Key] = pair.Value;
            }
        }

        details["step"] = new ModelText(step.ToString(CultureInfo.InvariantCulture), false, DataClass.Technical);
        details["tool"] = new ModelText(toolName, false, DataClass.Technical);

        return new BimproxyException(inner.Code, message, inner.Hint, details);
    }

    /// <summary>Builds a concise one-line technical summary for the whole batch plan.</summary>
    /// <param name="stepCount">Number of operations in the batch.</param>
    /// <param name="createCount">Summed expected create count.</param>
    /// <param name="modifyCount">Summed expected modify count.</param>
    /// <param name="deleteCount">Summed expected delete count.</param>
    /// <returns>Technical one-line summary (never contains model text).</returns>
    public static string BuildBatchSummary(int stepCount, int createCount, int modifyCount, int deleteCount) =>
        string.Format(
            CultureInfo.InvariantCulture,
            "Execute batch of {0} operation(s) (create {1}, modify {2}, delete {3}).",
            stepCount,
            createCount,
            modifyCount,
            deleteCount);

    private static void ValidateReferencesInElement(int currentStep, string toolName, JsonElement element, int depth)
    {
        if (depth > MaxJsonDepth)
        {
            throw StepInvalidArguments(
                currentStep,
                toolName,
                "Arguments exceed the maximum nesting depth.",
                "Simplify the arguments object to at most 32 nested levels.");
        }

        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (JsonProperty prop in element.EnumerateObject())
                {
                    ValidateReferencesInElement(currentStep, toolName, prop.Value, depth + 1);
                }

                break;

            case JsonValueKind.Array:
                foreach (JsonElement item in element.EnumerateArray())
                {
                    ValidateReferencesInElement(currentStep, toolName, item, depth + 1);
                }

                break;

            case JsonValueKind.String:
                ValidateReferencesInString(currentStep, toolName, element.GetString() ?? string.Empty);
                break;
        }
    }

    private static void ValidateReferencesInString(int currentStep, string toolName, string text)
    {
        if (text.IndexOf('$') < 0)
        {
            return;
        }

        if (EscapedWholeReferencePattern.IsMatch(text))
        {
            return;
        }

        Match wholeMatch = ValidWholeReferencePattern.Match(text);
        if (wholeMatch.Success)
        {
            _ = ParseAndValidateReference(currentStep, toolName, text, wholeMatch.Groups["step"].Value, wholeMatch.Groups["path"].Value);
            return;
        }

        if (AttemptedWholeReferencePattern.IsMatch(text))
        {
            throw StepInvalidArguments(
                currentStep,
                toolName,
                string.Format(CultureInfo.InvariantCulture, "Malformed batch reference '{0}'.", text),
                "Use '$<step>.<path>' with a 1-based earlier step number and property/index segments (for example '$1.created[0].id' or '$1.data.level.element.id').",
                ("reference", text));
        }

        foreach (Match match in EmbeddedReferencePattern.Matches(text))
        {
            if (match.Groups["escape"].Success)
            {
                continue;
            }

            _ = ParseAndValidateReference(currentStep, toolName, match.Value, match.Groups["step"].Value, match.Groups["path"].Value);
        }
    }

    private static void WriteResolvedElement(
        Utf8JsonWriter writer,
        int currentStep,
        string toolName,
        JsonElement element,
        IReadOnlyList<JsonElement> priorStepResults,
        int depth)
    {
        if (depth > MaxJsonDepth)
        {
            throw StepInvalidArguments(
                currentStep,
                toolName,
                "Arguments exceed the maximum nesting depth.",
                "Simplify the arguments object to at most 32 nested levels.");
        }

        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (JsonProperty prop in element.EnumerateObject())
                {
                    writer.WritePropertyName(prop.Name);
                    WriteResolvedElement(writer, currentStep, toolName, prop.Value, priorStepResults, depth + 1);
                }

                writer.WriteEndObject();
                break;

            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (JsonElement item in element.EnumerateArray())
                {
                    WriteResolvedElement(writer, currentStep, toolName, item, priorStepResults, depth + 1);
                }

                writer.WriteEndArray();
                break;

            case JsonValueKind.String:
                WriteResolvedString(writer, currentStep, toolName, element.GetString() ?? string.Empty, priorStepResults);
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
        IReadOnlyList<JsonElement> priorStepResults)
    {
        if (text.IndexOf('$') < 0)
        {
            writer.WriteStringValue(text);
            return;
        }

        Match escapedWhole = EscapedWholeReferencePattern.Match(text);
        if (escapedWhole.Success)
        {
            writer.WriteStringValue("$" + escapedWhole.Groups["step"].Value + escapedWhole.Groups["path"].Value);
            return;
        }

        Match wholeMatch = ValidWholeReferencePattern.Match(text);
        if (wholeMatch.Success)
        {
            ParsedReference parsed = ParseAndValidateReference(
                currentStep,
                toolName,
                text,
                wholeMatch.Groups["step"].Value,
                wholeMatch.Groups["path"].Value);
            JsonElement resolved = EvaluatePath(currentStep, toolName, parsed, priorStepResults);
            resolved.WriteTo(writer);
            return;
        }

        if (AttemptedWholeReferencePattern.IsMatch(text))
        {
            throw StepInvalidArguments(
                currentStep,
                toolName,
                string.Format(CultureInfo.InvariantCulture, "Malformed batch reference '{0}'.", text),
                "Use '$<step>.<path>' with a 1-based earlier step number and property/index segments (for example '$1.created[0].id' or '$1.data.level.element.id').",
                ("reference", text));
        }

        string interpolated = EmbeddedReferencePattern.Replace(text, match =>
        {
            if (match.Groups["escape"].Success)
            {
                return "$" + match.Groups["step"].Value + match.Groups["path"].Value;
            }

            ParsedReference parsed = ParseAndValidateReference(
                currentStep,
                toolName,
                match.Value,
                match.Groups["step"].Value,
                match.Groups["path"].Value);
            JsonElement resolved = EvaluatePath(currentStep, toolName, parsed, priorStepResults);
            return FormatForStringInterpolation(currentStep, toolName, match.Value, resolved);
        });

        writer.WriteStringValue(interpolated);
    }

    private static ParsedReference ParseAndValidateReference(
        int currentStep,
        string toolName,
        string rawReference,
        string stepDigits,
        string rawPath)
    {
        if (!int.TryParse(stepDigits, NumberStyles.None, CultureInfo.InvariantCulture, out int targetStep))
        {
            throw StepInvalidArguments(
                currentStep,
                toolName,
                string.Format(CultureInfo.InvariantCulture, "Invalid step number in reference '{0}'.", rawReference),
                "Use a 1-based earlier step number (for example '$1.created[0].id').",
                ("reference", rawReference));
        }

        if (targetStep == 0)
        {
            throw StepInvalidArguments(
                currentStep,
                toolName,
                string.Format(CultureInfo.InvariantCulture, "Batch step references are 1-based; '{0}' is invalid.", rawReference),
                "Use '$1' for the first operation, '$2' for the second, and so on.",
                ("reference", rawReference));
        }

        if (targetStep >= currentStep)
        {
            string rangeHint = currentStep == 1
                ? "Step 1 cannot reference any earlier step."
                : string.Format(
                    CultureInfo.InvariantCulture,
                    "Step {0} can only reference earlier steps ($1 to ${1}).",
                    currentStep,
                    currentStep - 1);
            throw StepInvalidArguments(
                currentStep,
                toolName,
                string.Format(
                    CultureInfo.InvariantCulture,
                    "Reference '{0}' targets step {1}, which has not executed before step {2}.",
                    rawReference,
                    targetStep,
                    currentStep),
                rangeHint,
                ("reference", rawReference));
        }

        List<PathSegment> segments = ParsePathSegments(currentStep, toolName, rawReference, rawPath);
        return new ParsedReference(rawReference, targetStep, segments);
    }

    private static List<PathSegment> ParsePathSegments(
        int currentStep,
        string toolName,
        string rawReference,
        string rawPath)
    {
        var segments = new List<PathSegment>();
        int pos = 0;
        while (pos < rawPath.Length)
        {
            char c = rawPath[pos];
            if (c == '.')
            {
                pos++;
                int start = pos;
                while (pos < rawPath.Length && rawPath[pos] != '.' && rawPath[pos] != '[')
                {
                    pos++;
                }

                string name = rawPath.Substring(start, pos - start);
                if (name.Length == 0)
                {
                    throw StepInvalidArguments(
                        currentStep,
                        toolName,
                        string.Format(CultureInfo.InvariantCulture, "Empty property name in reference '{0}'.", rawReference),
                        "Use '$<step>.<path>' such as '$1.created[0].id'.",
                        ("reference", rawReference));
                }

                segments.Add(PathSegment.ForProperty(name));
            }
            else if (c == '[')
            {
                int close = rawPath.IndexOf(']', pos + 1);
                if (close < 0)
                {
                    throw StepInvalidArguments(
                        currentStep,
                        toolName,
                        string.Format(CultureInfo.InvariantCulture, "Unclosed array index in reference '{0}'.", rawReference),
                        "Use non-negative integer array indices such as '$1.created[0].id'.",
                        ("reference", rawReference));
                }

                string indexText = rawPath.Substring(pos + 1, close - pos - 1);
                if (!int.TryParse(indexText, NumberStyles.None, CultureInfo.InvariantCulture, out int index))
                {
                    throw StepInvalidArguments(
                        currentStep,
                        toolName,
                        string.Format(CultureInfo.InvariantCulture, "Invalid array index '{0}' in reference '{1}'.", indexText, rawReference),
                        "Use a non-negative integer array index such as '[0]'.",
                        ("reference", rawReference));
                }

                segments.Add(PathSegment.ForIndex(index));
                pos = close + 1;
            }
            else
            {
                throw StepInvalidArguments(
                    currentStep,
                    toolName,
                    string.Format(CultureInfo.InvariantCulture, "Unexpected character in reference '{0}'.", rawReference),
                    "Use '$<step>.<path>' such as '$1.created[0].id'.",
                    ("reference", rawReference));
            }
        }

        return segments;
    }

    private static JsonElement EvaluatePath(
        int currentStep,
        string toolName,
        ParsedReference reference,
        IReadOnlyList<JsonElement> priorStepResults)
    {
        int zeroBasedStep = reference.TargetStep - 1;
        if (zeroBasedStep < 0 || zeroBasedStep >= priorStepResults.Count)
        {
            throw StepInvalidArguments(
                currentStep,
                toolName,
                string.Format(
                    CultureInfo.InvariantCulture,
                    "Reference '{0}' could not be resolved because step {1} has no available result.",
                    reference.RawReference,
                    reference.TargetStep),
                "Reference only earlier steps that have already produced a result.",
                ("reference", reference.RawReference));
        }

        JsonElement current = priorStepResults[zeroBasedStep];
        foreach (PathSegment segment in reference.Segments)
        {
            if (segment.IsIndex)
            {
                if (current.ValueKind != JsonValueKind.Array)
                {
                    throw StepInvalidArguments(
                        currentStep,
                        toolName,
                        string.Format(
                            CultureInfo.InvariantCulture,
                            "Reference '{0}' failed: cannot apply array index [{1}] to a JSON {2}.",
                            reference.RawReference,
                            segment.Index,
                            current.ValueKind),
                        "Inspect the earlier step's result shape (for example '$1.created[0].id' or '$2.data.walls[0].element.id').",
                        ("reference", reference.RawReference));
                }

                int length = current.GetArrayLength();
                if (segment.Index < 0 || segment.Index >= length)
                {
                    throw StepInvalidArguments(
                        currentStep,
                        toolName,
                        string.Format(
                            CultureInfo.InvariantCulture,
                            "Reference '{0}' failed: array index [{1}] is out of range (length {2}).",
                            reference.RawReference,
                            segment.Index,
                            length),
                        "Check how many items the earlier step creates or returns before indexing them.",
                        ("reference", reference.RawReference));
                }

                current = current[segment.Index];
            }
            else
            {
                if (current.ValueKind != JsonValueKind.Object)
                {
                    throw StepInvalidArguments(
                        currentStep,
                        toolName,
                        string.Format(
                            CultureInfo.InvariantCulture,
                            "Reference '{0}' failed: cannot access property '{1}' on a JSON {2}.",
                            reference.RawReference,
                            segment.PropertyName,
                            current.ValueKind),
                        "Check the path into the earlier step's WriteResult (for example '$1.created[0].id' or '$1.data.level.element.id').",
                        ("reference", reference.RawReference));
                }

                if (!current.TryGetProperty(segment.PropertyName!, out JsonElement next))
                {
                    throw StepInvalidArguments(
                        currentStep,
                        toolName,
                        string.Format(
                            CultureInfo.InvariantCulture,
                            "Reference '{0}' failed: property '{1}' does not exist on step {2} result.",
                            reference.RawReference,
                            segment.PropertyName,
                            reference.TargetStep),
                        "Use fields of the earlier step's WriteResult: created, modified, deleted, summary, or data.<toolField>.",
                        ("reference", reference.RawReference));
                }

                current = next;
            }
        }

        return current;
    }

    private static string FormatForStringInterpolation(int currentStep, string toolName, string rawReference, JsonElement value) =>
        value.ValueKind switch
        {
            JsonValueKind.String => value.GetString() ?? string.Empty,
            JsonValueKind.Number => value.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            JsonValueKind.Null => string.Empty,
            _ => throw StepInvalidArguments(
                currentStep,
                toolName,
                string.Format(
                    CultureInfo.InvariantCulture,
                    "Reference '{0}' resolved to a JSON {1}, which cannot be interpolated inside a string.",
                    rawReference,
                    value.ValueKind),
                "Reference a scalar field (such as '.id' or '.name') when embedding inside a string, or pass the reference as the entire value.",
                ("reference", rawReference)),
        };

    private static BimproxyException StepInvalidArguments(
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

        return new BimproxyException(
            ErrorCodes.InvalidArguments,
            message,
            hint,
            ErrorDetails.Technical(details.ToArray()));
    }

    private readonly struct PathSegment
    {
        private PathSegment(string? propertyName, int index, bool isIndex)
        {
            PropertyName = propertyName;
            Index = index;
            IsIndex = isIndex;
        }

        public string? PropertyName { get; }

        public int Index { get; }

        public bool IsIndex { get; }

        public static PathSegment ForProperty(string name) => new(name, -1, isIndex: false);

        public static PathSegment ForIndex(int index) => new(null, index, isIndex: true);
    }

    private sealed record ParsedReference(string RawReference, int TargetStep, IReadOnlyList<PathSegment> Segments);
}
