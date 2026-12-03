// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Text.Json;
using System.Text.Json.Serialization;
using BIMproxy.Contracts.Tools.Annotation;
using BIMproxy.Contracts.Tools.Sheets;

namespace BIMproxy.Contracts.Serialization;

/// <summary>
/// One way to write a 2D point in every tool (ADR 0025): <c>[x, y]</c>, the shortest form. An object <c>{"x":..,"y":..}</c>
/// is still read, so an AI that guesses the other form is not refused; points are always written as arrays.
/// </summary>
/// <typeparam name="T">Point record.</typeparam>
public abstract class Point2DJsonConverter<T> : JsonConverter<T>
    where T : class
{
    /// <inheritdoc />
    public override T? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        double x;
        double y;
        switch (reader.TokenType)
        {
            case JsonTokenType.StartArray:
                x = ReadNumber(ref reader);
                y = ReadNumber(ref reader);
                if (!reader.Read() || reader.TokenType != JsonTokenType.EndArray)
                {
                    throw new JsonException("A point is [x, y]: exactly 2 numbers.");
                }

                break;
            case JsonTokenType.StartObject:
                (x, y) = ReadObject(ref reader);
                break;
            default:
                throw new JsonException("A point is [x, y] in metres.");
        }

        return Create(x, y);
    }

    /// <inheritdoc />
    public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options)
    {
        if (writer is null)
        {
            throw new ArgumentNullException(nameof(writer));
        }

        (double x, double y) = Coordinates(value);
        writer.WriteStartArray();
        writer.WriteNumberValue(x);
        writer.WriteNumberValue(y);
        writer.WriteEndArray();
    }

    /// <summary>Creates the point.</summary>
    /// <param name="x">X in metres.</param>
    /// <param name="y">Y in metres.</param>
    /// <returns>The point.</returns>
    protected abstract T Create(double x, double y);

    /// <summary>Gets the coordinates of the point.</summary>
    /// <param name="value">The point.</param>
    /// <returns>X and Y in metres.</returns>
    protected abstract (double X, double Y) Coordinates(T value);

    private static double ReadNumber(ref Utf8JsonReader reader)
    {
        if (!reader.Read() || reader.TokenType != JsonTokenType.Number)
        {
            throw new JsonException("A point is [x, y]: exactly 2 numbers.");
        }

        return reader.GetDouble();
    }

    private static (double X, double Y) ReadObject(ref Utf8JsonReader reader)
    {
        double? x = null;
        double? y = null;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            string? name = reader.TokenType == JsonTokenType.PropertyName ? reader.GetString() : null;
            if (!reader.Read() || reader.TokenType != JsonTokenType.Number)
            {
                throw new JsonException("A point is [x, y] in metres.");
            }

            if (string.Equals(name, "x", StringComparison.OrdinalIgnoreCase))
            {
                x = reader.GetDouble();
            }
            else if (string.Equals(name, "y", StringComparison.OrdinalIgnoreCase))
            {
                y = reader.GetDouble();
            }
            else
            {
                throw new JsonException("A point is [x, y] in metres.");
            }
        }

        return x is { } xv && y is { } yv ? (xv, yv) : throw new JsonException("A point is [x, y]: both coordinates are required.");
    }
}

/// <summary>JSON form of <see cref="PlanPoint"/>: <c>[x, y]</c>.</summary>
public sealed class PlanPointJsonConverter : Point2DJsonConverter<PlanPoint>
{
    /// <inheritdoc />
    protected override PlanPoint Create(double x, double y) => new(x, y);

    /// <inheritdoc />
    protected override (double X, double Y) Coordinates(PlanPoint value) => (value.X, value.Y);
}

/// <summary>JSON form of <see cref="SheetPoint"/>: <c>[x, y]</c>.</summary>
public sealed class SheetPointJsonConverter : Point2DJsonConverter<SheetPoint>
{
    /// <inheritdoc />
    protected override SheetPoint Create(double x, double y) => new(x, y);

    /// <inheritdoc />
    protected override (double X, double Y) Coordinates(SheetPoint value) => (value.X, value.Y);
}
