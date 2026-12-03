// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Text.Json;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Tools.Elements;
using BIMproxy.Contracts.Tools.Selection;
using BIMproxy.Core.Audit;

namespace BIMproxy.Core.LiveView;

/// <summary>
/// Pure element selection rules for live view highlighting in Revit (docs/adr/0021-live-view.md):
/// writes highlight <c>created</c> and <c>modified</c> (never on dry runs); reads highlight only
/// <c>get_element</c>, <c>get_element_geometry</c>, and <c>set_selection</c>; history clicks resolve
/// unique ids recorded in the audit journal. Always deduplicated and capped at 200 elements.
/// </summary>
public static class LiveViewSelector
{
    /// <summary>Maximum number of elements highlighted simultaneously (ADR 0021).</summary>
    public const int MaxHighlightedElements = 200;

    /// <summary>Duration an active highlight stays visible before auto-clearing (ADR 0021).</summary>
    public static readonly TimeSpan HighlightDuration = TimeSpan.FromSeconds(4);

    /// <summary>Returns true when <paramref name="toolName"/> is a read/view tool whose returned elements are highlighted.</summary>
    /// <param name="toolName">MCP tool name.</param>
    /// <returns>True only for <c>get_element</c>, <c>get_element_geometry</c>, and <c>set_selection</c>.</returns>
    public static bool IsEligibleReadTool(string? toolName) =>
        string.Equals(toolName, GetElementTool.Name, StringComparison.Ordinal)
        || string.Equals(toolName, GetElementGeometryTool.Name, StringComparison.Ordinal)
        || string.Equals(toolName, SetSelectionTool.Name, StringComparison.Ordinal);

    /// <summary>
    /// Selects elements to highlight after a write tool execution: <paramref name="created"/> followed by
    /// <paramref name="modified"/>, deduplicated and capped at <see cref="MaxHighlightedElements"/>.
    /// Returns an empty list for dry runs.
    /// </summary>
    /// <param name="created">Created elements.</param>
    /// <param name="modified">Modified elements.</param>
    /// <param name="isDryRun">True when the write was rolled back as a dry run.</param>
    /// <returns>Ordered, deduplicated element references (at most 200).</returns>
    public static IReadOnlyList<ElementRef> SelectForWrite(
        IReadOnlyList<ElementRef>? created,
        IReadOnlyList<ElementRef>? modified,
        bool isDryRun)
    {
        if (isDryRun)
        {
            return Array.Empty<ElementRef>();
        }

        int capacity = Math.Min(MaxHighlightedElements, (created?.Count ?? 0) + (modified?.Count ?? 0));
        if (capacity == 0)
        {
            return Array.Empty<ElementRef>();
        }

        var result = new List<ElementRef>(capacity);
        var seenKeys = new HashSet<string>(StringComparer.Ordinal);
        var seenIds = new HashSet<long>();

        AppendRefs(created, result, seenKeys, seenIds);
        AppendRefs(modified, result, seenKeys, seenIds);
        return result;
    }

    /// <summary>
    /// Selects elements to highlight after a read/view tool execution.
    /// Only <c>get_element</c>, <c>get_element_geometry</c>, and <c>set_selection</c> are eligible;
    /// all other read tools return an empty list to keep the view quiet.
    /// </summary>
    /// <param name="toolName">MCP tool name.</param>
    /// <param name="elements">Elements returned or selected by the tool.</param>
    /// <returns>Ordered, deduplicated element references (at most 200).</returns>
    public static IReadOnlyList<ElementRef> SelectForRead(string? toolName, IReadOnlyList<ElementRef>? elements)
    {
        if (!IsEligibleReadTool(toolName) || elements is null || elements.Count == 0)
        {
            return Array.Empty<ElementRef>();
        }

        var result = new List<ElementRef>(Math.Min(MaxHighlightedElements, elements.Count));
        var seenKeys = new HashSet<string>(StringComparer.Ordinal);
        var seenIds = new HashSet<long>();

        AppendRefs(elements, result, seenKeys, seenIds);
        return result;
    }

    /// <summary>
    /// Deduplicates and caps a list of Revit unique ids to <see cref="MaxHighlightedElements"/>,
    /// preserving order and ignoring null/whitespace entries.
    /// </summary>
    /// <param name="uniqueIds">Candidate unique ids.</param>
    /// <returns>Ordered, deduplicated unique ids (at most 200).</returns>
    public static IReadOnlyList<string> SelectUniqueIds(IReadOnlyList<string>? uniqueIds)
    {
        if (uniqueIds is null || uniqueIds.Count == 0)
        {
            return Array.Empty<string>();
        }

        var result = new List<string>(Math.Min(MaxHighlightedElements, uniqueIds.Count));
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < uniqueIds.Count && result.Count < MaxHighlightedElements; i++)
        {
            string? uid = uniqueIds[i];
            if (!string.IsNullOrWhiteSpace(uid) && seen.Add(uid!))
            {
                result.Add(uid!);
            }
        }

        return result;
    }

    /// <summary>
    /// Extracts up to <see cref="MaxHighlightedElements"/> Revit unique ids from an <see cref="AuditEntry"/>
    /// so clicking a History entry can highlight its elements again (ADR 0021).
    /// Prefers <see cref="AuditEntry.AffectedElements"/> and falls back to parsing the stored response JSON
    /// for older entries created by earlier versions.
    /// </summary>
    /// <param name="entry">Audit journal entry.</param>
    /// <returns>Ordered, deduplicated unique ids (at most 200); empty for failed or non-highlightable entries.</returns>
    public static IReadOnlyList<string> SelectForHistory(AuditEntry? entry)
    {
        if (entry is null || entry.IsError)
        {
            return Array.Empty<string>();
        }

        if (entry.AffectedElements is { Count: > 0 })
        {
            var fromAffected = new List<string>(Math.Min(MaxHighlightedElements, entry.AffectedElements.Count));
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < entry.AffectedElements.Count && fromAffected.Count < MaxHighlightedElements; i++)
            {
                string? uid = entry.AffectedElements[i]?.UniqueId;
                if (!string.IsNullOrWhiteSpace(uid) && seen.Add(uid!))
                {
                    fromAffected.Add(uid!);
                }
            }

            if (fromAffected.Count > 0)
            {
                return fromAffected;
            }
        }

        return ExtractUniqueIdsFromResponseJson(entry.Tool, entry.ResponseJson);
    }

    private static void AppendRefs(
        IReadOnlyList<ElementRef>? source,
        List<ElementRef> destination,
        HashSet<string> seenUniqueIds,
        HashSet<long> seenIds)
    {
        if (source is null || source.Count == 0 || destination.Count >= MaxHighlightedElements)
        {
            return;
        }

        for (int i = 0; i < source.Count && destination.Count < MaxHighlightedElements; i++)
        {
            ElementRef? item = source[i];
            if (item is null)
            {
                continue;
            }

            bool hasUid = !string.IsNullOrWhiteSpace(item.UniqueId);
            if (!hasUid && item.Id <= 0)
            {
                continue;
            }

            if (hasUid)
            {
                if (!seenUniqueIds.Add(item.UniqueId))
                {
                    continue;
                }

                if (item.Id > 0)
                {
                    _ = seenIds.Add(item.Id);
                }
            }
            else if (!seenIds.Add(item.Id))
            {
                continue;
            }

            destination.Add(item);
        }
    }

    private static IReadOnlyList<string> ExtractUniqueIdsFromResponseJson(string? toolName, string? responseJson)
    {
        if (string.IsNullOrWhiteSpace(responseJson))
        {
            return Array.Empty<string>();
        }

        try
        {
            using JsonDocument outer = JsonDocument.Parse(responseJson!);
            string? payloadText = TryGetFirstTextBlock(outer.RootElement);
            if (string.IsNullOrWhiteSpace(payloadText))
            {
                return Array.Empty<string>();
            }

            using JsonDocument inner = JsonDocument.Parse(payloadText!);
            if (!inner.RootElement.TryGetProperty("data", out JsonElement data) || data.ValueKind != JsonValueKind.Object)
            {
                return Array.Empty<string>();
            }

            var result = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);

            // WriteResult<TData>: created + modified (never on dry runs).
            if (data.TryGetProperty("created", out JsonElement created) || data.TryGetProperty("modified", out JsonElement _))
            {
                if (data.TryGetProperty("dryRun", out JsonElement dryRunEl) && dryRunEl.ValueKind == JsonValueKind.True)
                {
                    return Array.Empty<string>();
                }

                if (data.TryGetProperty("created", out JsonElement createdArr) && createdArr.ValueKind == JsonValueKind.Array)
                {
                    AppendUniqueIdsFromElementRefArray(createdArr, result, seen);
                }

                if (data.TryGetProperty("modified", out JsonElement modifiedArr) && modifiedArr.ValueKind == JsonValueKind.Array)
                {
                    AppendUniqueIdsFromElementRefArray(modifiedArr, result, seen);
                }

                return result;
            }

            // Eligible read tools: get_element / get_element_geometry carry data.elements[].element.uniqueId.
            if (IsEligibleReadTool(toolName)
                && data.TryGetProperty("elements", out JsonElement elementsArr)
                && elementsArr.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in elementsArr.EnumerateArray())
                {
                    if (result.Count >= MaxHighlightedElements)
                    {
                        break;
                    }

                    if (item.ValueKind == JsonValueKind.Object
                        && item.TryGetProperty("element", out JsonElement elemRef)
                        && elemRef.ValueKind == JsonValueKind.Object
                        && elemRef.TryGetProperty("uniqueId", out JsonElement uidEl)
                        && uidEl.ValueKind == JsonValueKind.String)
                    {
                        string? uid = uidEl.GetString();
                        if (!string.IsNullOrWhiteSpace(uid) && seen.Add(uid!))
                        {
                            result.Add(uid!);
                        }
                    }
                }
            }

            return result;
        }
        catch (JsonException)
        {
            // Legacy or malformed journal JSON: fail quietly without throwing in UI history clicks.
            return Array.Empty<string>();
        }
    }

    private static string? TryGetFirstTextBlock(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (root.TryGetProperty("isError", out JsonElement isErr) && isErr.ValueKind == JsonValueKind.True)
        {
            return null;
        }

        if (!root.TryGetProperty("content", out JsonElement content) || content.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        foreach (JsonElement block in content.EnumerateArray())
        {
            if (block.ValueKind == JsonValueKind.Object
                && block.TryGetProperty("type", out JsonElement typeEl)
                && string.Equals(typeEl.GetString(), "text", StringComparison.Ordinal)
                && block.TryGetProperty("text", out JsonElement textEl)
                && textEl.ValueKind == JsonValueKind.String)
            {
                return textEl.GetString();
            }
        }

        return null;
    }

    private static void AppendUniqueIdsFromElementRefArray(JsonElement array, List<string> result, HashSet<string> seen)
    {
        foreach (JsonElement item in array.EnumerateArray())
        {
            if (result.Count >= MaxHighlightedElements)
            {
                break;
            }

            if (item.ValueKind == JsonValueKind.Object
                && item.TryGetProperty("uniqueId", out JsonElement uidEl)
                && uidEl.ValueKind == JsonValueKind.String)
            {
                string? uid = uidEl.GetString();
                if (!string.IsNullOrWhiteSpace(uid) && seen.Add(uid!))
                {
                    result.Add(uid!);
                }
            }
        }
    }
}
