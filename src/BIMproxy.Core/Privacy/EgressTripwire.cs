// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace BIMproxy.Core.Privacy;

/// <summary>
/// Last net of the egress filter (ADR 0016).
/// Scans the final JSON for known sensitive values the filter did not render, and replaces them by their alias.
/// A catch is a defect (a field without data class), never visible to the AI.
/// </summary>
internal static partial class EgressTripwire
{
    // Bounds the rate-limit memory against a flood of distinct property names.
    private const int MaxLoggedFields = 512;

    private static readonly ConcurrentDictionary<string, byte> LoggedFields = new(StringComparer.Ordinal);
    private static ILogger _logger = NullLogger.Instance;

    /// <summary>Sets the logger of the catches (the local BIMproxy log); null silences it.</summary>
    internal static void UseLogger(ILogger? logger) => Volatile.Write(ref _logger, logger ?? NullLogger.Instance);

    /// <summary>Forgets which fields were already logged (tests).</summary>
    internal static void ResetLogRateLimit() => LoggedFields.Clear();

    /// <summary>Logs that the tripwire itself failed (the response is replaced by the internal error).</summary>
    internal static void LogFailure(string exceptionType) => LogTripwireFailed(Volatile.Read(ref _logger), exceptionType);

    /// <summary>Scans the final JSON of a response. Returns the same instance when nothing is caught.</summary>
    internal static string Scan(
        string json,
        AliasTable aliases,
        ISet<string>? revealedAliases,
        ISet<string> exempt,
        Func<ISet<string>> schemaNames,
        out int catches)
    {
        catches = 0;
        if (aliases.Count == 0 || json.Length == 0)
        {
            return json;
        }

        MultiTermMatcher matcher = SensitiveTermReplacer.MatcherFor(aliases);
        if (matcher.TermCount == 0)
        {
            return json;
        }

        // Fast path: without a backslash the JSON text is its own decoded form, so one compiled scan is a superset
        // of the string scans. An accent or quote takes the exact path below.
        if (json.IndexOf('\\') < 0 && matcher.FindMatches(json).Count == 0)
        {
            return json;
        }

        using JsonDocument document = JsonDocument.Parse(json);
        var scan = new Walk(matcher, revealedAliases, exempt, schemaNames);
        scan.Find(document.RootElement);
        catches = scan.Catches;
        if (catches == 0)
        {
            return json;
        }

        using var buffer = new System.IO.MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            scan.Rebuild(document.RootElement, writer);
        }

        return System.Text.Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    /// <summary>Collects the property names of the types reachable from a contract (never rewritten by the tripwire).</summary>
    internal static HashSet<string> CollectSchemaNames(JsonTypeInfo? root)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        if (root is not null)
        {
            CollectNames(root.Options, root.Type, names, []);
        }

        return names;
    }

    private static void CollectNames(JsonSerializerOptions options, Type type, HashSet<string> names, HashSet<Type> seen)
    {
        if (!seen.Add(type))
        {
            return;
        }

        if (Nullable.GetUnderlyingType(type) is { } underlying)
        {
            CollectNames(options, underlying, names, seen);
            return;
        }

        if (type.IsArray)
        {
            CollectNames(options, type.GetElementType()!, names, seen);
            return;
        }

        if (type.IsGenericType)
        {
            foreach (Type argument in type.GetGenericArguments())
            {
                CollectNames(options, argument, names, seen);
            }
        }

        if (!options.TryGetTypeInfo(type, out JsonTypeInfo? info) || info.Kind != JsonTypeInfoKind.Object)
        {
            return;
        }

        foreach (JsonPropertyInfo property in info.Properties)
        {
            _ = names.Add(property.Name);
            CollectNames(options, property.PropertyType, names, seen);
        }
    }

    // The path is logged, never a value: non-contract segments are "*", a caught key is "[key]".
    private static string SafeSegment(string name)
    {
        if (name.Length == 0 || name[0] is < 'a' or > 'z')
        {
            return "*";
        }

        foreach (char c in name)
        {
            if (c >= 0x80 || !char.IsLetterOrDigit(c))
            {
                return "*";
            }
        }

        return name;
    }

    private static void LogCatch(string field, string alias)
    {
        if (LoggedFields.Count >= MaxLoggedFields || !LoggedFields.TryAdd(field, 0))
        {
            return;
        }

        LogTripwireCatch(Volatile.Read(ref _logger), field, alias);
    }

    [LoggerMessage(EventId = 2110, Level = LogLevel.Warning, Message = "Egress tripwire: a known sensitive value was found in field '{Field}' (no data class) and replaced by {Alias}. The field must be declared as a model text.")]
    private static partial void LogTripwireCatch(ILogger logger, string field, string alias);

    [LoggerMessage(EventId = 2111, Level = LogLevel.Error, Message = "Egress tripwire failed ({ExceptionType}); the response was replaced by the internal error.")]
    private static partial void LogTripwireFailed(ILogger logger, string exceptionType);

    private sealed class Walk
    {
        private readonly MultiTermMatcher _matcher;
        private readonly ISet<string>? _revealed;
        private readonly ISet<string> _exempt;
        private readonly Func<ISet<string>> _schemaNamesFactory;
        private readonly Dictionary<string, string?> _memo = new(StringComparer.Ordinal);
        private readonly List<string> _path = [];
        private ISet<string>? _schemaNames;

        public Walk(MultiTermMatcher matcher, ISet<string>? revealed, ISet<string> exempt, Func<ISet<string>> schemaNames)
        {
            _matcher = matcher;
            _revealed = revealed;
            _exempt = exempt;
            _schemaNamesFactory = schemaNames;
        }

        public int Catches { get; private set; }

        public void Find(JsonElement element)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.Object:
                    foreach (JsonProperty property in element.EnumerateObject())
                    {
                        string name = property.Name;
                        if (Resolve(name, isKey: true) is { } repairedKey)
                        {
                            Caught(name, repairedKey, "[key]");
                        }

                        _path.Add(SafeSegment(name));
                        Find(property.Value);
                        _path.RemoveAt(_path.Count - 1);
                    }

                    break;
                case JsonValueKind.Array:
                    foreach (JsonElement item in element.EnumerateArray())
                    {
                        Find(item);
                    }

                    break;
                case JsonValueKind.String:
                    string text = element.GetString()!;
                    if (Resolve(text, isKey: false) is { } repaired)
                    {
                        Caught(text, repaired, null);
                    }

                    break;
                default:
                    break;
            }
        }

        public void Rebuild(JsonElement element, Utf8JsonWriter writer)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.Object:
                    writer.WriteStartObject();
                    foreach (JsonProperty property in element.EnumerateObject())
                    {
                        string name = property.Name;
                        writer.WritePropertyName(Resolve(name, isKey: true) ?? name);
                        Rebuild(property.Value, writer);
                    }

                    writer.WriteEndObject();
                    break;
                case JsonValueKind.Array:
                    writer.WriteStartArray();
                    foreach (JsonElement item in element.EnumerateArray())
                    {
                        Rebuild(item, writer);
                    }

                    writer.WriteEndArray();
                    break;
                case JsonValueKind.String:
                    string text = element.GetString()!;
                    writer.WriteStringValue(Resolve(text, isKey: false) ?? text);
                    break;
                default:
                    element.WriteTo(writer);
                    break;
            }
        }

        private void Caught(string original, string repaired, string? lastSegment)
        {
            Catches++;
            string alias = "?";
            foreach (System.Text.RegularExpressions.Match token in AliasTable.FindAliasShapedTokens(repaired))
            {
                if (original.IndexOf(token.Value, StringComparison.Ordinal) < 0)
                {
                    alias = token.Value;
                    break;
                }
            }

            string field = "$." + string.Join(".", _path) + (lastSegment is null ? string.Empty : "." + lastSegment);
            LogCatch(field, alias);
        }

        // Repaired text, or null when left as is.
        private string? Resolve(string text, bool isKey)
        {
            if (text.Length == 0 || _exempt.Contains(text))
            {
                return null;
            }

            if (!_memo.TryGetValue(text, out string? repaired))
            {
                string replaced = _matcher.Replace(text, _revealed);
                repaired = string.Equals(replaced, text, StringComparison.Ordinal) ? null : replaced;
                _memo[text] = repaired;
            }

            if (repaired is not null && isKey && (_schemaNames ??= _schemaNamesFactory()).Contains(text))
            {
                return null;
            }

            return repaired;
        }
    }
}
