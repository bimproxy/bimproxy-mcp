// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;

namespace BIMproxy.Server.Resources;

/// <summary>
/// Resource subscriptions of one MCP session, and detection of model changes from the <c>modelVersion</c> of
/// responses.
/// </summary>
internal sealed class ResourceSubscriptions
{
    private readonly Lock _gate = new();
    private readonly HashSet<string> _uris = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _versionByDocument = new(StringComparer.Ordinal);

    /// <summary>Adds a subscription.</summary>
    public void Subscribe(string uri)
    {
        lock (_gate)
        {
            _ = _uris.Add(uri);
        }
    }

    /// <summary>Removes a subscription.</summary>
    public void Unsubscribe(string uri)
    {
        lock (_gate)
        {
            _ = _uris.Remove(uri);
        }
    }

    /// <summary>Observes a response envelope and returns the subscribed URIs to notify (empty when nothing changed).</summary>
    public IReadOnlyList<string> Observe(string? responseJson, bool allResources = false)
    {
        if (responseJson is null || !TryRead(responseJson, out string documentId, out bool isActive, out string version))
        {
            return [];
        }

        lock (_gate)
        {
            bool known = _versionByDocument.TryGetValue(documentId, out string? previous);
            _versionByDocument[documentId] = version;
            if (!known || string.Equals(previous, version, StringComparison.Ordinal))
            {
                return [];
            }

            string documentPrefix = BimproxyResources.DocumentPrefix + documentId + "/";
            IEnumerable<string> candidates = allResources
                ? BimproxyResources.All.SelectMany(d => isActive
                    ? new[] { BimproxyResources.ActivePrefix + d.Name, documentPrefix + d.Name }
                    : new[] { documentPrefix + d.Name })
                : _uris;
            return candidates
                .Where(u => u.StartsWith(documentPrefix, StringComparison.Ordinal)
                    || (isActive && u.StartsWith(BimproxyResources.ActivePrefix, StringComparison.Ordinal)))
                .ToList();
        }
    }

    private static bool TryRead(string responseJson, out string documentId, out bool isActive, out string version)
    {
        documentId = string.Empty;
        isActive = false;
        version = string.Empty;
        try
        {
            using JsonDocument document = JsonDocument.Parse(responseJson);
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("modelVersion", out JsonElement versionElement)
                || versionElement.ValueKind != JsonValueKind.String
                || !root.TryGetProperty("document", out JsonElement reference)
                || reference.ValueKind != JsonValueKind.Object
                || !reference.TryGetProperty("documentId", out JsonElement id)
                || id.ValueKind != JsonValueKind.String)
            {
                return false;
            }

            documentId = id.GetString() ?? string.Empty;
            version = versionElement.GetString() ?? string.Empty;
            isActive = reference.TryGetProperty("isActive", out JsonElement active) && active.ValueKind == JsonValueKind.True;
            return documentId.Length > 0 && version.Length > 0;
        }
        catch (JsonException)
        {
            // Not a JSON envelope (an image block or a plain text): nothing to observe.
            return false;
        }
    }
}
