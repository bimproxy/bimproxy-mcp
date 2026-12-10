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
using BIMproxy.Contracts.Tools.Meta;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Privacy;
using BIMproxy.Core.References;
using BIMproxy.Core.Writes;

namespace BIMproxy.Core.Chains;

/// <summary>What the read prefix of <c>execute_batch</c> gave: the merged envelope of every read step and the optional return result.</summary>
/// <param name="StepEnvelopes">Merged response envelope of each read step, in step order.</param>
/// <param name="StepTools">Tool of each read step, for messages.</param>
/// <param name="Return">Data of the <c>return</c> clause, or null when the read has none.</param>
public sealed record BatchReadRows(IReadOnlyList<JsonElement> StepEnvelopes, IReadOnlyList<string> StepTools, JsonElement? Return);

/// <summary>One operation of the expanded batch, as Revit receives it.</summary>
/// <param name="Tool">Tool of the operation.</param>
/// <param name="Arguments">Arguments without any <c>$read</c>, <c>$item</c> or builder left.</param>
public sealed record ExpandedBatchOperation(string Tool, JsonElement Arguments);

/// <summary>Result of an expansion.</summary>
/// <param name="Operations">The ordinary operations to send, in order.</param>
/// <param name="Rows">The largest number of rows one <c>forEach</c> went over.</param>
public sealed record BatchExpansion(IReadOnlyList<ExpandedBatchOperation> Operations, int Rows);

/// <summary>
/// Builds the ordinary operations of <c>execute_batch</c> from the rows of its read prefix (ADR 0030 phase 2). Pure and
/// deterministic: the server runs the reads, this class only rewrites JSON.
/// </summary>
/// <remarks>
/// <para>Two forms: an array builder <c>{"forEach": "$read…", "item": template}</c> where an argument expects an array, and
/// <c>"forEach"</c> on an operation, repeated once per row. Inside a template or a repeated operation, a whole string
/// <c>$item</c> or <c>$item.&lt;path&gt;</c> becomes the row or a value of it, keeping its JSON type. A whole string
/// <c>$read.&lt;n&gt;.&lt;path&gt;</c> or <c>$read.return[.&lt;path&gt;]</c> becomes the value it reaches (<c>[*]</c> gives an array).</para>
/// <para>Copied values come from anonymized responses. A string holding a mask, or ending with the truncation marker, is
/// refused (it cannot be written back). Every other copied string is escaped for the add-in, which resolves
/// <c>$&lt;n&gt;.&lt;path&gt;</c> in every string of a batch: a value read from the model never acts as a reference.</para>
/// <para>An array longer than the <c>maxItems</c> of its argument splits the operation into consecutive operations, in row
/// order. <c>$&lt;n&gt;</c> references written by the AI are renumbered after expansion; one that targets a split or repeated
/// operation is refused.</para>
/// </remarks>
public static class BatchReadExpander
{
    /// <summary>Name of the member of an array builder (and of an operation) that names the rows.</summary>
    public const string ForEachMember = "forEach";

    /// <summary>Name of the member of an array builder that holds the template of one item.</summary>
    public const string ItemMember = "item";

    private const int MaxJsonDepth = 32;

    private const string ReadHint = "Use $read.<n>.<path> (n: 1-based read step, e.g. $read.1.data.items) or $read.return.<path>.";

    private static readonly Regex ReadReferencePattern = new(
        @"^\$read\.(?:(?<step>[0-9]+)|(?<return>return))(?<path>(?:\.[A-Za-z_][A-Za-z0-9_]*|\[(?:\d+|\*)\])*)$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex AttemptedReadPattern = new(
        @"^\$read(?:$|[.\[])",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex ItemReferencePattern = new(
        @"^\$item(?<path>(?:\.[A-Za-z_][A-Za-z0-9_]*|\[(?:\d+|\*)\])*)$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex AttemptedItemPattern = new(
        @"^\$item(?:$|[.\[])",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    // Same grammar as the add-in (BatchReferenceResolver): an escaped or active reference to an earlier operation.
    private static readonly Regex OperationReferencePattern = new(
        @"(?<escape>\\)?\$(?<step>[0-9]+)(?<path>(?:\.[A-Za-z_][A-Za-z0-9_]*|\[\d+\])+)",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    // A '$' that the add-in would read as the start of a reference: escaped in copied values.
    private static readonly Regex ActiveDollarPattern = new(
        @"\$(?=[0-9]+(?:\.[A-Za-z_]|\[\d+\]))",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>
    /// Refuses, in a batch without read prefix, every form that needs one: <c>forEach</c> on an operation, an array builder,
    /// <c>$read…</c> and <c>$item…</c>. Reads only: a batch without them is left exactly as it is.
    /// </summary>
    /// <param name="operations">Operations as the AI sent them.</param>
    public static void RefuseWithoutRead(IReadOnlyList<ExecuteBatchOperation?>? operations)
    {
        if (operations is null)
        {
            return;
        }

        for (int i = 0; i < operations.Count; i++)
        {
            ExecuteBatchOperation? operation = operations[i];
            if (operation is null)
            {
                continue;
            }

            int step = i + 1;
            string tool = operation.Tool ?? string.Empty;
            if (operation.ForEach is not null)
            {
                throw Invalid(step, tool, "'forEach' needs a read prefix ('read') in the batch.", "Add 'read' with the steps whose rows the operation goes over.");
            }

            if (operation.Arguments is not null)
            {
                foreach (KeyValuePair<string, JsonElement> pair in operation.Arguments)
                {
                    RefuseReadSyntax(step, tool, pair.Value, depth: 1);
                }
            }
        }
    }

    /// <summary>Expands the operations of a batch that has a read prefix.</summary>
    /// <param name="operations">Operations as the AI sent them (already checked by <see cref="BatchReferenceResolver.ValidateOperations"/>).</param>
    /// <param name="read">What the read prefix gave.</param>
    /// <param name="maxItems">
    /// The <c>maxItems</c> of an argument of a tool, from its input schema: tool name, then the path from the arguments object
    /// (property names, <c>[]</c> for the items of an array); null when the schema sets none.
    /// </param>
    /// <returns>The ordinary operations and the number of rows.</returns>
    public static BatchExpansion Expand(
        IReadOnlyList<ExecuteBatchOperation> operations,
        BatchReadRows read,
        Func<string, IReadOnlyList<string>, int?> maxItems)
    {
        if (operations is null)
        {
            throw new ArgumentNullException(nameof(operations));
        }

        if (read is null)
        {
            throw new ArgumentNullException(nameof(read));
        }

        if (maxItems is null)
        {
            throw new ArgumentNullException(nameof(maxItems));
        }

        int rows = 0;
        var expanded = new List<List<ExpandedBatchOperation>>(operations.Count);
        for (int i = 0; i < operations.Count; i++)
        {
            int step = i + 1;
            ExecuteBatchOperation operation = operations[i];
            string tool = operation.Tool.Trim();
            var context = new Context(step, tool, read);
            var copies = new List<ExpandedBatchOperation>();
            if (operation.ForEach is not null)
            {
                List<JsonElement> source = context.Rows(operation.ForEach);
                rows = Math.Max(rows, source.Count);
                foreach (JsonElement row in source)
                {
                    var splits = new List<Split>();
                    JsonElement arguments = Build(context, operation.Arguments, row, inRowContext: true, splits);
                    copies.Add(new ExpandedBatchOperation(tool, arguments));
                }
            }
            else
            {
                var splits = new List<Split>();
                JsonElement arguments = Build(context, operation.Arguments, row: null, inRowContext: false, splits);
                rows = Math.Max(rows, context.RowsSeen);
                copies.AddRange(SplitToMaximum(context, arguments, splits, maxItems));
            }

            expanded.Add(copies);
        }

        var result = new List<ExpandedBatchOperation>();
        var firstStep = new int[operations.Count];
        for (int i = 0; i < expanded.Count; i++)
        {
            firstStep[i] = result.Count + 1;
            result.AddRange(expanded[i]);
        }

        if (result.Count < ExecuteBatchTool.MinOperations || result.Count > ExecuteBatchTool.MaxOperations)
        {
            throw new BimproxyException(
                ErrorCodes.LimitExceeded,
                string.Format(
                    CultureInfo.InvariantCulture,
                    "The read gave {0} row(s), which expand into {1} operation(s); a batch holds {2} to {3}. Nothing was changed.",
                    rows,
                    result.Count,
                    ExecuteBatchTool.MinOperations,
                    ExecuteBatchTool.MaxOperations),
                "Narrow the read (filters, category, level), use an array builder ({forEach, item}) instead of forEach on the operation, or split the request into several batches.",
                ErrorDetails.Technical(
                    ("rows", rows.ToString(CultureInfo.InvariantCulture)),
                    ("operations", result.Count.ToString(CultureInfo.InvariantCulture))));
        }

        var renumbered = new List<ExpandedBatchOperation>(result.Count);
        for (int i = 0; i < expanded.Count; i++)
        {
            foreach (ExpandedBatchOperation operation in expanded[i])
            {
                renumbered.Add(operation with { Arguments = Renumber(i + 1, operation.Tool, operation.Arguments, expanded, firstStep) });
            }
        }

        return new BatchExpansion(renumbered, rows);
    }

    /// <summary>
    /// Escapes a string copied from a read row for the add-in: every <c>$</c> that starts a <c>$&lt;n&gt;.&lt;path&gt;</c>
    /// reference gets a backslash, which the add-in removes. Returns null when the add-in would not give back the same text.
    /// </summary>
    /// <param name="text">Copied text.</param>
    /// <returns>The escaped text, or null when it cannot be written back unchanged.</returns>
    public static string? EscapeForBatch(string text)
    {
        if (text is null)
        {
            throw new ArgumentNullException(nameof(text));
        }

        if (text.IndexOf('$') < 0)
        {
            return text;
        }

        string escaped = ActiveDollarPattern.Replace(text, "\\$");
        try
        {
            using var buffer = new MemoryStream();
            using (var writer = new Utf8JsonWriter(buffer))
            {
                writer.WriteStringValue(escaped);
            }

            using JsonDocument value = JsonDocument.Parse(buffer.ToArray());
            JsonElement resolved = BatchReferenceResolver.ResolveArguments(
                1,
                "copy",
                new Dictionary<string, JsonElement>(StringComparer.Ordinal) { ["v"] = value.RootElement.Clone() },
                []);
            return string.Equals(resolved.GetProperty("v").GetString(), text, StringComparison.Ordinal) ? escaped : null;
        }
        catch (BimproxyException)
        {
            return null;
        }
    }

    private static void RefuseReadSyntax(int step, string tool, JsonElement element, int depth)
    {
        if (depth > MaxJsonDepth)
        {
            return;
        }

        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                if (IsBuilder(element))
                {
                    throw Invalid(step, tool, "An array builder ({forEach, item}) needs a read prefix ('read') in the batch.", "Add 'read' with the steps whose rows the builder goes over.");
                }

                foreach (JsonProperty property in element.EnumerateObject())
                {
                    RefuseReadSyntax(step, tool, property.Value, depth + 1);
                }

                break;

            case JsonValueKind.Array:
                foreach (JsonElement item in element.EnumerateArray())
                {
                    RefuseReadSyntax(step, tool, item, depth + 1);
                }

                break;

            case JsonValueKind.String:
                string text = element.GetString() ?? string.Empty;
                if (AttemptedReadPattern.IsMatch(text))
                {
                    throw Invalid(step, tool, string.Format(CultureInfo.InvariantCulture, "Reference '{0}' needs a read prefix ('read') in the batch.", text), "Add 'read' with the steps it refers to.");
                }

                if (AttemptedItemPattern.IsMatch(text))
                {
                    throw Invalid(step, tool, string.Format(CultureInfo.InvariantCulture, "'{0}' is only valid inside a forEach.", text), "Use $item inside the 'item' of {forEach, item}, or in an operation that has 'forEach'.");
                }

                break;
        }
    }

    private static bool IsBuilder(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        int count = 0;
        bool forEach = false;
        bool item = false;
        foreach (JsonProperty property in element.EnumerateObject())
        {
            count++;
            forEach |= string.Equals(property.Name, ForEachMember, StringComparison.Ordinal);
            item |= string.Equals(property.Name, ItemMember, StringComparison.Ordinal);
        }

        return count == 2 && forEach && item;
    }

    private static JsonElement Build(
        Context context,
        IReadOnlyDictionary<string, JsonElement> arguments,
        JsonElement? row,
        bool inRowContext,
        List<Split> splits)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            var path = new List<object>();
            foreach (KeyValuePair<string, JsonElement> pair in arguments)
            {
                writer.WritePropertyName(pair.Key);
                path.Add(pair.Key);
                Write(context, writer, pair.Value, row, inRowContext, path, splits, depth: 1);
                path.RemoveAt(path.Count - 1);
            }

            writer.WriteEndObject();
        }

        using JsonDocument parsed = JsonDocument.Parse(buffer.ToArray());
        return parsed.RootElement.Clone();
    }

    private static void Write(
        Context context,
        Utf8JsonWriter writer,
        JsonElement element,
        JsonElement? row,
        bool inRowContext,
        List<object> path,
        List<Split>? splits,
        int depth)
    {
        if (depth > MaxJsonDepth)
        {
            throw context.Invalid("Arguments exceed the maximum nesting depth.", "Simplify the arguments object to at most 32 nested levels.");
        }

        switch (element.ValueKind)
        {
            case JsonValueKind.Object when IsBuilder(element):
                WriteBuilder(context, writer, element, inRowContext, path, splits, depth);
                break;

            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (JsonProperty property in element.EnumerateObject())
                {
                    writer.WritePropertyName(property.Name);
                    path.Add(property.Name);
                    Write(context, writer, property.Value, row, inRowContext, path, splits, depth + 1);
                    path.RemoveAt(path.Count - 1);
                }

                writer.WriteEndObject();
                break;

            case JsonValueKind.Array:
                writer.WriteStartArray();
                int index = 0;
                foreach (JsonElement item in element.EnumerateArray())
                {
                    path.Add(index++);
                    Write(context, writer, item, row, inRowContext, path, splits, depth + 1);
                    path.RemoveAt(path.Count - 1);
                }

                writer.WriteEndArray();
                break;

            case JsonValueKind.String:
                WriteString(context, writer, element.GetString() ?? string.Empty, row, inRowContext, path, splits);
                break;

            default:
                element.WriteTo(writer);
                break;
        }
    }

    private static void WriteBuilder(
        Context context,
        Utf8JsonWriter writer,
        JsonElement builder,
        bool inRowContext,
        List<object> path,
        List<Split>? splits,
        int depth)
    {
        if (inRowContext || splits is null)
        {
            throw context.Invalid(
                "An array builder ({forEach, item}) cannot be nested in another forEach.",
                "Use one forEach per operation: either 'forEach' on the operation, or one {forEach, item} per array argument.");
        }

        JsonElement forEach = builder.GetProperty(ForEachMember);
        if (forEach.ValueKind != JsonValueKind.String)
        {
            throw context.Invalid("'forEach' must be a $read reference to an array.", ReadHint);
        }

        List<JsonElement> rows = context.Rows(forEach.GetString() ?? string.Empty);
        JsonElement template = builder.GetProperty(ItemMember);
        writer.WriteStartArray();
        foreach (JsonElement row in rows)
        {
            Write(context, writer, template, row, inRowContext: true, path, splits: null, depth + 1);
        }

        writer.WriteEndArray();
        splits.Add(new Split([.. path], rows.Count));
    }

    private static void WriteString(
        Context context,
        Utf8JsonWriter writer,
        string text,
        JsonElement? row,
        bool inRowContext,
        List<object> path,
        List<Split>? splits)
    {
        if (text.Length == 0 || text[0] != '$')
        {
            writer.WriteStringValue(text);
            return;
        }

        Match item = ItemReferencePattern.Match(text);
        if (item.Success || AttemptedItemPattern.IsMatch(text))
        {
            if (!inRowContext || row is null)
            {
                throw context.Invalid(
                    string.Format(CultureInfo.InvariantCulture, "'{0}' is only valid inside a forEach.", text),
                    "Use $item inside the 'item' of {forEach, item}, or in an operation that has 'forEach'.");
            }

            if (!item.Success)
            {
                throw context.Invalid(string.Format(CultureInfo.InvariantCulture, "Malformed reference '{0}'.", text), "Use $item or $item.<path>, e.g. $item.element.id.");
            }

            List<ReferenceSegment> segments = ReferencePath.Parse(text, item.Groups["path"].Value, allowWildcard: true, context.Errors("$item"));
            WriteEvaluated(context, writer, text, 0, segments, row.Value, path, splits: null);
            return;
        }

        Match read = ReadReferencePattern.Match(text);
        if (read.Success)
        {
            (JsonElement root, int step) = context.Root(text, read);
            List<ReferenceSegment> segments = ReferencePath.Parse(text, read.Groups["path"].Value, allowWildcard: true, context.Errors("$read"));
            WriteEvaluated(context, writer, text, step, segments, root, path, splits);
            return;
        }

        if (AttemptedReadPattern.IsMatch(text))
        {
            throw context.Invalid(string.Format(CultureInfo.InvariantCulture, "Malformed reference '{0}'.", text), ReadHint);
        }

        writer.WriteStringValue(text);
    }

    private static void WriteEvaluated(
        Context context,
        Utf8JsonWriter writer,
        string reference,
        int step,
        List<ReferenceSegment> segments,
        JsonElement root,
        List<object> path,
        List<Split>? splits)
    {
        ReferenceErrors errors = context.Errors(reference);
        if (!ReferencePath.HasWildcard(segments))
        {
            context.Copy(writer, ReferencePath.EvaluateSingle(reference, step, segments, root, errors), depth: 0);
            return;
        }

        List<JsonElement> values = ReferencePath.EvaluateAll(reference, step, segments, root, BimproxyLimits.MaxChainItemsPerStep, errors);
        writer.WriteStartArray();
        foreach (JsonElement value in values)
        {
            context.Copy(writer, value, depth: 0);
        }

        writer.WriteEndArray();
        splits?.Add(new Split([.. path], values.Count));
    }

    private static List<ExpandedBatchOperation> SplitToMaximum(
        Context context,
        JsonElement arguments,
        List<Split> splits,
        Func<string, IReadOnlyList<string>, int?> maxItems)
    {
        Split? over = null;
        int maximum = 0;
        foreach (Split split in splits)
        {
            if (maxItems(context.Tool, SchemaPath(split.Path)) is int max && max >= 1 && split.Count > max)
            {
                if (over is not null)
                {
                    throw context.Invalid(
                        "More than one array of this operation is longer than its argument accepts; only one can be split.",
                        "Narrow the read, or build the other arrays in separate operations.");
                }

                over = split;
                maximum = max;
            }
        }

        if (over is null)
        {
            return [new ExpandedBatchOperation(context.Tool, arguments)];
        }

        JsonElement array = At(arguments, over.Path);
        var copies = new List<ExpandedBatchOperation>();
        for (int start = 0; start < over.Count; start += maximum)
        {
            int count = Math.Min(maximum, over.Count - start);
            copies.Add(new ExpandedBatchOperation(context.Tool, ReplaceAt(arguments, over.Path, 0, writer =>
            {
                writer.WriteStartArray();
                for (int i = start; i < start + count; i++)
                {
                    array[i].WriteTo(writer);
                }

                writer.WriteEndArray();
            })));
        }

        return copies;
    }

    private static List<string> SchemaPath(IReadOnlyList<object> path)
    {
        var names = new List<string>(path.Count);
        foreach (object segment in path)
        {
            names.Add(segment as string ?? "[]");
        }

        return names;
    }

    private static JsonElement At(JsonElement root, IReadOnlyList<object> path)
    {
        JsonElement current = root;
        foreach (object segment in path)
        {
            current = segment is string name ? current.GetProperty(name) : current[(int)segment];
        }

        return current;
    }

    private static JsonElement ReplaceAt(JsonElement root, IReadOnlyList<object> path, int position, Action<Utf8JsonWriter> replacement)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            WriteReplaced(writer, root, path, position, replacement);
        }

        using JsonDocument parsed = JsonDocument.Parse(buffer.ToArray());
        return parsed.RootElement.Clone();
    }

    private static void WriteReplaced(Utf8JsonWriter writer, JsonElement current, IReadOnlyList<object> path, int position, Action<Utf8JsonWriter> replacement)
    {
        if (position == path.Count)
        {
            replacement(writer);
            return;
        }

        object segment = path[position];
        if (current.ValueKind == JsonValueKind.Object)
        {
            writer.WriteStartObject();
            foreach (JsonProperty property in current.EnumerateObject())
            {
                writer.WritePropertyName(property.Name);
                if (segment is string name && string.Equals(name, property.Name, StringComparison.Ordinal))
                {
                    WriteReplaced(writer, property.Value, path, position + 1, replacement);
                }
                else
                {
                    property.Value.WriteTo(writer);
                }
            }

            writer.WriteEndObject();
            return;
        }

        writer.WriteStartArray();
        int index = 0;
        foreach (JsonElement item in current.EnumerateArray())
        {
            if (segment is int wanted && wanted == index)
            {
                WriteReplaced(writer, item, path, position + 1, replacement);
            }
            else
            {
                item.WriteTo(writer);
            }

            index++;
        }

        writer.WriteEndArray();
    }

    private static JsonElement Renumber(int originalStep, string tool, JsonElement arguments, List<List<ExpandedBatchOperation>> expanded, int[] firstStep)
    {
        if (arguments.GetRawText().IndexOf('$') < 0)
        {
            return arguments;
        }

        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            WriteRenumbered(writer, arguments, originalStep, tool, expanded, firstStep);
        }

        using JsonDocument parsed = JsonDocument.Parse(buffer.ToArray());
        return parsed.RootElement.Clone();
    }

    private static void WriteRenumbered(Utf8JsonWriter writer, JsonElement element, int originalStep, string tool, List<List<ExpandedBatchOperation>> expanded, int[] firstStep)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (JsonProperty property in element.EnumerateObject())
                {
                    writer.WritePropertyName(property.Name);
                    WriteRenumbered(writer, property.Value, originalStep, tool, expanded, firstStep);
                }

                writer.WriteEndObject();
                break;

            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (JsonElement item in element.EnumerateArray())
                {
                    WriteRenumbered(writer, item, originalStep, tool, expanded, firstStep);
                }

                writer.WriteEndArray();
                break;

            case JsonValueKind.String:
                string text = element.GetString() ?? string.Empty;
                writer.WriteStringValue(text.IndexOf('$') < 0 ? text : OperationReferencePattern.Replace(text, match =>
                {
                    if (match.Groups["escape"].Success
                        || !int.TryParse(match.Groups["step"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int target)
                        || target < 1
                        || target >= originalStep)
                    {
                        // Escaped text, or a reference the add-in refuses as today (checked before the expansion).
                        return match.Value;
                    }

                    if (expanded[target - 1].Count != 1)
                    {
                        throw Invalid(
                            originalStep,
                            tool,
                            string.Format(
                                CultureInfo.InvariantCulture,
                                "Reference '{0}' targets operation {1}, which the read expanded into {2} operations; its result is no longer one step.",
                                match.Value,
                                target,
                                expanded[target - 1].Count),
                            "Refer only to operations that run once (no forEach, no array split), or read the model again after the batch.");
                    }

                    return "$" + firstStep[target - 1].ToString(CultureInfo.InvariantCulture) + match.Groups["path"].Value;
                }));
                break;

            default:
                element.WriteTo(writer);
                break;
        }
    }

    private static BimproxyException Invalid(int step, string tool, string reason, string hint, params (string Key, string Value)[] extra)
    {
        var details = new List<(string Key, string Value)>(extra.Length + 2)
        {
            ("step", step.ToString(CultureInfo.InvariantCulture)),
        };
        if (tool.Length > 0)
        {
            details.Add(("tool", tool));
        }

        details.AddRange(extra);
        string message = tool.Length > 0
            ? string.Format(CultureInfo.InvariantCulture, "Operation {0} ({1}) failed: {2}", step, tool, reason)
            : string.Format(CultureInfo.InvariantCulture, "Operation {0} failed: {1}", step, reason);
        return new BimproxyException(ErrorCodes.InvalidArguments, message, hint, ErrorDetails.Technical(details.ToArray()));
    }

    /// <summary>An array of the arguments built from rows: where it is and how long.</summary>
    private sealed record Split(IReadOnlyList<object> Path, int Count);

    /// <summary>The operation being expanded: its number and tool, the read, and the copy rules.</summary>
    private sealed class Context
    {
        private readonly BatchReadRows _read;

        public Context(int step, string tool, BatchReadRows read)
        {
            Step = step;
            Tool = tool;
            _read = read;
        }

        public int Step { get; }

        public string Tool { get; }

        public int RowsSeen { get; private set; }

        public BimproxyException Invalid(string reason, string hint, params (string Key, string Value)[] extra) =>
            BatchReadExpander.Invalid(Step, Tool, reason, hint, extra);

        public ReferenceErrors Errors(string reference) => new(
            (reason, hint, raw) => Invalid(reason, hint, ("reference", raw)),
            Syntax: ReadHint,
            IndexSyntax: "Use '[n]' or '[*]' array segments.",
            IndexValue: "Use a non-negative integer array index such as '[0]', or '[*]' for every item.",
            ArrayShape: "'[n]' and '[*]' apply to arrays only; describe_tool gives the response shape.",
            PropertyShape: "Check the path into the read step's response envelope (for example $read.1.data.items).",
            MissingProperty: reference == "$item"
                ? "Use fields of one row (for example $item.element.id); describe_tool (outputSchema: true) gives the shape."
                : "Use fields of the read step's response envelope: data.<toolField>.");

        /// <summary>The root a <c>$read</c> reference starts from, and its step number for messages (0 for return).</summary>
        public (JsonElement Root, int Step) Root(string reference, Match match)
        {
            if (match.Groups["return"].Success)
            {
                return _read.Return is { } data
                    ? (data, 0)
                    : throw Invalid(string.Format(CultureInfo.InvariantCulture, "Reference '{0}' needs a 'return' clause in 'read'.", reference), ReadHint, ("reference", reference));
            }

            if (!int.TryParse(match.Groups["step"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int step)
                || step < 1
                || step > _read.StepEnvelopes.Count)
            {
                throw Invalid(
                    string.Format(CultureInfo.InvariantCulture, "Reference '{0}' targets a read step that does not exist (the read has {1}).", reference, _read.StepEnvelopes.Count),
                    ReadHint,
                    ("reference", reference));
            }

            return (_read.StepEnvelopes[step - 1], step);
        }

        /// <summary>The rows of a <c>forEach</c>: the items of the array it reaches (or every value of a <c>[*]</c> path).</summary>
        public List<JsonElement> Rows(string reference)
        {
            Match match = ReadReferencePattern.Match(reference);
            if (!match.Success)
            {
                throw Invalid(
                    string.Format(CultureInfo.InvariantCulture, "'forEach' must be a $read reference to an array, not '{0}'.", reference),
                    ReadHint,
                    ("reference", reference));
            }

            (JsonElement root, int step) = Root(reference, match);
            ReferenceErrors errors = Errors(reference);
            List<ReferenceSegment> segments = ReferencePath.Parse(reference, match.Groups["path"].Value, allowWildcard: true, errors);
            List<JsonElement> rows;
            if (ReferencePath.HasWildcard(segments))
            {
                rows = ReferencePath.EvaluateAll(reference, step, segments, root, BimproxyLimits.MaxChainItemsPerStep, errors);
            }
            else
            {
                JsonElement array = ReferencePath.EvaluateSingle(reference, step, segments, root, errors);
                if (array.ValueKind != JsonValueKind.Array)
                {
                    throw Invalid(
                        string.Format(CultureInfo.InvariantCulture, "'forEach' reference '{0}' reaches a JSON {1}, not an array.", reference, array.ValueKind),
                        "Point forEach at an array of rows, for example $read.1.data.items.",
                        ("reference", reference));
                }

                rows = [.. array.EnumerateArray()];
            }

            if (rows.Count == 0)
            {
                string source = step == 0
                    ? "the return clause of the read"
                    : string.Format(CultureInfo.InvariantCulture, "read step {0} ({1})", step, _read.StepTools.Count >= step ? _read.StepTools[step - 1] : "?");
                throw new BimproxyException(
                    ErrorCodes.ChainNoRows,
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "Operation {0} ({1}): '{2}' gave no row: {3} found nothing. Nothing was changed.",
                        Step,
                        Tool,
                        reference,
                        source),
                    "Check the filters of the read (parameter, value, category): it may not select what you expect. Run the read alone (read_chain) to see what it finds.",
                    ErrorDetails.Technical(
                        ("step", Step.ToString(CultureInfo.InvariantCulture)),
                        ("tool", Tool),
                        ("readStep", step.ToString(CultureInfo.InvariantCulture)),
                        ("reference", reference)));
            }

            RowsSeen = Math.Max(RowsSeen, rows.Count);
            return rows;
        }

        /// <summary>Copies a value read from the model: masks and truncated texts refused, references escaped.</summary>
        public void Copy(Utf8JsonWriter writer, JsonElement value, int depth)
        {
            if (depth > MaxJsonDepth)
            {
                throw Invalid("A copied value is nested too deeply.", "Copy a field of the row (for example $item.element.id) instead of a whole object.");
            }

            switch (value.ValueKind)
            {
                case JsonValueKind.Object:
                    writer.WriteStartObject();
                    foreach (JsonProperty property in value.EnumerateObject())
                    {
                        writer.WritePropertyName(property.Name);
                        Copy(writer, property.Value, depth + 1);
                    }

                    writer.WriteEndObject();
                    break;

                case JsonValueKind.Array:
                    writer.WriteStartArray();
                    foreach (JsonElement item in value.EnumerateArray())
                    {
                        Copy(writer, item, depth + 1);
                    }

                    writer.WriteEndArray();
                    break;

                case JsonValueKind.String:
                    writer.WriteStringValue(CheckCopiedText(value.GetString() ?? string.Empty));
                    break;

                default:
                    value.WriteTo(writer);
                    break;
            }
        }

        private string CheckCopiedText(string text)
        {
            if (text.IndexOf(Aliases.MaskPrefix, StringComparison.Ordinal) >= 0)
            {
                throw Invalid(
                    "A value copied from the read is masked by anonymization: a masked text cannot be written back.",
                    "Copy ids or technical values only, or lower the anonymization level in the BIMproxy settings if the user agrees.");
            }

            if (text.EndsWith(ModelText.TruncationMarker, StringComparison.Ordinal))
            {
                throw Invalid(
                    "A value copied from the read was truncated: a cut text must not replace the full one.",
                    "Copy ids or short technical values only.");
            }

            return EscapeForBatch(text) ?? throw Invalid(
                "A value copied from the read looks like a batch reference and cannot be written back unchanged.",
                "Copy ids or technical values only.");
        }
    }
}
