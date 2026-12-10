// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace BIMproxy.Server.Tools;

/// <summary>The one place where the server rewrites a JSON object of tool arguments (filtering, replacing or adding properties).</summary>
internal static class JsonObjects
{
    /// <summary>Builds a JSON object: <paramref name="writeProperties"/> writes the properties between the braces.</summary>
    /// <param name="writeProperties">Writes the properties of the object.</param>
    /// <returns>A detached copy of the object.</returns>
    public static JsonElement Build(Action<Utf8JsonWriter> writeProperties)
    {
        ArgumentNullException.ThrowIfNull(writeProperties);
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writeProperties(writer);
            writer.WriteEndObject();
        }

        using JsonDocument document = JsonDocument.Parse(buffer.ToArray());
        return document.RootElement.Clone();
    }

    /// <summary>Builds a JSON object from a dictionary of arguments (an empty object when it is null).</summary>
    /// <param name="arguments">The arguments.</param>
    /// <returns>A detached copy of the object.</returns>
    public static JsonElement FromDictionary(IDictionary<string, JsonElement>? arguments) =>
        Build(writer =>
        {
            if (arguments is null)
            {
                return;
            }

            foreach (KeyValuePair<string, JsonElement> pair in arguments)
            {
                writer.WritePropertyName(pair.Key);
                pair.Value.WriteTo(writer);
            }
        });

    /// <summary>Copies an object without the properties for which <paramref name="skip"/> returns true.</summary>
    /// <param name="source">The source object (returned as it is when it is not an object).</param>
    /// <param name="skip">Tells whether a property name is left out.</param>
    /// <returns>The filtered copy.</returns>
    public static JsonElement Without(JsonElement source, Func<string, bool> skip)
    {
        ArgumentNullException.ThrowIfNull(skip);
        if (source.ValueKind != JsonValueKind.Object)
        {
            return source;
        }

        return Build(writer =>
        {
            foreach (JsonProperty property in source.EnumerateObject())
            {
                if (!skip(property.Name))
                {
                    property.WriteTo(writer);
                }
            }
        });
    }

    /// <summary>Copies an object, replacing the string value of one property in place.</summary>
    /// <param name="source">The source object.</param>
    /// <param name="name">Property to replace.</param>
    /// <param name="value">New string value.</param>
    /// <returns>The copy.</returns>
    public static JsonElement WithString(JsonElement source, string name, string value) =>
        Build(writer =>
        {
            foreach (JsonProperty property in source.EnumerateObject())
            {
                if (string.Equals(property.Name, name, StringComparison.Ordinal))
                {
                    writer.WriteString(name, value);
                }
                else
                {
                    property.WriteTo(writer);
                }
            }
        });

    /// <summary>Copies an object without <paramref name="name"/>, then adds the property with a string value.</summary>
    /// <param name="source">The source object.</param>
    /// <param name="name">Property to set.</param>
    /// <param name="value">Its value.</param>
    /// <returns>The copy.</returns>
    public static JsonElement SetString(JsonElement source, string name, string value) =>
        Build(writer =>
        {
            foreach (JsonProperty property in source.EnumerateObject())
            {
                if (!string.Equals(property.Name, name, StringComparison.Ordinal))
                {
                    property.WriteTo(writer);
                }
            }

            writer.WriteString(name, value);
        });

    /// <summary>Copies an object without <paramref name="name"/>, then adds the property with an integer value.</summary>
    /// <param name="source">The source object.</param>
    /// <param name="name">Property to set.</param>
    /// <param name="value">Its value.</param>
    /// <returns>The copy.</returns>
    public static JsonElement WithInt(JsonElement source, string name, int value) =>
        Build(writer =>
        {
            foreach (JsonProperty property in source.EnumerateObject())
            {
                if (!string.Equals(property.Name, name, StringComparison.Ordinal))
                {
                    property.WriteTo(writer);
                }
            }

            writer.WriteNumber(name, value);
        });
}
