// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using BIMproxy.Contracts.Privacy;

namespace BIMproxy.Core.Presentation;

/// <summary>Kind of a piece of a text value sent to the AI.</summary>
public enum AiViewSegmentKind
{
    /// <summary>Sent as is.</summary>
    Text,

    /// <summary>An alias standing for a real value (<c>PROJECT_1</c>).</summary>
    Alias,

    /// <summary>A masked value (<c>[MASKED:FreeText:42]</c>): the real value was never sent and is not kept.</summary>
    Masked,
}

/// <summary>A piece of a text value as the AI received it.</summary>
/// <param name="Kind">Kind of piece.</param>
/// <param name="Sent">What the AI received.</param>
/// <param name="RealValue">The real value behind an alias, when the project's alias table knows it; else null.</param>
public sealed record AiViewSegment(AiViewSegmentKind Kind, string Sent, string? RealValue);

/// <summary>One text value of a response that contains an alias or a mask.</summary>
/// <param name="Path">JSON path of the value in the response, e.g. <c>data.items[0].name.value</c>.</param>
/// <param name="Sent">The full text the AI received.</param>
/// <param name="Segments">The text split into plain, alias and masked pieces.</param>
public sealed record AiViewItem(string Path, string Sent, IReadOnlyList<AiViewSegment> Segments);

/// <summary>"What the AI sees" for one journaled call (docs/ui-design.md, History detail).</summary>
/// <param name="Items">Text values that were replaced or masked, in response order.</param>
/// <param name="UnchangedValues">Number of other text values, sent as is.</param>
/// <param name="Truncated">True when there were more replaced values than <see cref="AiViewPreviewBuilder.MaxItems"/>.</param>
/// <param name="Images">Images the AI received (vision tools), in response order.</param>
public sealed record AiViewPreview(IReadOnlyList<AiViewItem> Items, int UnchangedValues, bool Truncated, IReadOnlyList<AiViewImage> Images)
{
    /// <summary>Gets an empty preview.</summary>
    public static AiViewPreview Empty { get; } = new([], 0, false, []);
}

/// <summary>An image the AI received.</summary>
/// <param name="MimeType">MIME type.</param>
/// <param name="Base64Data">Base64 bytes, exactly as sent.</param>
public sealed record AiViewImage(string MimeType, string Base64Data);

/// <summary>
/// Builds "What the AI sees" from a journaled response. Pure and local: the real values come from the project's alias
/// table on this computer and are only displayed, never sent.
/// </summary>
public static class AiViewPreviewBuilder
{
    /// <summary>Maximum number of items in a preview.</summary>
    public const int MaxItems = 500;

    private static readonly Regex Pieces = new(
        Aliases.AliasPattern + @"|\[MASKED:[A-Za-z]+:[0-9]+\]",
        RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(500));

    /// <summary>Builds the preview.</summary>
    /// <param name="responseJson">The journaled <c>ToolCallResult</c> JSON (content blocks whose text is the envelope).</param>
    /// <param name="resolveAlias">Gives the real value of an alias, or null when unknown; null when no table is available.</param>
    /// <returns>The preview; empty when the JSON cannot be read.</returns>
    public static AiViewPreview Build(string? responseJson, Func<string, string?>? resolveAlias)
    {
        if (string.IsNullOrWhiteSpace(responseJson))
        {
            return AiViewPreview.Empty;
        }

        var walker = new Walker(resolveAlias);
        var images = new List<AiViewImage>();
        try
        {
            using JsonDocument result = JsonDocument.Parse(responseJson!);
            if (result.RootElement.ValueKind == JsonValueKind.Object
                && result.RootElement.TryGetProperty("content", out JsonElement content)
                && content.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement block in content.EnumerateArray())
                {
                    if (block.ValueKind == JsonValueKind.Object
                        && block.TryGetProperty("text", out JsonElement text)
                        && text.ValueKind == JsonValueKind.String)
                    {
                        walker.VisitText(text.GetString() ?? string.Empty);
                    }
                    else if (block.ValueKind == JsonValueKind.Object
                        && block.TryGetProperty("type", out JsonElement type) && type.ValueEquals("image")
                        && block.TryGetProperty("data", out JsonElement data) && data.ValueKind == JsonValueKind.String
                        && block.TryGetProperty("mimeType", out JsonElement mime) && mime.ValueKind == JsonValueKind.String)
                    {
                        images.Add(new AiViewImage(mime.GetString() ?? string.Empty, data.GetString() ?? string.Empty));
                    }
                }
            }
            else
            {
                walker.Visit(result.RootElement, string.Empty);
            }
        }
        catch (JsonException)
        {
            return AiViewPreview.Empty;
        }

        return new AiViewPreview(walker.Items, walker.Unchanged, walker.Truncated, images);
    }

    /// <summary>Splits one text into plain, alias and masked pieces.</summary>
    /// <param name="sent">Text the AI received.</param>
    /// <param name="resolveAlias">Gives the real value of an alias, or null.</param>
    /// <returns>The pieces; a single plain piece when nothing was replaced.</returns>
    public static IReadOnlyList<AiViewSegment> Split(string sent, Func<string, string?>? resolveAlias)
    {
        if (sent is null)
        {
            throw new ArgumentNullException(nameof(sent));
        }

        var segments = new List<AiViewSegment>();
        int position = 0;
        MatchCollection matches;
        try
        {
            matches = Pieces.Matches(sent);
            _ = matches.Count;
        }
        catch (RegexMatchTimeoutException)
        {
            return [new AiViewSegment(AiViewSegmentKind.Text, sent, null)];
        }

        foreach (Match match in matches)
        {
            if (match.Index > position)
            {
                segments.Add(new AiViewSegment(AiViewSegmentKind.Text, sent.Substring(position, match.Index - position), null));
            }

            bool masked = match.Value.StartsWith(Aliases.MaskPrefix, StringComparison.Ordinal);
            segments.Add(masked
                ? new AiViewSegment(AiViewSegmentKind.Masked, match.Value, null)
                : new AiViewSegment(AiViewSegmentKind.Alias, match.Value, resolveAlias?.Invoke(match.Value)));
            position = match.Index + match.Length;
        }

        if (position < sent.Length)
        {
            segments.Add(new AiViewSegment(AiViewSegmentKind.Text, sent.Substring(position), null));
        }

        return segments;
    }

    private sealed class Walker
    {
        private readonly Func<string, string?>? _resolve;

        public Walker(Func<string, string?>? resolve) => _resolve = resolve;

        public List<AiViewItem> Items { get; } = [];

        public int Unchanged { get; private set; }

        public bool Truncated { get; private set; }

        public void VisitText(string text)
        {
            try
            {
                using JsonDocument envelope = JsonDocument.Parse(text);
                Visit(envelope.RootElement, string.Empty);
            }
            catch (JsonException)
            {
                VisitString(text, string.Empty);
            }
        }

        public void Visit(JsonElement element, string path)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.Object:
                    foreach (JsonProperty property in element.EnumerateObject())
                    {
                        Visit(property.Value, path.Length == 0 ? property.Name : path + "." + property.Name);
                    }

                    break;
                case JsonValueKind.Array:
                    int index = 0;
                    foreach (JsonElement item in element.EnumerateArray())
                    {
                        Visit(item, path + "[" + index.ToString(CultureInfo.InvariantCulture) + "]");
                        index++;
                    }

                    break;
                case JsonValueKind.String:
                    VisitString(element.GetString() ?? string.Empty, path);
                    break;
                default:
                    break;
            }
        }

        private void VisitString(string value, string path)
        {
            IReadOnlyList<AiViewSegment> segments = Split(value, _resolve);
            if (segments.Count == 1 && segments[0].Kind == AiViewSegmentKind.Text)
            {
                Unchanged++;
                return;
            }

            if (Items.Count >= MaxItems)
            {
                Truncated = true;
                return;
            }

            Items.Add(new AiViewItem(path, value, segments));
        }
    }
}
