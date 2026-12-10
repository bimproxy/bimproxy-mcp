// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;

namespace BIMproxy.Server.Tools;

/// <summary>
/// Detects, for one MCP session, that the active Revit document changed since the previous call, and adds the
/// <c>active_document_changed</c> warning to the response that reveals it.
/// </summary>
internal sealed class ActiveDocumentWatch
{
    /// <summary>Code of the warning.</summary>
    public const string WarningCode = "active_document_changed";

    private static readonly Regex SafeDocumentId = new("^[0-9A-Za-z_-]{1,64}$", RegexOptions.CultureInvariant);

    private readonly Lock _gate = new();
    private string? _lastActiveDocumentId;

    /// <summary>
    /// Gets the id of the active document at the last observation of this session, or null before the first one.
    /// </summary>
    public string? LastActiveDocumentId
    {
        get
        {
            lock (_gate)
            {
                return _lastActiveDocumentId;
            }
        }
    }

    /// <summary>Records the active document found by a direct check (the new baseline of this session).</summary>
    public void Observe(string activeDocumentId)
    {
        ArgumentNullException.ThrowIfNull(activeDocumentId);
        lock (_gate)
        {
            _lastActiveDocumentId = activeDocumentId;
        }
    }

    /// <summary>Observes a successful tool response and adds the warning when the active document changed.</summary>
    /// <returns>The response with the warning added, or null when it must be sent unchanged</returns>
    public string? Annotate(string responseJson)
    {
        ArgumentNullException.ThrowIfNull(responseJson);

        string? activeId = TryReadActiveDocumentId(responseJson);
        if (activeId is null)
        {
            return null;
        }

        string? previous;
        lock (_gate)
        {
            previous = _lastActiveDocumentId;
            _lastActiveDocumentId = activeId;
        }

        if (previous is null || string.Equals(previous, activeId, StringComparison.Ordinal))
        {
            return null;
        }

        return AddWarning(responseJson, activeId);
    }

    /// <summary>Reads the active document id from a <c>list_documents</c> result, or null when it cannot be told.</summary>
    /// <returns>The id of the active document, or null</returns>
    internal static string? TryReadActiveDocumentFromList(Contracts.Ipc.ToolCallResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (result.IsError || result.Content.Count == 0 || string.IsNullOrWhiteSpace(result.Content[0].Text))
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
                foreach (JsonElement item in items.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.Object
                        && item.TryGetProperty("isActive", out JsonElement isActive)
                        && isActive.ValueKind == JsonValueKind.True
                        && item.TryGetProperty("documentId", out JsonElement id)
                        && id.ValueKind == JsonValueKind.String
                        && id.GetString() is { } value
                        && SafeDocumentId.IsMatch(value))
                    {
                        return value;
                    }
                }
            }
        }
        catch (JsonException)
        {
            // Not a JSON envelope: the check cannot tell, the write goes on.
        }

        return null;
    }

    private static string? TryReadActiveDocumentId(string responseJson)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(responseJson);
            if (document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("document", out JsonElement reference)
                && reference.ValueKind == JsonValueKind.Object
                && reference.TryGetProperty("isActive", out JsonElement isActive)
                && isActive.ValueKind == JsonValueKind.True
                && reference.TryGetProperty("documentId", out JsonElement id)
                && id.ValueKind == JsonValueKind.String
                && id.GetString() is { } value
                && SafeDocumentId.IsMatch(value))
            {
                return value;
            }
        }
        catch (JsonException)
        {
            // Not a JSON envelope (should not happen): nothing to observe, the response is sent as it is.
        }

        return null;
    }

    private static string? AddWarning(string responseJson, string activeId)
    {
        if (JsonNode.Parse(responseJson) is not JsonObject root)
        {
            return null;
        }

        JsonArray warnings = root["warnings"] as JsonArray ?? [];
        root["warnings"] = warnings;
        warnings.Add(new JsonObject
        {
            ["code"] = WarningCode,
            ["message"] =
                "The user changed the active Revit document since your previous call: the active document is now the one with documentId '" + activeId + "'. " +
                "Calls without 'documentId' target it. Re-read what you rely on and pass 'documentId' explicitly to keep working on another document.",
        });

        return root.ToJsonString();
    }
}
