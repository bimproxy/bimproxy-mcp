// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;
using BIMproxy.Contracts.Tools.Geometry;

namespace BIMproxy.Contracts.Serialization;

/// <summary>
/// JSON form of <see cref="PlanPointInput"/> (ADR 0033): <c>[x, y]</c>, the literal object
/// <c>{"x":..,"y":..}</c> (read as <c>[x, y]</c>, ADR 0025), or one geometric reference object. Coordinates are
/// written as <c>[x, y]</c>, a reference as it was read.
/// </summary>
public sealed class PlanPointInputJsonConverter : JsonConverter<PlanPointInput>
{
    /// <summary>The sentence of every refusal: it shows the accepted forms.</summary>
    public const string FormsSentence = "A point is [x, y] in metres (an object {x, y} is read the same way), or a reference: {grid:[a,b]}, {on:..,at:..}, {near:[x,y]}.";

    /// <inheritdoc />
    public override PlanPointInput? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.StartArray:
                double x = ReadNumber(ref reader);
                double y = ReadNumber(ref reader);
                if (!reader.Read() || reader.TokenType != JsonTokenType.EndArray)
                {
                    throw Refused();
                }

                return PlanPointInput.FromCoordinates(x, y);
            case JsonTokenType.StartObject:
                return IsLiteralObject(reader)
                    ? ReadLiteralObject(ref reader)
                    : PlanPointInput.FromReference(ReadReference(ref reader));
            default:
                throw Refused();
        }
    }

    /// <inheritdoc />
    public override void Write(Utf8JsonWriter writer, PlanPointInput value, JsonSerializerOptions options)
    {
        if (writer is null)
        {
            throw new ArgumentNullException(nameof(writer));
        }

        if (value is null)
        {
            throw new ArgumentNullException(nameof(value));
        }

        if (value.Reference is not { } reference)
        {
            writer.WriteStartArray();
            writer.WriteNumberValue(value.X);
            writer.WriteNumberValue(value.Y);
            writer.WriteEndArray();
            return;
        }

        writer.WriteStartObject();
        switch (reference.Kind)
        {
            case PointReferenceKind.GridIntersection:
                writer.WritePropertyName("grid");
                writer.WriteStartArray();
                writer.WriteStringValue(reference.GridA);
                writer.WriteStringValue(reference.GridB);
                writer.WriteEndArray();
                if (reference.HasOffset)
                {
                    writer.WritePropertyName("offset");
                    writer.WriteStartArray();
                    writer.WriteNumberValue(reference.OffsetX);
                    writer.WriteNumberValue(reference.OffsetY);
                    writer.WriteEndArray();
                }

                break;
            case PointReferenceKind.On:
                if (reference.OnElementId is { } id)
                {
                    writer.WriteNumber("on", id);
                }
                else
                {
                    writer.WriteString("on", reference.OnGrid);
                }

                if (reference.At is { } at)
                {
                    writer.WriteNumber("at", at);
                }
                else
                {
                    writer.WriteString("from", reference.From);
                    writer.WriteNumber("distance", reference.Distance.GetValueOrDefault());
                }

                break;
            default:
                writer.WritePropertyName("near");
                writer.WriteStartArray();
                writer.WriteNumberValue(reference.NearX);
                writer.WriteNumberValue(reference.NearY);
                writer.WriteEndArray();
                break;
        }

        writer.WriteEndObject();
    }

    /// <summary>
    /// Tells a literal <c>{x, y}</c> from a reference by its first key (a reader copy: the real reader does not
    /// move).
    /// </summary>
    private static bool IsLiteralObject(Utf8JsonReader probe)
    {
        if (!probe.Read() || probe.TokenType != JsonTokenType.PropertyName)
        {
            return false;
        }

        string? name = probe.GetString();
        return string.Equals(name, "x", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, "y", StringComparison.OrdinalIgnoreCase);
    }

    private static PlanPointInput ReadLiteralObject(ref Utf8JsonReader reader)
    {
        double? x = null;
        double? y = null;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                throw Refused();
            }

            string name = reader.GetString() ?? string.Empty;
            bool isX = string.Equals(name, "x", StringComparison.OrdinalIgnoreCase);
            bool isY = string.Equals(name, "y", StringComparison.OrdinalIgnoreCase);
            if (!isX && !isY)
            {
                throw Refused();
            }

            double value = ReadNumber(ref reader);
            if (isX && x is null)
            {
                x = value;
            }
            else if (isY && y is null)
            {
                y = value;
            }
            else
            {
                throw Refused();
            }
        }

        return reader.TokenType == JsonTokenType.EndObject && x is { } xv && y is { } yv
            ? PlanPointInput.FromCoordinates(xv, yv)
            : throw Refused();
    }

    private static PointReference ReadReference(ref Utf8JsonReader reader)
    {
        string[]? grid = null;
        (double X, double Y)? offset = null;
        string? onGrid = null;
        long? onId = null;
        double? at = null;
        string? from = null;
        double? distance = null;
        (double X, double Y)? near = null;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                throw Refused();
            }

            string name = reader.GetString() ?? string.Empty;
            if (!seen.Add(name))
            {
                throw Refused();
            }

            switch (name)
            {
                case "grid":
                    grid = ReadGridNames(ref reader);
                    break;
                case "offset":
                    offset = ReadPair(ref reader);
                    break;
                case "near":
                    near = ReadPair(ref reader);
                    break;
                case "on":
                    if (!reader.Read())
                    {
                        throw Refused();
                    }

                    if (reader.TokenType == JsonTokenType.String)
                    {
                        onGrid = reader.GetString();
                    }
                    else if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt64(out long element))
                    {
                        onId = element;
                    }
                    else
                    {
                        throw Refused();
                    }

                    break;
                case "at":
                    at = ReadNumber(ref reader, advance: true);
                    break;
                case "distance":
                    distance = ReadNumber(ref reader, advance: true);
                    break;
                case "from":
                    if (!reader.Read() || reader.TokenType != JsonTokenType.String)
                    {
                        throw Refused();
                    }

                    from = reader.GetString();
                    break;
                default:
                    throw Refused();
            }
        }

        if (reader.TokenType != JsonTokenType.EndObject)
        {
            throw Refused();
        }

        bool isGrid = grid is not null;
        bool isOn = seen.Contains("on");
        bool isNear = near is not null && seen.Contains("near");
        if ((isGrid ? 1 : 0) + (isOn ? 1 : 0) + (isNear ? 1 : 0) != 1)
        {
            throw Refused();
        }

        if (isGrid)
        {
            return seen.Count - (offset is null ? 0 : 1) == 1
                ? PointReference.GridIntersection(grid![0], grid[1], offset)
                : throw Refused();
        }

        if (isNear)
        {
            return seen.Count == 1 ? PointReference.Near(near!.Value.X, near.Value.Y) : throw Refused();
        }

        if (at is { } position && seen.Count == 2)
        {
            return PointReference.OnAt(onGrid, onId, position);
        }

        if (from is not null && distance is { } metres && at is null && seen.Count == 3)
        {
            return string.Equals(from, PointReference.FromStart, StringComparison.Ordinal)
                || string.Equals(from, PointReference.FromEnd, StringComparison.Ordinal)
                ? PointReference.OnFrom(onGrid, onId, from, metres)
                : throw Refused();
        }

        throw Refused();
    }

    private static string[] ReadGridNames(ref Utf8JsonReader reader)
    {
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartArray)
        {
            throw Refused();
        }

        var names = new List<string>();
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            if (reader.TokenType != JsonTokenType.String)
            {
                throw Refused();
            }

            names.Add(reader.GetString() ?? string.Empty);
        }

        return names.Count == 2 && reader.TokenType == JsonTokenType.EndArray ? names.ToArray() : throw Refused();
    }

    private static (double X, double Y) ReadPair(ref Utf8JsonReader reader)
    {
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartArray)
        {
            throw Refused();
        }

        double x = ReadNumber(ref reader);
        double y = ReadNumber(ref reader);
        return reader.Read() && reader.TokenType == JsonTokenType.EndArray ? (x, y) : throw Refused();
    }

    private static double ReadNumber(ref Utf8JsonReader reader, bool advance = true)
    {
        if (advance && !reader.Read())
        {
            throw Refused();
        }

        return reader.TokenType == JsonTokenType.Number ? reader.GetDouble() : throw Refused();
    }

    private static JsonException Refused() => new(FormsSentence);
}
