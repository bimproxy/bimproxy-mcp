// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BIMproxy.Core.Presentation;

/// <summary>Pages of the BIMproxy window.</summary>
public enum ExpandedPage
{
    /// <summary>What needs the user, the action in progress, the connection, the protections in force, the last actions.</summary>
    Status,

    /// <summary>Audit journal history (master-detail).</summary>
    History,

    /// <summary>Settings and their sub-pages.</summary>
    Settings,
}

/// <summary>
/// Persisted per-user UI preferences stored in <c>%LOCALAPPDATA%\BIMproxy\ui.json</c>:
/// expanded window size/position, mode and selected page. An older file still loads: a page that no longer exists opens Status, and the
/// former <c>showPill</c> and notifications values are read and ignored (notifications are always shown).
/// </summary>
public sealed record UiPreferences(
    double? WindowLeft,
    double? WindowTop,
    double WindowWidth,
    double WindowHeight,
    bool IsExpanded,
    ExpandedPage SelectedPage,
    bool NotificationsEnabled)
{
    /// <summary>Minimum width of the expanded window (docs/ui-design.md §5).</summary>
    public const double MinWindowWidth = 900;

    /// <summary>Minimum height of the expanded window (docs/ui-design.md §5).</summary>
    public const double MinWindowHeight = 560;

    /// <summary>Default width of the expanded window.</summary>
    public const double DefaultWindowWidth = 1040;

    /// <summary>Default height of the expanded window.</summary>
    public const double DefaultWindowHeight = 680;

    /// <summary>Maximum allowed file size in bytes when reading <c>ui.json</c>.</summary>
    public const int MaxFileBytes = 64 * 1024;

    /// <summary>Gets the default preferences.</summary>
    public static UiPreferences Default { get; } = new(
        WindowLeft: null,
        WindowTop: null,
        WindowWidth: DefaultWindowWidth,
        WindowHeight: DefaultWindowHeight,
        IsExpanded: false,
        SelectedPage: ExpandedPage.Status,
        NotificationsEnabled: true);

    /// <summary>Gets the default path (<c>%LOCALAPPDATA%\BIMproxy\ui.json</c>).</summary>
    public static string DefaultPath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "BIMproxy",
        "ui.json");

    /// <summary>Loads preferences from disk; returns <see cref="Default"/> when missing, oversized, or invalid.</summary>
    /// <param name="path">File path.</param>
    /// <returns>The loaded preferences.</returns>
    public static UiPreferences Load(string path)
    {
        if (path is null)
        {
            throw new ArgumentNullException(nameof(path));
        }

        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length > MaxFileBytes)
            {
                return Default;
            }

            string json = File.ReadAllText(path, Encoding.UTF8);
            return Parse(json);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Default;
        }
    }

    /// <summary>Parses preferences from JSON; never throws.</summary>
    /// <param name="json">JSON text.</param>
    /// <returns>Validated preferences.</returns>
    public static UiPreferences Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return Default;
        }

        UiPreferencesDto? dto;
        try
        {
            dto = JsonSerializer.Deserialize(json!, UiPreferencesJsonContext.Default.UiPreferencesDto);
        }
        catch (JsonException)
        {
            return Default;
        }

        if (dto is null)
        {
            return Default;
        }

        double width = IsFinite(dto.WindowWidth) ? Math.Max(MinWindowWidth, dto.WindowWidth!.Value) : DefaultWindowWidth;
        double height = IsFinite(dto.WindowHeight) ? Math.Max(MinWindowHeight, dto.WindowHeight!.Value) : DefaultWindowHeight;
        double? left = IsFinite(dto.WindowLeft) ? dto.WindowLeft : null;
        double? top = IsFinite(dto.WindowTop) ? dto.WindowTop : null;
        // A page of an older version (Activity, Approvals), an unknown name or a number: the window opens on Status.
        ExpandedPage page = dto.SelectedPage is { Length: > 0 } name
            && char.IsLetter(name[0])
            && Enum.TryParse(name, ignoreCase: true, out ExpandedPage parsed)
            && Enum.IsDefined(typeof(ExpandedPage), parsed)
            ? parsed
            : ExpandedPage.Status;

        return new UiPreferences(
            left,
            top,
            width,
            height,
            dto.IsExpanded ?? false,
            page,
            dto.NotificationsEnabled ?? true);
    }

    /// <summary>Serializes preferences to JSON.</summary>
    /// <returns>Indented JSON string.</returns>
    public string ToJson()
    {
        var dto = new UiPreferencesDto(
            WindowLeft,
            WindowTop,
            Math.Max(MinWindowWidth, WindowWidth),
            Math.Max(MinWindowHeight, WindowHeight),
            IsExpanded,
            SelectedPage.ToString(),
            NotificationsEnabled);
        return JsonSerializer.Serialize(dto, UiPreferencesJsonContext.Default.UiPreferencesDto);
    }

    /// <summary>Saves preferences to disk; returns false instead of throwing if the file cannot be written.</summary>
    /// <param name="path">Target file path.</param>
    /// <returns>True on success; false on I/O or permission error.</returns>
    public bool TrySave(string path)
    {
        if (path is null)
        {
            throw new ArgumentNullException(nameof(path));
        }

        try
        {
            string? directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            File.WriteAllText(path, ToJson() + "\n", new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool IsFinite(double? value) =>
        value is { } v && !double.IsNaN(v) && !double.IsInfinity(v);
}

internal sealed record UiPreferencesDto(
    double? WindowLeft,
    double? WindowTop,
    double? WindowWidth,
    double? WindowHeight,
    bool? IsExpanded,
    string? SelectedPage,
    bool? NotificationsEnabled);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    WriteIndented = true,
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true)]
[JsonSerializable(typeof(UiPreferencesDto))]
internal sealed partial class UiPreferencesJsonContext : JsonSerializerContext;
