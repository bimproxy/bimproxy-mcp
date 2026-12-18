// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Responses;
using BIMproxy.Core.Errors;
using BIMproxy.Revit.Compatibility;

namespace BIMproxy.Revit.Expert;

/// <summary>Turns what a script gave to <c>ctx.Return</c> into JSON text (ADR 0027).</summary>
internal static class ScriptResultSerializer
{
    private const int MaxDepth = 10;
    private const int MaxJsonDepth = 64;
    private const int MaxNodes = 200_000;

    /// <summary>Serializes a value.</summary>
    public static string Serialize(object? value, Assembly scriptAssembly, int maxBytes, Func<string, string> filter)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            int nodes = 0;
            WriteValue(writer, value, scriptAssembly, depth: 0, ref nodes, maxBytes, filter);
        }

        if (buffer.Length > maxBytes)
        {
            throw TooLarge(maxBytes);
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    private static void WriteValue(Utf8JsonWriter writer, object? value, Assembly scriptAssembly, int depth, ref int nodes, int maxBytes, Func<string, string> filter)
    {
        if (++nodes > MaxNodes || writer.BytesCommitted + writer.BytesPending > maxBytes)
        {
            throw TooLarge(maxBytes);
        }

        switch (value)
        {
            case null:
                writer.WriteNullValue();
                return;
            case string text:
                writer.WriteStringValue(filter(text));
                return;
            case bool flag:
                writer.WriteBooleanValue(flag);
                return;
            case char character:
                writer.WriteStringValue(filter(character.ToString()));
                return;
            case int or long or short or sbyte:
                writer.WriteNumberValue(Convert.ToInt64(value, CultureInfo.InvariantCulture));
                return;
            case byte or ushort or uint or ulong:
                writer.WriteNumberValue(Convert.ToUInt64(value, CultureInfo.InvariantCulture));
                return;
            case float single:
                WriteDouble(writer, single);
                return;
            case double number:
                WriteDouble(writer, number);
                return;
            case decimal money:
                writer.WriteNumberValue(money);
                return;
            case JsonElement json:
                WriteJson(writer, json, depth, ref nodes, maxBytes, filter);
                return;
            case Enum enumeration:
                writer.WriteStringValue(enumeration.ToString());
                return;
            case DateTime date:
                writer.WriteStringValue(date.ToString("o", CultureInfo.InvariantCulture));
                return;
            case DateTimeOffset offset:
                writer.WriteStringValue(offset.ToString("o", CultureInfo.InvariantCulture));
                return;
            case TimeSpan span:
                writer.WriteStringValue(span.ToString("c", CultureInfo.InvariantCulture));
                return;
            case Guid guid:
                writer.WriteStringValue(guid);
                return;
            case ElementId id:
                writer.WriteNumberValue(RevitElements.ToInt64(id));
                return;
            case XYZ point:
                writer.WriteStartObject();
                writer.WriteNumber("x", point.X);
                writer.WriteNumber("y", point.Y);
                writer.WriteNumber("z", point.Z);
                writer.WriteEndObject();
                return;
            case UV uv:
                writer.WriteStartObject();
                writer.WriteNumber("u", uv.U);
                writer.WriteNumber("v", uv.V);
                writer.WriteEndObject();
                return;
            case Element element:
                writer.WriteStartObject();
                writer.WriteNumber("id", RevitElements.ToInt64(element.Id));
                writer.WriteString("name", filter(element.Name));
                writer.WriteString("category", element.Category is { } category ? filter(category.Name) : null);
                writer.WriteEndObject();
                return;
        }

        if (depth >= MaxDepth)
        {
            writer.WriteStringValue("(too deep)");
            return;
        }

        if (value is IDictionary dictionary)
        {
            writer.WriteStartObject();
            foreach (DictionaryEntry entry in dictionary)
            {
                writer.WritePropertyName(filter(Convert.ToString(entry.Key, CultureInfo.InvariantCulture) ?? string.Empty));
                WriteValue(writer, entry.Value, scriptAssembly, depth + 1, ref nodes, maxBytes, filter);
            }

            writer.WriteEndObject();
            return;
        }

        if (value is IEnumerable sequence)
        {
            writer.WriteStartArray();
            foreach (object? item in sequence)
            {
                WriteValue(writer, item, scriptAssembly, depth + 1, ref nodes, maxBytes, filter);
            }

            writer.WriteEndArray();
            return;
        }

        Type type = value.GetType();
        if (type.Assembly == scriptAssembly || IsValueTuple(type))
        {
            WriteMembers(writer, value, type, scriptAssembly, depth, ref nodes, maxBytes, filter);
            return;
        }

        // Any other object (a Revit API object, a framework object): its text, never its members.
        writer.WriteStringValue(filter(value.ToString() ?? string.Empty));
    }

    // A JsonElement (the input of the script, or a part of it): written as the JSON it holds, every string filtered.
    private static void WriteJson(Utf8JsonWriter writer, JsonElement element, int depth, ref int nodes, int maxBytes, Func<string, string> filter)
    {
        if (++nodes > MaxNodes || depth > MaxJsonDepth || writer.BytesCommitted + writer.BytesPending > maxBytes)
        {
            throw TooLarge(maxBytes);
        }

        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                writer.WriteStringValue(filter(element.GetString() ?? string.Empty));
                break;
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (JsonProperty property in element.EnumerateObject())
                {
                    writer.WritePropertyName(filter(property.Name));
                    WriteJson(writer, property.Value, depth + 1, ref nodes, maxBytes, filter);
                }

                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (JsonElement item in element.EnumerateArray())
                {
                    WriteJson(writer, item, depth + 1, ref nodes, maxBytes, filter);
                }

                writer.WriteEndArray();
                break;
            case JsonValueKind.Undefined:
                writer.WriteNullValue();
                break;
            default:
                element.WriteTo(writer);
                break;
        }
    }

    private static void WriteMembers(Utf8JsonWriter writer, object value, Type type, Assembly scriptAssembly, int depth, ref int nodes, int maxBytes, Func<string, string> filter)
    {
        writer.WriteStartObject();
        foreach (PropertyInfo property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p => p.GetIndexParameters().Length == 0 && p.CanRead))
        {
            writer.WritePropertyName(property.Name);
            WriteValue(writer, property.GetValue(value), scriptAssembly, depth + 1, ref nodes, maxBytes, filter);
        }

        foreach (FieldInfo field in type.GetFields(BindingFlags.Public | BindingFlags.Instance))
        {
            writer.WritePropertyName(field.Name);
            WriteValue(writer, field.GetValue(value), scriptAssembly, depth + 1, ref nodes, maxBytes, filter);
        }

        writer.WriteEndObject();
    }

    private static bool IsValueTuple(Type type) =>
        type.IsGenericType && type.FullName?.StartsWith("System.ValueTuple`", StringComparison.Ordinal) == true;

    private static void WriteDouble(Utf8JsonWriter writer, double number)
    {
        if (double.IsNaN(number) || double.IsInfinity(number))
        {
            writer.WriteNullValue();
        }
        else
        {
            writer.WriteNumberValue(number);
        }
    }

    private static BimproxyException TooLarge(int maxBytes) =>
        new(
            ErrorCodes.LimitExceeded,
            "What the script returned is larger than " + (maxBytes / 1024).ToString(CultureInfo.InvariantCulture) + " KB. Every change of the script was rolled back.",
            "Return less: counts, ids and a few fields instead of whole objects, or return the data in several scripts.");
}
