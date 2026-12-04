// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BIMproxy.Core.Updates;

/// <summary>
/// The update notice file <c>%LOCALAPPDATA%\BIMproxy\updates.json</c> (ADR 0029): the user's choice and what the last check found.
/// <c>{ "notify": true, "lastCheckUtc": "2026-12-04T09:00:00Z", "latestVersion": "0.2.0", "dismissedVersion": "0.2.0", "etag": "W/\"...\"" }</c>.
/// <c>notify</c> absent means the user never chose: nothing is checked. The setup writes <c>{ "notify": true|false }</c>.
/// </summary>
/// <param name="Notify">The user's choice; null when never asked (treated as off).</param>
/// <param name="LastCheckUtc">When the last answer was received (success only).</param>
/// <param name="LatestVersion">The latest release version found, as validated text.</param>
/// <param name="DismissedVersion">The version whose notice the user closed with "Later".</param>
/// <param name="ETag">The entity tag of the last answer, sent back so that an unchanged answer costs nothing.</param>
public sealed record UpdateNoticeState(
    bool? Notify = null,
    DateTimeOffset? LastCheckUtc = null,
    string? LatestVersion = null,
    string? DismissedVersion = null,
    string? ETag = null)
{
    /// <summary>Maximum size of the file.</summary>
    public const int MaxFileBytes = 16 * 1024;

    /// <summary>Gets the empty state (never chosen, never checked).</summary>
    public static UpdateNoticeState Empty { get; } = new();

    /// <summary>Gets the default file path.</summary>
    public static string DefaultPath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "BIMproxy",
        "updates.json");

    /// <summary>Gets a value indicating whether the user turned the notice on.</summary>
    public bool IsOn => Notify == true;

    /// <summary>Gets the latest version found, when it is valid.</summary>
    public ReleaseVersion? Latest => ReleaseVersion.TryParseTag(LatestVersion, out ReleaseVersion? version) ? version : null;

    /// <summary>Loads the state; a missing, oversized or damaged file gives <see cref="Empty"/>. Never throws.</summary>
    /// <param name="path">The file path.</param>
    /// <returns>The state.</returns>
    public static UpdateNoticeState Load(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length > MaxFileBytes)
            {
                return Empty;
            }

            return Parse(File.ReadAllText(path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return Empty;
        }
    }

    /// <summary>Parses the file text; invalid parts are dropped. Never throws.</summary>
    /// <param name="json">The JSON text.</param>
    /// <returns>The state.</returns>
    public static UpdateNoticeState Parse(string? json)
    {
        UpdateNoticeFile? file;
        try
        {
            file = JsonSerializer.Deserialize(json ?? string.Empty, UpdateNoticeJsonContext.Default.UpdateNoticeFile);
        }
        catch (JsonException)
        {
            return Empty;
        }

        if (file is null)
        {
            return Empty;
        }

        DateTimeOffset? lastCheck = DateTimeOffset.TryParse(
            file.LastCheckUtc,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out DateTimeOffset parsed)
            ? parsed
            : null;
        return new UpdateNoticeState(
            file.Notify,
            lastCheck,
            ReleaseVersion.TryParseTag(file.LatestVersion, out ReleaseVersion? latest) ? latest!.ToString() : null,
            ReleaseVersion.TryParseTag(file.DismissedVersion, out ReleaseVersion? dismissed) ? dismissed!.ToString() : null,
            IsValidETag(file.ETag) ? file.ETag : null);
    }

    /// <summary>Gets a value indicating whether an entity tag is safe to send back (printable ASCII, short).</summary>
    /// <param name="etag">The entity tag.</param>
    /// <returns>True when valid.</returns>
    public static bool IsValidETag(string? etag)
    {
        if (etag is null || etag.Length is 0 or > 200)
        {
            return false;
        }

        foreach (char c in etag)
        {
            if (c < 0x21 || c > 0x7E)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Writes the state (whole file replaced at once); returns false on I/O failure.</summary>
    /// <param name="path">The file path.</param>
    /// <returns>True when saved.</returns>
    public bool TrySave(string path)
    {
        string temporary = path + ".tmp";
        try
        {
            string? directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
            {
                _ = Directory.CreateDirectory(directory!);
            }

            var file = new UpdateNoticeFile(
                Notify,
                LastCheckUtc?.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
                LatestVersion,
                DismissedVersion,
                ETag);
            string json = JsonSerializer.Serialize(file, UpdateNoticeJsonContext.Default.UpdateNoticeFile);
            File.WriteAllText(temporary, json + "\n", new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            if (File.Exists(path))
            {
                File.Replace(temporary, path, destinationBackupFileName: null);
            }
            else
            {
                File.Move(temporary, path);
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            try
            {
                File.Delete(temporary);
            }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
            {
                // Best effort: a stale temporary file is replaced by the next save.
            }

            return false;
        }
    }
}

internal sealed record UpdateNoticeFile(
    bool? Notify,
    string? LastCheckUtc = null,
    string? LatestVersion = null,
    string? DismissedVersion = null,
    [property: JsonPropertyName("etag")] string? ETag = null);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = true,
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true)]
[JsonSerializable(typeof(UpdateNoticeFile))]
internal sealed partial class UpdateNoticeJsonContext : JsonSerializerContext;
