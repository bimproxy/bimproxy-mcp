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
using BIMproxy.Contracts.Tools.Links;
using BIMproxy.Core.Privacy;

namespace BIMproxy.Core.Errors;

/// <summary>
/// Builds the <c>invalid_arguments</c> error of a tool call whose arguments could not be read: it names the argument
/// and the type it expects, so the AI fixes the call in one turn.
/// </summary>
public static class ArgumentErrors
{
    private static readonly Regex Segment = new(@"\.([^.\[\]]+)|\[(\d+)\]", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex Identifier = new("^[A-Za-z0-9_]{1,64}$", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex PointSentence = new(@"^(?<sentence>A point is [^|]*?\.)(?:\s*Path:.*)?$", RegexOptions.CultureInvariant | RegexOptions.Compiled | RegexOptions.Singleline);

    /// <summary>Describes why <paramref name="arguments"/> could not be read as the request of a tool.</summary>
    public static BimproxyException Describe(JsonException exception, JsonElement arguments, JsonTypeInfo typeInfo, string toolName)
    {
        string path = exception.Path ?? "$";
        string schemaHint = "The input schema of '" + toolName + "' (describe_tool) lists every argument.";
        IReadOnlyDictionary<string, Contracts.Model.ModelText> details = ErrorDetails.Technical(("path", path));

        // Decided from contract and arguments, never from the framework message wording (it changes between releases).
        string[] missing = MissingRequired(arguments, path, typeInfo);
        if (missing.Length > 0)
        {
            return new BimproxyException(ErrorCodes.InvalidArguments, "Missing required argument(s): " + string.Join(", ", missing) + ".", "Add them and retry. " + schemaHint, details);
        }

        string display = DisplayPath(path);
        Match point = PointSentence.Match(exception.Message ?? string.Empty);
        if (point.Success)
        {
            // A point converter wrote its own sentence: it says more than "expected object, got object".
            string sentence = point.Groups["sentence"].Value;
            return new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Argument '" + display + "' is not a valid point. " + sentence,
                "Resend '" + display + "' in one of those forms. " + schemaHint,
                details);
        }

        (Type? expected, bool known) = Walk(path, typeInfo, out bool propertyNotFound, out string? unknownName);
        if (propertyNotFound && string.Equals(path, "$." + LinkedElements.ArgumentName, StringComparison.OrdinalIgnoreCase))
        {
            return new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'" + toolName + "' works on the host model only: elements of a linked model are read-only and its ids are not ids of the host.",
                "Read linked elements with query_elements, get_element, get_parameters, get_element_geometry or find_clashes; to change them, open the linked model itself.",
                details);
        }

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

    /// <summary>
    /// Reads the arguments of a tool, taking a top-level array, object or number sent as JSON text (some clients encode
    /// values that way) as the value it holds; any other error is described by <see cref="Describe"/>.
    /// </summary>
    public static T? Read<T>(JsonElement arguments, JsonTypeInfo<T> typeInfo, string toolName)
    {
        JsonElement current = arguments;
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                return current.Deserialize(typeInfo);
            }
            catch (JsonException ex)
            {
                if (attempt < 16 && TryUnwrapText(ex.Path, current, typeInfo, out JsonElement unwrapped))
                {
                    current = unwrapped;
                    continue;
                }

                throw Describe(ex, arguments, typeInfo, toolName);
            }
        }
    }

    private static bool TryUnwrapText(string? path, JsonElement arguments, JsonTypeInfo typeInfo, out JsonElement unwrapped)
    {
        unwrapped = default;
        if (path is null || arguments.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        Match top = Regex.Match(path, @"^\$\.([^.\[\]]+)$", RegexOptions.CultureInvariant);
        if (!top.Success || !TryElementAt(arguments, path, out JsonElement value) || value.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        (Type? expected, bool known) = Walk(path, typeInfo, out bool propertyNotFound, out _);
        string? expectedName = known && !propertyNotFound && expected is not null ? JsonTypeName(expected) : null;
        string text = value.GetString()!.Trim();
        JsonValueKind wanted = expectedName switch
        {
            "array" => JsonValueKind.Array,
            "object" => JsonValueKind.Object,
            "number" or "integer" => JsonValueKind.Number,
            _ => JsonValueKind.Undefined,
        };
        bool shaped = wanted == JsonValueKind.Number
            ? text.Length > 0
            : text.Length >= 2 && text[0] == (wanted == JsonValueKind.Array ? '[' : '{');
        if (wanted == JsonValueKind.Undefined || !shaped)
        {
            return false;
        }

        JsonElement inner;
        try
        {
            using JsonDocument parsed = JsonDocument.Parse(text);
            if (parsed.RootElement.ValueKind != wanted)
            {
                return false;
            }

            inner = parsed.RootElement.Clone();
        }
        catch (JsonException)
        {
            return false;
        }

        var buffer = new System.IO.MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            foreach (JsonProperty property in arguments.EnumerateObject())
            {
                writer.WritePropertyName(property.Name);
                if (string.Equals(property.Name, top.Groups[1].Value, StringComparison.OrdinalIgnoreCase))
                {
                    inner.WriteTo(writer);
                }
                else
                {
                    property.Value.WriteTo(writer);
                }
            }

            writer.WriteEndObject();
        }

        using JsonDocument rebuilt = JsonDocument.Parse(buffer.ToArray());
        unwrapped = rebuilt.RootElement.Clone();
        return true;
    }

    private static string[] MissingRequired(JsonElement arguments, string path, JsonTypeInfo root)
    {
        if (!TryElementAt(arguments, path, out JsonElement element) || element.ValueKind != JsonValueKind.Object)
        {
            return Array.Empty<string>();
        }

        JsonTypeInfo? info = TypeInfoAt(path, root);
        if (info is null || info.Kind != JsonTypeInfoKind.Object)
        {
            return Array.Empty<string>();
        }

        var present = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (JsonProperty property in element.EnumerateObject())
        {
            present.Add(property.Name);
        }

        return info.Properties.Where(p => p.IsRequired && !present.Contains(p.Name) && Identifier.IsMatch(p.Name)).Select(p => p.Name).ToArray();
    }

    private static JsonTypeInfo? TypeInfoAt(string path, JsonTypeInfo root)
    {
        JsonTypeInfo current = root;
        Type? type = root.Type;
        foreach (Match match in Segment.Matches(path))
        {
            if (match.Groups[1].Success)
            {
                JsonPropertyInfo? property = current.Kind == JsonTypeInfoKind.Object
                    ? current.Properties.FirstOrDefault(p => string.Equals(p.Name, match.Groups[1].Value, StringComparison.OrdinalIgnoreCase))
                    : null;
                if (property is null)
                {
                    return null;
                }

                type = property.PropertyType;
            }
            else
            {
                type = ElementType(type);
            }

            if (!TryTypeInfo(current.Options, type, out JsonTypeInfo? next))
            {
                return null;
            }

            current = next!;
        }

        return current;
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
            // Not in the source-generated context: the type is still named, only the walk stops.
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

    private static bool TryElementAt(JsonElement root, string path, out JsonElement element)
    {
        JsonElement current = root;
        element = default;
        foreach (Match match in Segment.Matches(path))
        {
            if (match.Groups[1].Success)
            {
                if (current.ValueKind != JsonValueKind.Object)
                {
                    return false;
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
                    return false;
                }
            }
            else
            {
                int index = int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
                if (current.ValueKind != JsonValueKind.Array || index >= current.GetArrayLength())
                {
                    return false;
                }

                current = current[index];
            }
        }

        element = current;
        return true;
    }

    // A property missing from an existing object is "nothing"; anything else unreachable is "an invalid value".
    private static bool IsAbsent(JsonElement root, string path)
    {
        int cut = Math.Max(path.LastIndexOf('.'), path.LastIndexOf('['));
        Match last = Segment.Match(path, Math.Max(cut, 0));
        return cut >= 0 && last.Success && last.Groups[1].Success && TryElementAt(root, path.Substring(0, cut), out JsonElement parent) && parent.ValueKind == JsonValueKind.Object;
    }

    private static string KindAt(JsonElement root, string path)
    {
        if (!TryElementAt(root, path, out JsonElement current))
        {
            return IsAbsent(root, path) ? "nothing" : "an invalid value";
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
