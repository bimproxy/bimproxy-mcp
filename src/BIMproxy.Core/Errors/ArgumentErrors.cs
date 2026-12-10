// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Text.RegularExpressions;
using BIMproxy.Contracts.Responses;
using BIMproxy.Core.Privacy;

namespace BIMproxy.Core.Errors;

/// <summary>
/// Builds the <c>invalid_arguments</c> error of a tool call whose arguments could not be read: it names the argument and
/// the type it expects, so the AI fixes the call in one turn. Values are never echoed (they may hold model text); only the
/// names of the contract and the JSON kinds are.
/// </summary>
public static class ArgumentErrors
{
    private static readonly Regex Segment = new(@"\.([^.\[\]]+)|\[(\d+)\]", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex Identifier = new("^[A-Za-z0-9_]{1,64}$", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex PointSentence = new(@"^(?<sentence>A point is [^|]*?\.)(?:\s*Path:.*)?$", RegexOptions.CultureInvariant | RegexOptions.Compiled | RegexOptions.Singleline);
    private static readonly Regex Missing = new(@"required properties[^:]*:\s*(?<names>.+?)\.?\s*(Path:|$)", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>Describes why <paramref name="arguments"/> could not be read as the request of a tool.</summary>
    /// <param name="exception">The JSON error.</param>
    /// <param name="arguments">The arguments as received.</param>
    /// <param name="typeInfo">Type info of the request record.</param>
    /// <param name="toolName">Name of the tool.</param>
    /// <returns>The error to throw.</returns>
    public static BimproxyException Describe(JsonException exception, JsonElement arguments, JsonTypeInfo typeInfo, string toolName)
    {
        string path = exception.Path ?? "$";
        string schemaHint = "The input schema of '" + toolName + "' (describe_tool) lists every argument.";
        IReadOnlyDictionary<string, Contracts.Model.ModelText> details = ErrorDetails.Technical(("path", path));

        Match missing = Missing.Match(exception.Message ?? string.Empty);
        if (missing.Success)
        {
            string names = string.Join(", ", missing.Groups["names"].Value.Split(',').Select(n => n.Trim().Trim('\'')).Where(n => Identifier.IsMatch(n)));
            if (names.Length > 0)
            {
                return new BimproxyException(ErrorCodes.InvalidArguments, "Missing required argument(s): " + names + ".", "Add them and retry. " + schemaHint, details);
            }
        }

        string display = DisplayPath(path);
        Match point = PointSentence.Match(exception.Message ?? string.Empty);
        if (point.Success)
        {
            // A point converter wrote its own sentence (the accepted forms): it says more than "expected object, got object".
            string sentence = point.Groups["sentence"].Value;
            return new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Argument '" + display + "' is not a valid point. " + sentence,
                "Resend '" + display + "' in one of those forms. " + schemaHint,
                details);
        }

        (Type? expected, bool known) = Walk(path, typeInfo, out bool propertyNotFound, out string? unknownName);
        if (propertyNotFound)
        {
            string valid = string.Join(", ", typeInfo.Properties.Select(p => p.Name).Take(40));
            string named = unknownName is not null && Identifier.IsMatch(unknownName) ? " '" + unknownName + "'" : string.Empty;
            return new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Unknown argument" + named + ".",
                "Remove it, or use one of: " + valid + ". " + schemaHint,
                details);
        }

        string? expectedName = known && expected is not null ? JsonTypeName(expected) : null;
        string got = KindAt(arguments, path);
        string message = expectedName is null
            ? "Argument '" + display + "' has an invalid value."
            : "Argument '" + display + "' has the wrong type: expected " + expectedName + ", got " + got + ".";
        string hint = expectedName is null
            ? "Fix '" + display + "' and retry. " + schemaHint
            : "Resend '" + display + "' as a JSON " + expectedName + " (not " + got + "). " + schemaHint;
        return new BimproxyException(
            ErrorCodes.InvalidArguments,
            message,
            hint,
            expectedName is null
                ? details
                : ErrorDetails.Technical(("path", path), ("expected", expectedName), ("got", got)));
    }

    private static string DisplayPath(string path) => path.StartsWith("$.", StringComparison.Ordinal) ? path.Substring(2) : path == "$" ? "arguments" : path;

    private static (Type? Type, bool Known) Walk(string path, JsonTypeInfo root, out bool propertyNotFound, out string? unknownName)
    {
        propertyNotFound = false;
        unknownName = null;
        JsonTypeInfo current = root;
        Type? type = root.Type;
        bool known = true;
        foreach (Match match in Segment.Matches(path))
        {
            if (match.Groups[1].Success)
            {
                if (current.Kind != JsonTypeInfoKind.Object)
                {
                    return (type, false);
                }

                JsonPropertyInfo? property = current.Properties.FirstOrDefault(p => string.Equals(p.Name, match.Groups[1].Value, StringComparison.OrdinalIgnoreCase));
                if (property is null)
                {
                    propertyNotFound = true;
                    unknownName = match.Groups[1].Value;
                    return (null, false);
                }

                type = property.PropertyType;
                known = property.CustomConverter is null;
                if (!TryTypeInfo(current.Options, type, out JsonTypeInfo? next))
                {
                    return (type, known);
                }

                current = next!;
            }
            else
            {
                Type? element = ElementType(type);
                if (element is null)
                {
                    return (type, false);
                }

                type = element;
                known = true;
                if (!TryTypeInfo(current.Options, type, out JsonTypeInfo? next))
                {
                    return (type, known);
                }

                current = next!;
            }
        }

        return (type, known);
    }

    private static bool TryTypeInfo(JsonSerializerOptions options, Type? type, out JsonTypeInfo? info)
    {
        info = null;
        if (type is null)
        {
            return false;
        }

        try
        {
            info = options.GetTypeInfo(Nullable.GetUnderlyingType(type) ?? type);
            return true;
        }
        catch (NotSupportedException)
        {
            // Not registered in the source-generated context: the type is still named, only the walk stops.
            return false;
        }
    }

    private static Type? ElementType(Type? type)
    {
        if (type is null)
        {
            return null;
        }

        if (type.IsArray)
        {
            return type.GetElementType();
        }

        return type.IsGenericType && typeof(IEnumerable).IsAssignableFrom(type) ? type.GetGenericArguments()[0] : null;
    }

    private static string JsonTypeName(Type type)
    {
        Type t = Nullable.GetUnderlyingType(type) ?? type;
        if (t == typeof(bool))
        {
            return "boolean";
        }

        if (t == typeof(string))
        {
            return "string";
        }

        if (t == typeof(int) || t == typeof(long) || t == typeof(short) || t == typeof(byte) || t == typeof(uint) || t == typeof(ulong) || t == typeof(ushort))
        {
            return "integer";
        }

        if (t == typeof(double) || t == typeof(float) || t == typeof(decimal))
        {
            return "number";
        }

        if (t.IsEnum)
        {
            return "string (one of: " + string.Join(", ", Enum.GetNames(t).Select(ToCamel)) + ")";
        }

        if (t != typeof(string) && typeof(IEnumerable).IsAssignableFrom(t) && !typeof(IDictionary).IsAssignableFrom(t))
        {
            return "array";
        }

        return "object";
    }

    private static string ToCamel(string name) => name.Length == 0 ? name : char.ToLowerInvariant(name[0]).ToString() + name.Substring(1);

    private static string KindAt(JsonElement root, string path)
    {
        JsonElement current = root;
        foreach (Match match in Segment.Matches(path))
        {
            if (match.Groups[1].Success)
            {
                if (current.ValueKind != JsonValueKind.Object)
                {
                    return "an invalid value";
                }

                bool found = false;
                foreach (JsonProperty property in current.EnumerateObject())
                {
                    if (string.Equals(property.Name, match.Groups[1].Value, StringComparison.OrdinalIgnoreCase))
                    {
                        current = property.Value;
                        found = true;
                        break;
                    }
                }

                if (!found)
                {
                    return "nothing";
                }
            }
            else
            {
                int index = int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
                if (current.ValueKind != JsonValueKind.Array || index >= current.GetArrayLength())
                {
                    return "an invalid value";
                }

                current = current[index];
            }
        }

        return current.ValueKind switch
        {
            JsonValueKind.String => "string",
            JsonValueKind.Number => "number",
            JsonValueKind.True or JsonValueKind.False => "boolean",
            JsonValueKind.Null => "null",
            JsonValueKind.Array => "array",
            JsonValueKind.Object => "object",
            _ => "an invalid value",
        };
    }
}
