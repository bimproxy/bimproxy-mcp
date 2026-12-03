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
using BIMproxy.Core.Errors;

namespace BIMproxy.Core.Privacy;

/// <summary>
/// THE single exit point towards the AI (docs/adr/0016-anonymization.md). Every MCP content produced by BIMproxy
/// (tool results, errors, and later resources, prompts, progress, elicitation texts, images, script output) is built
/// here and nowhere else (enforced by RepositoryRulesTests). Model text can only be serialized inside this class
/// (the <see cref="ModelText"/> converter throws elsewhere).
/// Rendering by data class in Protected (default) and Strict levels:
/// identity, person, location, file path: replaced by a stable typed alias, then propagated everywhere;
/// technical names and free text: known sensitive values replaced inline; free text fully masked in Strict;
/// any failure: masked (fail-closed). Real texts that look like an alias are aliased too, so that every alias-shaped
/// token sent to the AI was issued by BIMproxy and can be rewritten back without ambiguity.
/// </summary>
public sealed class EgressFilter
{
    // Drive-letter paths ("D:\Projects\a.rvt", "C:/x") and UNC paths ("\\server\share\x") up to the next whitespace or quote.
    private static readonly System.Text.RegularExpressions.Regex LocalPathPattern = new(
        @"(?:\b[A-Za-z]:[\\/]|\\\\[^\s\\/""'<>|]+[\\/])[^\s""'<>|]*",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant | System.Text.RegularExpressions.RegexOptions.Compiled);

    private readonly AliasTable _aliases;
    private readonly HashSet<string>? _revealedAliases;

    // Texts whose personal-data scan did not complete (detector timeout): masked whatever their class (fail-closed).
    private readonly HashSet<string> _unscanned = new(StringComparer.Ordinal);

    /// <summary>Initializes a new instance.</summary>
    /// <param name="level">Privacy level.</param>
    /// <param name="aliases">Alias table of the project.</param>
    public EgressFilter(PrivacyLevel level, AliasTable aliases)
        : this(level, aliases, revealedAliases: null)
    {
    }

    /// <summary>Initializes a new instance with optional one-shot revealed aliases for this single response.</summary>
    /// <param name="level">Privacy level.</param>
    /// <param name="aliases">Alias table of the project.</param>
    /// <param name="revealedAliases">Aliases explicitly authorized for one-shot clear-text output in this response only.</param>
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
    /// <param name="revealedAliases">Aliases authorized in clear for this single response, or null/empty.</param>
    /// <returns>This instance when no aliases are revealed, otherwise a scoped filter for this response.</returns>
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

    /// <summary>
    /// Returns the alias of a sensitive value (creating it if needed), whatever the privacy level. For local records that
    /// must never hold the real value, such as the audit journal; never sent to the AI by itself.
    /// </summary>
    /// <param name="value">The sensitive value.</param>
    /// <param name="category">Alias category (see <see cref="Aliases"/>).</param>
    /// <returns>The alias, or an empty string when the value is empty.</returns>
    public string AliasOf(string value, string category) =>
        string.IsNullOrWhiteSpace(value) ? string.Empty : _aliases.GetOrAdd(value, category);

    /// <summary>
    /// Returns the real value behind an alias of this project (local display only, never sent to the AI).
    /// </summary>
    /// <param name="alias">The alias.</param>
    /// <param name="value">The real value, when known.</param>
    /// <returns>True when the alias is known.</returns>
    public bool TryResolveAlias(string alias, out string value) => _aliases.TryResolve(alias, out value);

    /// <summary>Gets the level name sent in every response envelope.</summary>
    public string LevelName => Level switch
    {
        PrivacyLevel.Strict => "strict",
        PrivacyLevel.Open => "open",
        _ => "protected",
    };

    /// <summary>
    /// Filters a technical string coming from Revit (for example a Revit failure or warning description that may embed
    /// an element or family name) using <see cref="DataClass.Technical"/> anonymization rules.
    /// </summary>
    /// <param name="text">Technical text from Revit.</param>
    /// <returns>The filtered text, safe to include in a response warning.</returns>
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
    /// Anonymizes texts that BIMproxy writes to a file for the user (the <c>elements-data</c> export), exactly as it would
    /// anonymize them in a response: same two passes (every sensitive value of the batch is registered first, so it is replaced
    /// everywhere), same aliases and masks, fail-closed. The length limit of responses is not applied: a file is not a response.
    /// </summary>
    /// <param name="texts">The texts, with their data classes.</param>
    /// <param name="cancellationToken">Cancellation token, observed between texts.</param>
    /// <returns>The anonymized texts, in the same order.</returns>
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
    /// Filters a string that a script returned or logged, as <see cref="DataClass.FreeText"/>: known sensitive values are replaced inline, detectors run,
    /// and at the Strict level the whole string is masked. Used on every leaf string of a script result BEFORE it is serialized.
    /// </summary>
    /// <param name="text">The string.</param>
    /// <returns>The filtered string.</returns>
    public string FilterFreeText(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        // Local paths first (as in error texts): a path inside a script result never reaches the AI.
        string withoutPaths = Level == PrivacyLevel.Open ? text : MaskLocalPaths(text);
        var modelText = new ModelText(withoutPaths, false, DataClass.FreeText);
        Collect(modelText);
        return Render(modelText);
    }

    /// <summary>Masks the local file paths of a text (<c>[MASKED:FilePath:n]</c>), for exception messages of scripts.</summary>
    /// <param name="text">The text.</param>
    /// <returns>The text without local paths.</returns>
    public static string MaskLocalPaths(string text) =>
        string.IsNullOrEmpty(text) ? string.Empty : LocalPathPattern.Replace(text, m => Mask(new ModelText(m.Value, false, DataClass.FilePath)));

    /// <summary>
    /// Creates the filter of the MCP server process. The server never handles model text: any that reached it would
    /// be masked (Strict, empty alias table).
    /// </summary>
    /// <returns>The filter.</returns>
    public static EgressFilter ForServer() => new(PrivacyLevel.Strict, new AliasTable());

    /// <summary>Builds the MCP result of a successful tool call.</summary>
    /// <typeparam name="T">Type of the data.</typeparam>
    /// <param name="response">The response envelope.</param>
    /// <param name="typeInfo">Source-generated metadata of the envelope.</param>
    /// <returns>The MCP result, anonymized.</returns>
    public ToolCallResult Success<T>(ToolResponse<T> response, JsonTypeInfo<ToolResponse<T>> typeInfo)
    {
        if (response is null)
        {
            throw new ArgumentNullException(nameof(response));
        }

        ToolResponse<T> stamped = response with { Privacy = LevelName };

        // Pass 1 registers the sensitive values of the whole response, so that pass 2 propagates them to every field,
        // whatever their order in the JSON.
        using (ModelTextEgress.Enter(new Collector(this)))
        {
            _ = JsonSerializer.Serialize(stamped, typeInfo);
        }

        string json;
        using (ModelTextEgress.Enter(new Renderer(this)))
        {
            json = JsonSerializer.Serialize(stamped, typeInfo);
        }

        return new ToolCallResult([ContentBlock.FromText(json)], IsError: false);
    }

    /// <summary>
    /// Builds the MCP result of a successful capture: the anonymized JSON envelope, then the image. The image must
    /// already have been masked and checked with <see cref="FindSensitiveLines"/> (docs/adr/0019-vision.md).
    /// </summary>
    /// <typeparam name="T">Type of the data.</typeparam>
    /// <param name="response">The response envelope.</param>
    /// <param name="typeInfo">Source-generated metadata of the envelope.</param>
    /// <param name="image">Encoded image bytes.</param>
    /// <param name="mimeType">MIME type of the image.</param>
    /// <returns>The MCP result: one text block and one image block.</returns>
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
    /// personal data found by the detectors. Open level: none. A scan that did not complete counts as sensitive.
    /// </summary>
    /// <param name="lines">Recognised lines.</param>
    /// <returns>Indexes of the sensitive lines.</returns>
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

    // OCR often drops the dots of an e-mail address ("jean.canari@examplecom"): any word around an @ is treated as one.
    private static bool LooksLikeEmail(string line)
    {
        int at = line.IndexOf('@');
        return at > 0 && at < line.Length - 1 && !char.IsWhiteSpace(line[at - 1]) && !char.IsWhiteSpace(line[at + 1]);
    }

    /// <summary>Builds the MCP result of an expected, user-facing failure.</summary>
    /// <param name="exception">The failure.</param>
    /// <param name="correlationId">Correlation id of the call.</param>
    /// <returns>The MCP result, flagged as error.</returns>
    public ToolCallResult Failure(BimproxyException exception, string correlationId)
    {
        if (exception is null)
        {
            throw new ArgumentNullException(nameof(exception));
        }

        return Error(new ToolError(exception.Code, exception.Message, exception.Hint, exception.Details, correlationId));
    }

    /// <summary>Builds the MCP result of an unexpected failure (a bug). Never exposes exception details.</summary>
    /// <param name="correlationId">Correlation id of the call, to find the logged exception.</param>
    /// <returns>The MCP result, flagged as error.</returns>
    public ToolCallResult InternalError(string correlationId) =>
        Error(new ToolError(
            ErrorCodes.InternalError,
            "BIMproxy hit an unexpected error while executing this tool.",
            "Do not retry the same call in a loop. Tell the user and mention the correlation id; details are in the local BIMproxy logs.",
            null,
            correlationId));

    /// <summary>Builds the MCP result of a structured error.</summary>
    /// <param name="error">The error.</param>
    /// <returns>The MCP result, flagged as error.</returns>
    public ToolCallResult Error(ToolError error)
    {
        if (error is null)
        {
            throw new ArgumentNullException(nameof(error));
        }

        // BIMproxy messages never contain model text by convention, but exceptions of Revit or the file system may embed
        // some: message and hint get the same treatment as technical text (known values, personal data) and local
        // paths (drive letter, UNC) are masked.
        ToolError safe = error with { Message = FilterErrorText(error.Message), Hint = error.Hint is null ? null : FilterErrorText(error.Hint) };
        string json;
        using (ModelTextEgress.Enter(new Collector(this)))
        {
            _ = JsonSerializer.Serialize(new ToolErrorResponse(safe), ContractsJsonContext.Default.ToolErrorResponse);
        }

        using (ModelTextEgress.Enter(new Renderer(this)))
        {
            json = JsonSerializer.Serialize(new ToolErrorResponse(safe), ContractsJsonContext.Default.ToolErrorResponse);
        }

        return new ToolCallResult([ContentBlock.FromText(json)], IsError: true);
    }

    /// <summary>
    /// Marks a previously egress-filtered successful write response as replayed from the idempotency store
    /// by adding <c>"replayed":true</c> to its <c>data</c> object (docs/adr/0020-write-pipeline.md §9).
    /// </summary>
    /// <param name="stored">Previously filtered result from the idempotency store.</param>
    /// <returns>The replayed MCP result.</returns>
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

    // The length limit is applied after anonymization (never before): a term or e-mail address split by the cut is
    // already replaced when the text is cut.
    private static string ApplyLimit(string rendered, ModelText text)
    {
        int limit = text.RenderLimit;
        if (limit <= 0 || rendered.Length <= limit)
        {
            return rendered;
        }

        int cut = limit;

        // Never split a surrogate pair: that would produce invalid UTF-16.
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
        // Whitespace-only values are never aliased (Render masks them for identity classes): skip, never throw.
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
            // Personal data found by patterns (e-mail, phone, IBAN, address...) become sensitive values of the table, so
            // pass 2 replaces them in this field and in every other field.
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
        // Real tokens shaped like an alias get an alias of their own: every alias-shaped output token is ours.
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

    // One renderer per response: the same (value, class, category, limit) appears many times in a response (category names,
    // unit labels, repeated parameter values) and is rendered once. The memo lives and dies with the response, so it never
    // outlives a change of the alias table.
    private sealed class Renderer : IModelTextRenderer
    {
        private readonly EgressFilter _owner;
        private readonly Dictionary<(string Value, DataClass Class, string Category, int Limit, bool Filtered), string> _memo = new();

        public Renderer(EgressFilter owner)
        {
            _owner = owner;
        }

        public string Render(ModelText text)
        {
            (string, DataClass, string, int, bool) key = (text.Value, text.Class, text.AliasCategory, text.RenderLimit, text.IsFiltered);
            if (!_memo.TryGetValue(key, out string? rendered))
            {
                rendered = _owner.Render(text);
                _memo[key] = rendered;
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
            // Collecting is idempotent: a value already collected in this response is not scanned again.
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
    /// <param name="pairs">Key and value pairs.</param>
    /// <returns>The details.</returns>
    public static IReadOnlyDictionary<string, ModelText> Technical(params (string Key, string Value)[] pairs) =>
        pairs.ToDictionary(p => p.Key, p => new ModelText(p.Value, false, DataClass.Technical), StringComparer.Ordinal);

    /// <summary>
    /// Classifies the details of an error raised before the call resolved its document (the alias table of the project is
    /// not known yet, so nothing can be trusted): every value becomes free text (masked), except a technical value that
    /// is a JSON path of the request (<c>$.modelVersion</c>, <c>$.items[0].id</c>), which only names a property the AI
    /// itself sent and which it needs to fix its call.
    /// </summary>
    /// <param name="details">Details of the error.</param>
    /// <returns>The details to put in the error response.</returns>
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
    /// <param name="value">The value.</param>
    /// <returns>True for a JSON path made only of identifiers and array indexes.</returns>
    public static bool IsRequestJsonPath(string value) =>
        value is not null && RequestJsonPathPattern.IsMatch(value);

    private static readonly System.Text.RegularExpressions.Regex RequestJsonPathPattern = new(
        @"^\$(\.[A-Za-z_][A-Za-z0-9_]*|\[[0-9]+\])*\z",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(100));
}
