// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Text.Json;

namespace BIMproxy.Core.Updates;

/// <summary>
/// The one address BIMproxy may contact, and only when the user turned the update notice on (ADR 0029). Everything here is
/// fixed: no address is ever read from a response, a setting or a tool argument.
/// </summary>
public static class UpdateEndpoint
{
    /// <summary>The public GitHub API address of the latest published release (drafts and pre-releases are never "latest").</summary>
    public const string LatestReleaseApi = "https://api.github.com/repos/bimproxy/bimproxy-mcp/releases/latest";

    /// <summary>The fixed host of <see cref="LatestReleaseApi"/>; a response from any other host is refused.</summary>
    public const string ApiHost = "api.github.com";

    /// <summary>The user agent GitHub requires: the product name only, no version, no system details.</summary>
    public const string UserAgent = "BIMproxy";

    /// <summary>Largest response read; a larger one is refused (a release page is a few kilobytes).</summary>
    public const int MaxResponseBytes = 256 * 1024;

    /// <summary>Time allowed for the whole request.</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Builds the release page address the user opens: a constant prefix and a version that passed
    /// <see cref="ReleaseVersion.TryParseTag"/>, so the link cannot be steered by the response.
    /// </summary>
    /// <param name="version">A validated release version.</param>
    /// <returns>The release page address.</returns>
    public static string ReleasePage(ReleaseVersion version)
    {
        if (version is null)
        {
            throw new ArgumentNullException(nameof(version));
        }

        return "https://github.com/bimproxy/bimproxy-mcp/releases/tag/v" + version;
    }

    /// <summary>
    /// Reads the version of the latest release from the GitHub API answer. Only <c>tag_name</c>, <c>draft</c> and
    /// <c>prerelease</c> are read; a draft, a pre-release or a tag that is not a plain version is refused. Never throws.
    /// </summary>
    /// <param name="json">The response body.</param>
    /// <param name="version">The release version when the answer is valid.</param>
    /// <returns>True when a valid release version was read.</returns>
    public static bool TryReadLatest(string? json, out ReleaseVersion? version)
    {
        version = null;
        if (string.IsNullOrEmpty(json) || json!.Length > MaxResponseBytes)
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 16 });
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || IsTrue(root, "draft")
                || IsTrue(root, "prerelease")
                || !root.TryGetProperty("tag_name", out JsonElement tag)
                || tag.ValueKind != JsonValueKind.String)
            {
                return false;
            }

            return ReleaseVersion.TryParseTag(tag.GetString(), out version);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool IsTrue(JsonElement root, string name) =>
        root.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.True;
}
