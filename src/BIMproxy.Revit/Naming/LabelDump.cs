// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using Autodesk.Revit.ApplicationServices;

namespace BIMproxy.Revit.Naming;

/// <summary>Serialized Revit label snapshot for one language (embedded in <c>Naming/Labels/*.json</c>).</summary>
internal sealed record LabelDump(
    string Language,
    string RevitLanguage,
    string RevitVersion,
    Dictionary<string, string> Categories,
    Dictionary<string, string> Parameters);

/// <summary>Source-generated JSON metadata for embedded and dumped label files.</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(LabelDump))]
internal sealed partial class LabelDumpJsonContext : JsonSerializerContext;

/// <summary>Loads embedded EN/FR Revit label tables from assembly resources.</summary>
internal static class EmbeddedLabels
{
    private const string ResourcePrefix = "BIMproxy.Revit.Naming.Labels.";

    /// <summary>Loads all embedded language snapshots.</summary>
    /// <returns>The loaded snapshots, ordered by language code.</returns>
    public static IReadOnlyList<LabelDump> LoadAll()
    {
        Assembly assembly = typeof(EmbeddedLabels).Assembly;
        string[] names = assembly.GetManifestResourceNames();
        Array.Sort(names, StringComparer.Ordinal);

        var dumps = new List<LabelDump>();
        foreach (string resourceName in names)
        {
            if (!resourceName.StartsWith(ResourcePrefix, StringComparison.Ordinal)
                || !resourceName.EndsWith(".json", StringComparison.Ordinal))
            {
                continue;
            }

            using Stream? stream = assembly.GetManifestResourceStream(resourceName);
            if (stream is null)
            {
                continue;
            }

            LabelDump? dump = JsonSerializer.Deserialize(stream, LabelDumpJsonContext.Default.LabelDump);
            if (dump is not null && !string.IsNullOrWhiteSpace(dump.Language))
            {
                dumps.Add(dump);
            }
        }

        return dumps;
    }

    /// <summary>Maps a Revit <c>LanguageType</c> to a short language code.</summary>
    /// <param name="language">The Revit session language.</param>
    /// <returns>A short BCP-47-like code (e.g. <c>en</c>, <c>fr</c>).</returns>
    public static string ToLanguageCode(LanguageType language) => language switch
    {
        LanguageType.English_USA or LanguageType.English_GB => "en",
        LanguageType.French => "fr",
        LanguageType.German => "de",
        LanguageType.Spanish => "es",
        LanguageType.Italian => "it",
        LanguageType.Dutch => "nl",
        LanguageType.Chinese_Simplified => "zh-Hans",
        LanguageType.Chinese_Traditional => "zh-Hant",
        LanguageType.Japanese => "ja",
        LanguageType.Korean => "ko",
        LanguageType.Russian => "ru",
        LanguageType.Czech => "cs",
        LanguageType.Polish => "pl",
        LanguageType.Hungarian => "hu",
        LanguageType.Brazilian_Portuguese => "pt-BR",
        _ => "unknown",
    };

    /// <summary>Returns all values of an enum across net48 (Revit 2024) and modern .NET (Revit 2025-2027).</summary>
    public static TEnum[] GetEnumValues<TEnum>()
        where TEnum : struct, Enum
    {
#pragma warning disable CA2263 // Generic Enum.GetValues<T>() is unavailable on net48 (Revit 2024 target).
        return (TEnum[])Enum.GetValues(typeof(TEnum));
#pragma warning restore CA2263
    }
}
