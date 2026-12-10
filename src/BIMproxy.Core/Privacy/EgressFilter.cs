// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Core.Chains;
using BIMproxy.Core.Errors;

namespace BIMproxy.Core.Privacy;

/// <summary>
/// The only place that builds content sent to the AI (ADR 0016).
/// Model text can only be serialized here.
/// Fails closed: anything not classified or not scanned is masked.
/// </summary>
public sealed class EgressFilter
{
    // Drive-letter and UNC paths, up to the next whitespace or quote.
    private static readonly System.Text.RegularExpressions.Regex LocalPathPattern = new(
        @"(?:\b[A-Za-z]:[\\/]|\\\\[^\s\\/""'<>|]+[\\/])[^\s""'<>|]*",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant | System.Text.RegularExpressions.RegexOptions.Compiled);

    private readonly AliasTable _aliases;
    private readonly HashSet<string>? _revealedAliases;

    // Texts whose personal-data scan timed out: masked whatever their class (fail-closed).
    private readonly HashSet<string> _unscanned = new(StringComparer.Ordinal);

    /// <summary>Initializes a new instance.</summary>
    public EgressFilter(PrivacyLevel level, AliasTable aliases)
        : this(level, aliases, revealedAliases: null)
    {
    }

    /// <summary>Initializes a new instance with optional one-shot revealed aliases for this single response.</summary>
    public EgressFilter(PrivacyLevel level, AliasTable aliases, IEnumerable<string>? revealedAliases)
    {
        Level = level;
        _aliases = aliases ?? throw new ArgumentNullException(nameof(aliases));
        if (revealedAliases is not null)
        {
            var set = new HashSet<string>(StringComparer.Ordinal);
            foreach (string alias in revealedAliases)
            {
                if (OneShotRevealStore.IsValidAlias(alias))
                {
                    _ = set.Add(alias);
                }
            }

            if (set.Count > 0)
            {
                _revealedAliases = set;
            }
        }
    }

    /// <summary>Returns a filter sharing this instance's privacy level and alias table with the specified one-shot reveals.</summary>
    /// <param name="revealedAliases">Aliases authorized in clear for this single response, or null/empty</param>
    /// <returns>This instance when no aliases are revealed</returns>
    public EgressFilter WithRevealedAliases(IEnumerable<string>? revealedAliases)
    {
        if (revealedAliases is null)
        {
            return this;
        }

        var filter = new EgressFilter(Level, _aliases, revealedAliases);
        return filter._revealedAliases is null ? this : filter;
    }

    /// <summary>Gets the active privacy level.</summary>
    public PrivacyLevel Level { get; }

    internal AliasTable AliasTable => _aliases;

    private int _tripwireCatches;

    // Tripwire runs only at Protected/Strict with a populated table; evaluated after pass 1, which fills it.
    private bool TripwireActive => Level != PrivacyLevel.Open && _aliases.Count > 0;

    /// <summary>Gets the number of strings the egress tripwire repaired through this instance.</summary>
    internal int TripwireCatches => Volatile.Read(ref _tripwireCatches);

    /// <summary>Test seam: invoked at the start of every tripwire scan, to prove the tripwire fails closed.</summary>
    internal Action? TripwireFault { get; set; }

    /// <summary>Sets the logger that records the catches of the egress tripwire (local log only; never the value).</summary>
    /// <param name="logger">The logger, or null to silence it</param>
    public static void UseTripwireLogger(Microsoft.Extensions.Logging.ILogger? logger) => EgressTripwire.UseLogger(logger);

    /// <summary>Returns the alias of a sensitive value (creating it if needed), whatever the privacy level.</summary>
    public string AliasOf(string value, string category) =>
        string.IsNullOrWhiteSpace(value) ? string.Empty : _aliases.GetOrAdd(value, category);

    /// <summary>Returns the real value behind an alias of this project (local display only, never sent to the AI).</summary>
    public bool TryResolveAlias(string alias, out string value) => _aliases.TryResolve(alias, out value);

    /// <summary>Gets the level name sent in every response envelope.</summary>
    public string LevelName => Level switch
    {
        PrivacyLevel.Strict => "strict",
        PrivacyLevel.Open => "open",
        _ => "protected",
    };

    /// <summary>
    /// Filters a technical string coming from Revit (for example a Revit failure or warning description that may
    /// embed an element or family name) using <see cref="DataClass.Technical"/> anonymization rules.
    /// </summary>
    public string FilterTechnicalText(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var modelText = new ModelText(text, false, DataClass.Technical);
        Collect(modelText);
        return Render(modelText);
    }

    /// <summary>
    /// Anonymizes texts that BIMproxy writes to a file for the user (the <c>elements-data</c> export), exactly as it
    /// would anonymize them in a response: same two passes (every sensitive value of the batch is registered first,
    /// so it is replaced everywhere), same aliases and masks, fail-closed.
    /// </summary>
    public IReadOnlyList<string> RenderForFile(IReadOnlyList<ModelText> texts, CancellationToken cancellationToken = default)
    {
        if (texts is null)
        {
            throw new ArgumentNullException(nameof(texts));
        }

        var distinct = new Dictionary<(string Value, DataClass Class, string? Category), ModelText>();
        foreach (ModelText text in texts)
        {
            (string, DataClass, string?) key = (text.Value, text.Class, text.AliasCategory);
            if (!distinct.ContainsKey(key))
            {
                distinct[key] = text;
            }
        }

        foreach (ModelText text in distinct.Values)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Collect(text);
        }

        var rendered = new Dictionary<(string Value, DataClass Class, string? Category), string>();
        foreach (KeyValuePair<(string Value, DataClass Class, string? Category), ModelText> pair in distinct)
        {
            cancellationToken.ThrowIfCancellationRequested();
            rendered[pair.Key] = RenderUnlimited(pair.Value);
        }

        var result = new string[texts.Count];
        for (int i = 0; i < texts.Count; i++)
        {
            result[i] = rendered[(texts[i].Value, texts[i].Class, texts[i].AliasCategory)];
        }

        return result;
    }

    /// <summary>
    /// Filters a string that a script returned or logged, as <see cref="DataClass.FreeText"/>: known sensitive values
    /// are replaced inline, detectors run, and at the Strict level the whole string is masked.
    /// </summary>
    public string FilterFreeText(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        // Local paths first: a path in a script result never reaches the AI.
        string withoutPaths = Level == PrivacyLevel.Open ? text : MaskLocalPaths(text);
        var modelText = new ModelText(withoutPaths, false, DataClass.FreeText);
        Collect(modelText);
        return Render(modelText);
    }

    /// <summary>Masks the local file paths of a text (<c>[MASKED:FilePath:n]</c>), for exception messages of scripts.</summary>
    public static string MaskLocalPaths(string text) =>
        string.IsNullOrEmpty(text) ? string.Empty : LocalPathPattern.Replace(text, m => Mask(new ModelText(m.Value, false, DataClass.FilePath)));

    /// <summary>Creates the filter of the MCP server process.</summary>
    public static EgressFilter ForServer() => new(PrivacyLevel.Strict, new AliasTable());

    /// <summary>Builds the MCP result of a successful tool call.</summary>
    public ToolCallResult Success<T>(ToolResponse<T> response, JsonTypeInfo<ToolResponse<T>> typeInfo)
    {
        if (response is null)
        {
            throw new ArgumentNullException(nameof(response));
        }

        ToolResponse<T> stamped = response with { Privacy = LevelName };

        // Pass 1 registers the sensitive values of the whole response so pass 2 propagates them to every field.
        using (ModelTextEgress.Enter(new Collector(this)))
        {
            _ = JsonSerializer.Serialize(stamped, typeInfo);
        }

        string json;
        var renderer = new Renderer(this, TripwireActive);
        using (ModelTextEgress.Enter(renderer))
        {
            json = JsonSerializer.Serialize(stamped, typeInfo);
        }

        if (!TryApplyTripwire(json, renderer.Outputs, () => EgressTripwire.CollectSchemaNames(typeInfo), out json))
        {
            return TripwireFailureResult();
        }

        return new ToolCallResult([ContentBlock.FromText(json)], IsError: false);
    }

    /// <summary>
    /// The derived-result entry (ADR 0030 §3): builds the MCP result of <c>read_chain</c> from values the add-in has
    /// already anonymized.
    /// </summary>
    public ToolCallResult ChainResult(ChainDerivedResponse response)
    {
        if (response is null)
        {
            throw new ArgumentNullException(nameof(response));
        }

        string privacy = response.Privacy switch
        {
            "open" => "open",
            "protected" => "protected",
            _ => "strict",
        };
        var guard = new ChainEgressGuard(
            response.SourceEnvelopes,
            response.ReturnClause,
            strict: string.Equals(privacy, "strict", StringComparison.Ordinal),
            (value, dataClass) => Mask(new ModelText(value, false, dataClass)),
            value => Level == PrivacyLevel.Open || value.Length == 0 ? value : SensitiveTermReplacer.Replace(value, _aliases, _revealedAliases));
        var untrusted = new List<string>(response.Result.ModelFields.Count);
        var fields = new List<Contracts.Tools.ModelField>(response.Result.ModelFields.Count);
        foreach (Contracts.Tools.ModelField field in response.Result.ModelFields)
        {
            string path = "data." + field.Path;
            if (!untrusted.Contains(path))
            {
                untrusted.Add(path);
            }

            fields.Add(new Contracts.Tools.ModelField(path, field.Class));
        }

        if (response.Document is { ValueKind: JsonValueKind.Object })
        {
            // Document title is an alias of the file name, as everywhere.
            untrusted.Add("document.title");
        }

        var classes = new ChainFieldClasses(fields);
        using var buffer = new System.IO.MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WritePropertyName("data");
            guard.Write(writer, response.Result.Data, ["data"], classes);
            if (response.Document is { ValueKind: JsonValueKind.Object } document)
            {
                writer.WritePropertyName("document");
                guard.Write(writer, document, ["document"], classes: null);
            }

            if (!string.IsNullOrEmpty(response.ModelVersion))
            {
                writer.WriteString("modelVersion", guard.CheckString(response.ModelVersion!));
            }

            if (response.Units is { ValueKind: JsonValueKind.Object } units)
            {
                writer.WritePropertyName("units");
                guard.Write(writer, units, ["units"], classes: null);
            }

            writer.WriteStartArray("untrustedFields");
            foreach (string path in untrusted)
            {
                writer.WriteStringValue(path);
            }

            writer.WriteEndArray();
            writer.WriteStartArray("warnings");
            foreach (JsonElement warning in response.Warnings)
            {
                guard.Write(writer, warning, ["warnings", "[]"], classes: null);
            }

            writer.WriteEndArray();
            writer.WriteString("privacy", privacy);
            writer.WriteEndObject();
        }

        string json = System.Text.Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);

        // The server filter has an empty alias table (ForServer): the tripwire does nothing here.
        if (!TryApplyTripwire(json, new HashSet<string>(StringComparer.Ordinal), () => new HashSet<string>(StringComparer.Ordinal), out json))
        {
            return TripwireFailureResult();
        }

        return new ToolCallResult([ContentBlock.FromText(json)], IsError: false);
    }

    /// <summary>
    /// Adds the chain step and tool to the details of an error an inner call of <c>read_chain</c> returned, so the AI
    /// knows which step failed.
    /// </summary>
    public static ToolCallResult AnnotateChainStepError(ToolCallResult inner, int step, string tool)
    {
        if (inner is null)
        {
            throw new ArgumentNullException(nameof(inner));
        }

        if (!inner.IsError || inner.Content.Count == 0 || string.IsNullOrWhiteSpace(inner.Content[0].Text))
        {
            return inner;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(inner.Content[0].Text!);
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("error", out JsonElement error)
                || error.ValueKind != JsonValueKind.Object)
            {
                return inner;
            }

            using var buffer = new System.IO.MemoryStream();
            using (var writer = new Utf8JsonWriter(buffer))
            {
                writer.WriteStartObject();
                foreach (JsonProperty property in doc.RootElement.EnumerateObject())
                {
                    if (!string.Equals(property.Name, "error", StringComparison.Ordinal))
                    {
                        property.WriteTo(writer);
                        continue;
                    }

                    writer.WriteStartObject("error");
                    bool wroteDetails = false;
                    foreach (JsonProperty member in error.EnumerateObject())
                    {
                        if (string.Equals(member.Name, "details", StringComparison.Ordinal) && member.Value.ValueKind == JsonValueKind.Object)
                        {
                            writer.WriteStartObject("details");
                            foreach (JsonProperty detail in member.Value.EnumerateObject())
                            {
                                if (!string.Equals(detail.Name, "chainStep", StringComparison.Ordinal) && !string.Equals(detail.Name, "chainTool", StringComparison.Ordinal))
                                {
                                    detail.WriteTo(writer);
                                }
                            }

                            WriteChainDetails(writer, step, tool);
                            writer.WriteEndObject();
                            wroteDetails = true;
                        }
                        else if (string.Equals(member.Name, "correlationId", StringComparison.Ordinal) && !wroteDetails)
                        {
                            writer.WriteStartObject("details");
                            WriteChainDetails(writer, step, tool);
                            writer.WriteEndObject();
                            wroteDetails = true;
                            member.WriteTo(writer);
                        }
                        else
                        {
                            member.WriteTo(writer);
                        }
                    }

                    if (!wroteDetails)
                    {
                        writer.WriteStartObject("details");
                        WriteChainDetails(writer, step, tool);
                        writer.WriteEndObject();
                    }

                    writer.WriteEndObject();
                }

                writer.WriteEndObject();
            }

            string json = System.Text.Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
            var blocks = new List<ContentBlock>(inner.Content.Count) { ContentBlock.FromText(json) };
            for (int i = 1; i < inner.Content.Count; i++)
            {
                blocks.Add(inner.Content[i]);
            }

            return new ToolCallResult(blocks, IsError: true);
        }
        catch (JsonException)
        {
            return inner;
        }
    }

    private static void WriteChainDetails(Utf8JsonWriter writer, int step, string tool)
    {
        writer.WriteString("chainStep", step.ToString(CultureInfo.InvariantCulture));
        writer.WriteString("chainTool", tool);
    }

    /// <summary>Builds the MCP result of a successful capture: the anonymized JSON envelope, then the image.</summary>
    public ToolCallResult SuccessWithImage<T>(ToolResponse<T> response, JsonTypeInfo<ToolResponse<T>> typeInfo, byte[] image, string mimeType)
    {
        if (image is null || image.Length == 0)
        {
            throw new ArgumentException("The image is empty.", nameof(image));
        }

        ToolCallResult text = Success(response, typeInfo);
        return new ToolCallResult([text.Content[0], ContentBlock.FromImage(Convert.ToBase64String(image), mimeType)], IsError: false);
    }

    /// <summary>
    /// Finds the lines of text read in an image (local OCR) that contain a known sensitive value of the project or
    /// personal data found by the detectors.
    /// </summary>
    public IReadOnlyList<int> FindSensitiveLines(IReadOnlyList<string> lines)
    {
        if (lines is null)
        {
            throw new ArgumentNullException(nameof(lines));
        }

        var sensitive = new List<int>();
        if (Level == PrivacyLevel.Open)
        {
            return sensitive;
        }

        for (int i = 0; i < lines.Count; i++)
        {
            string line = lines[i] ?? string.Empty;
            if (line.Trim().Length == 0)
            {
                continue;
            }

            PiiScanResult scan = PiiDetector.Find(line);
            if (!string.Equals(SensitiveTermReplacer.Replace(line, _aliases), line, StringComparison.Ordinal)
                || scan.Spans.Count > 0
                || !scan.IsComplete
                || LooksLikeEmail(line))
            {
                sensitive.Add(i);
            }
        }

        return sensitive;
    }

    // OCR often drops the dots of an e-mail address: any word around an @ counts.
    private static bool LooksLikeEmail(string line)
    {
        int at = line.IndexOf('@');
        return at > 0 && at < line.Length - 1 && !char.IsWhiteSpace(line[at - 1]) && !char.IsWhiteSpace(line[at + 1]);
    }

    /// <summary>Builds the MCP result of an expected, user-facing failure.</summary>
    public ToolCallResult Failure(BimproxyException exception, string correlationId)
    {
        if (exception is null)
        {
            throw new ArgumentNullException(nameof(exception));
        }

        return Error(new ToolError(exception.Code, exception.Message, exception.Hint, exception.Details, correlationId));
    }

    /// <summary>Builds the MCP result of an unexpected failure (a bug). Never exposes exception details.</summary>
    public ToolCallResult InternalError(string correlationId) =>
        Error(new ToolError(
            ErrorCodes.InternalError,
            "BIMproxy hit an unexpected error while executing this tool.",
            "Do not retry the same call in a loop. Tell the user and mention the correlation id; details are in the local BIMproxy logs.",
            null,
            correlationId));

    /// <summary>Builds the MCP result of a structured error.</summary>
    public ToolCallResult Error(ToolError error) => BuildError(error, scan: true);

    private ToolCallResult BuildError(ToolError error, bool scan)
    {
        if (error is null)
        {
            throw new ArgumentNullException(nameof(error));
        }

        // Revit or file-system exceptions may embed model text: message and hint get the technical-text treatment
        // and local paths are masked.
        ToolError safe = error with { Message = FilterErrorText(error.Message), Hint = error.Hint is null ? null : FilterErrorText(error.Hint) };
        string json;
        using (ModelTextEgress.Enter(new Collector(this)))
        {
            _ = JsonSerializer.Serialize(new ToolErrorResponse(safe), ContractsJsonContext.Default.ToolErrorResponse);
        }

        var renderer = new Renderer(this, TripwireActive);
        using (ModelTextEgress.Enter(renderer))
        {
            json = JsonSerializer.Serialize(new ToolErrorResponse(safe), ContractsJsonContext.Default.ToolErrorResponse);
        }

        if (scan)
        {
            // Already filtered above.
            _ = renderer.Outputs.Add(safe.Message);
            if (safe.Hint is not null)
            {
                _ = renderer.Outputs.Add(safe.Hint);
            }

            if (!TryApplyTripwire(json, renderer.Outputs, () => EgressTripwire.CollectSchemaNames(ContractsJsonContext.Default.ToolErrorResponse), out json))
            {
                return TripwireFailureResult();
            }
        }

        return new ToolCallResult([ContentBlock.FromText(json)], IsError: true);
    }

    /// <summary>
    /// Last net after the two passes (<see cref="EgressTripwire"/>): a known sensitive value found in a string that
    /// the filter did not render is replaced by its alias and counted.
    /// </summary>
    private bool TryApplyTripwire(string json, ISet<string> exempt, Func<ISet<string>> schemaNames, out string result)
    {
        result = json;
        if (!TripwireActive)
        {
            return true;
        }

        try
        {
            TripwireFault?.Invoke();
            result = EgressTripwire.Scan(json, _aliases, _revealedAliases, exempt, schemaNames, out int catches);
            if (catches > 0)
            {
                _ = Interlocked.Add(ref _tripwireCatches, catches);
            }

            return true;
        }
#pragma warning disable CA1031 // Fail-closed: any failure of the tripwire replaces the response by the internal error.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            EgressTripwire.LogFailure(exception.GetType().Name);
            result = string.Empty;
            return false;
        }
    }

    private ToolCallResult TripwireFailureResult() =>
        BuildError(
            new ToolError(
                ErrorCodes.InternalError,
                "BIMproxy hit an unexpected error while executing this tool.",
                "Do not retry the same call in a loop. Tell the user and mention the correlation id; details are in the local BIMproxy logs.",
                null,
                Guid.NewGuid().ToString("N")),
            scan: false);

    /// <summary>
    /// Marks a previously egress-filtered successful write response as replayed from the idempotency store by adding
    /// <c>"replayed":true</c> to its <c>data</c> object.
    /// </summary>
    public static ToolCallResult ReplayStored(ToolCallResult stored)
    {
        if (stored is null)
        {
            throw new ArgumentNullException(nameof(stored));
        }

        if (stored.IsError || stored.Content.Count == 0 || string.IsNullOrWhiteSpace(stored.Content[0].Text))
        {
            return stored;
        }

        string updatedJson = StampReplayedFlag(stored.Content[0].Text!);
        if (stored.Content.Count == 1)
        {
            return new ToolCallResult([ContentBlock.FromText(updatedJson)], IsError: false);
        }

        var blocks = new List<ContentBlock>(stored.Content.Count) { ContentBlock.FromText(updatedJson) };
        for (int i = 1; i < stored.Content.Count; i++)
        {
            blocks.Add(stored.Content[i]);
        }

        return new ToolCallResult(blocks, IsError: false);
    }

    private static string StampReplayedFlag(string json)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return json;
            }

            using var buffer = new System.IO.MemoryStream();
            using (var writer = new Utf8JsonWriter(buffer))
            {
                writer.WriteStartObject();
                foreach (JsonProperty prop in doc.RootElement.EnumerateObject())
                {
                    if (string.Equals(prop.Name, "data", StringComparison.Ordinal) && prop.Value.ValueKind == JsonValueKind.Object)
                    {
                        writer.WritePropertyName("data");
                        writer.WriteStartObject();
                        foreach (JsonProperty inner in prop.Value.EnumerateObject())
                        {
                            if (!string.Equals(inner.Name, "replayed", StringComparison.Ordinal))
                            {
                                inner.WriteTo(writer);
                            }
                        }

                        writer.WriteBoolean("replayed", true);
                        writer.WriteEndObject();
                    }
                    else
                    {
                        prop.WriteTo(writer);
                    }
                }

                writer.WriteEndObject();
            }

            return System.Text.Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
        }
        catch (JsonException)
        {
            return json;
        }
    }

    internal string Render(ModelText text) => ApplyLimit(RenderUnlimited(text), text);

    // Length limit applies after anonymization so a cut cannot split a term or address.
    private static string ApplyLimit(string rendered, ModelText text)
    {
        int limit = text.RenderLimit;
        if (limit <= 0 || rendered.Length <= limit)
        {
            return rendered;
        }

        int cut = limit;

        // Never split a surrogate pair.
        if (char.IsHighSurrogate(rendered[cut - 1]))
        {
            cut--;
        }

        return rendered.Substring(0, cut) + ModelText.TruncationMarker;
    }

    private string RenderUnlimited(ModelText text)
    {
        if (Level == PrivacyLevel.Open || text.IsFiltered)
        {
            return text.Value;
        }

        try
        {
            if (text.Value.Length == 0)
            {
                return string.Empty;
            }

            if (text.Class == DataClass.RevitUi)
            {
                return text.Value;
            }

            bool unscanned;
            lock (_unscanned)
            {
                unscanned = _unscanned.Contains(text.Value);
            }

            if (unscanned)
            {
                return Mask(text);
            }

            return text.Class switch
            {
                DataClass.ProjectIdentity or DataClass.Person or DataClass.Location or DataClass.FilePath =>
                    RenderDirectAlias(text.Value, text.AliasCategory),
                DataClass.FreeText when Level == PrivacyLevel.Strict => Mask(text),
                _ => Propagate(text.Value),
            };
        }
#pragma warning disable CA1031 // Fail-closed: any failure while classifying or aliasing masks the value instead of sending it.
        catch (Exception)
#pragma warning restore CA1031
        {
            return Mask(text);
        }
    }

    internal void Collect(ModelText text)
    {
        // Whitespace-only values are never aliased: skip.
        if (Level == PrivacyLevel.Open || text.IsFiltered || string.IsNullOrWhiteSpace(text.Value))
        {
            return;
        }

        if (text.Class is DataClass.ProjectIdentity or DataClass.Person or DataClass.Location or DataClass.FilePath)
        {
            _ = _aliases.GetOrAdd(text.Value, text.AliasCategory);
            return;
        }

        if (text.Class is DataClass.FreeText or DataClass.Technical)
        {
            // Personal data found by patterns becomes sensitive values so pass 2 replaces it everywhere.
            PiiScanResult scan = PiiDetector.Find(text.Value);
            foreach (PiiSpan span in scan.Spans)
            {
                _ = _aliases.GetOrAdd(text.Value.Substring(span.Start, span.Length), span.Category);
            }

            if (!scan.IsComplete)
            {
                lock (_unscanned)
                {
                    _ = _unscanned.Add(text.Value);
                }
            }
        }
    }

    private string RenderDirectAlias(string value, string category)
    {
        string alias = _aliases.GetOrAdd(value, category);
        return _revealedAliases is not null && _revealedAliases.Contains(alias) ? value : alias;
    }

    private string Propagate(string value)
    {
        // Real tokens shaped like an alias get their own alias: every alias-shaped output token is ours.
        foreach (System.Text.RegularExpressions.Match token in AliasTable.FindAliasShapedTokens(value))
        {
            _ = _aliases.GetOrAdd(token.Value, Aliases.Text);
        }

        return SensitiveTermReplacer.Replace(value, _aliases, _revealedAliases);
    }

    private string FilterErrorText(string text)
    {
        if (Level == PrivacyLevel.Open || string.IsNullOrEmpty(text))
        {
            return text ?? string.Empty;
        }

        string withoutPaths = LocalPathPattern.Replace(text, m => Mask(new ModelText(m.Value, false, DataClass.FilePath)));
        return FilterTechnicalText(withoutPaths);
    }

    private static string Mask(ModelText text) =>
        Aliases.MaskPrefix + text.Class.ToString() + ":" + text.Value.Length.ToString(CultureInfo.InvariantCulture) + "]";

    // One renderer per response: repeated (value, class, category, limit) is rendered once; the memo dies with the response.
    private sealed class Renderer : IModelTextRenderer
    {
        private readonly EgressFilter _owner;
        private readonly Dictionary<(string Value, DataClass Class, string Category, int Limit, bool Filtered), string> _memo = new();

        // Strings produced for this response: the tripwire leaves them alone.
        public HashSet<string> Outputs { get; } = new(StringComparer.Ordinal);

        private readonly bool _track;

        public Renderer(EgressFilter owner, bool track)
        {
            _owner = owner;
            _track = track;
        }

        public string Render(ModelText text)
        {
            (string, DataClass, string, int, bool) key = (text.Value, text.Class, text.AliasCategory, text.RenderLimit, text.IsFiltered);
            if (!_memo.TryGetValue(key, out string? rendered))
            {
                rendered = _owner.Render(text);
                _memo[key] = rendered;
                if (_track)
                {
                    _ = Outputs.Add(rendered);
                }
            }

            return rendered;
        }
    }

    private sealed class Collector : IModelTextRenderer
    {
        private readonly EgressFilter _owner;
        private readonly HashSet<(string Value, DataClass Class, string Category)> _seen = new();

        public Collector(EgressFilter owner)
        {
            _owner = owner;
        }

        public string Render(ModelText text)
        {
            // Idempotent: a value already collected is not scanned again.
            if (!text.IsFiltered && _seen.Add((text.Value, text.Class, text.AliasCategory)))
            {
                _owner.Collect(text);
            }

            return string.Empty;
        }
    }
}

/// <summary>Helpers to build classified details of errors.</summary>
public static class ErrorDetails
{
    /// <summary>Creates details whose values are technical (no model data), e.g. argument paths.</summary>
    public static IReadOnlyDictionary<string, ModelText> Technical(params (string Key, string Value)[] pairs) =>
        pairs.ToDictionary(p => p.Key, p => new ModelText(p.Value, false, DataClass.Technical), StringComparer.Ordinal);

    /// <summary>
    /// Classifies the details of an error raised before the call resolved its document (the alias table of the
    /// project is not known yet, so nothing can be trusted): every value becomes free text (masked), except a
    /// technical value that is a JSON path of the request (<c>$.modelVersion</c>, <c>$.items[0].id</c>), which only
    /// names a property the AI itself sent and which it needs to fix its call.
    /// </summary>
    public static IReadOnlyDictionary<string, ModelText> ForUnresolvedDocument(IReadOnlyDictionary<string, ModelText> details)
    {
        if (details is null)
        {
            throw new ArgumentNullException(nameof(details));
        }

        return details.ToDictionary(
            pair => pair.Key,
            pair => pair.Value.Class == DataClass.Technical && IsRequestJsonPath(pair.Value.Value)
                ? new ModelText(pair.Value.Value, false, DataClass.Technical)
                : new ModelText(pair.Value.Value, false, DataClass.FreeText),
            StringComparer.Ordinal);
    }

    /// <summary>Tells whether a value is a plain JSON path of a request (<c>$</c>, <c>$.name</c>, <c>$.a[2].b</c>).</summary>
    public static bool IsRequestJsonPath(string value) =>
        value is not null && RequestJsonPathPattern.IsMatch(value);

    private static readonly System.Text.RegularExpressions.Regex RequestJsonPathPattern = new(
        @"^\$(\.[A-Za-z_][A-Za-z0-9_]*|\[[0-9]+\])*\z",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(100));
}
