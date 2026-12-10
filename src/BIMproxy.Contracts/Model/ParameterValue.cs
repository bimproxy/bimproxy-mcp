// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using BIMproxy.Contracts.Privacy;

namespace BIMproxy.Contracts.Model;

/// <summary>Stable storage type names exposed for Revit parameters.</summary>
public static class ParameterStorageTypes
{
    /// <summary>String parameter value (serialized as untrusted <see cref="ModelText"/> with <see cref="DataClass.FreeText"/>).</summary>
    public const string Text = "string";

    /// <summary>Integer parameter value (includes Yes/No and enumeration integers).</summary>
    public const string WholeNumber = "integer";

    /// <summary>Floating-point numeric parameter value, converted to an explicit unit.</summary>
    public const string RealNumber = "double";

    /// <summary>Reference to another element (<see cref="ElementRef"/>).</summary>
    public const string ElementId = "elementId";

    /// <summary>Parameter has no storage type.</summary>
    public const string None = "none";
}

/// <summary>Discriminator for the typed payload carried by <see cref="ParameterData"/>.</summary>
public enum ParameterValueKind
{
    /// <summary>No value.</summary>
    None = 0,

    /// <summary>Text value (<see cref="ModelText"/>, <see cref="DataClass.FreeText"/>).</summary>
    Text = 1,

    /// <summary>32-bit integer value.</summary>
    WholeNumber = 2,

    /// <summary>Double-precision floating-point value.</summary>
    RealNumber = 3,

    /// <summary>Element reference (<see cref="ElementRef"/>).</summary>
    ElementId = 4,
}

/// <summary>
/// Typed payload of a Revit parameter value. Serializes directly as a JSON string (through the egress filter),
/// integer, number, or <see cref="ElementRef"/> object depending on <see cref="Kind"/>.
/// String values always pass through <see cref="ModelTextEgress"/> (fail-closed) and are never exposed by <see cref="ToString"/>.
/// </summary>
[JsonConverter(typeof(ParameterDataJsonConverter))]
public readonly struct ParameterData : IEquatable<ParameterData>
{
    private readonly ModelText _text;
    private readonly int _integer;
    private readonly double _number;
    private readonly ElementRef? _element;

    private ParameterData(ParameterValueKind kind, ModelText text, int integer, double number, ElementRef? element)
    {
        Kind = kind;
        _text = text;
        _integer = integer;
        _number = number;
        _element = element;
    }

    /// <summary>Gets the kind of value stored.</summary>
    public ParameterValueKind Kind { get; }

    /// <summary>Gets the text value when <see cref="Kind"/> is <see cref="ParameterValueKind.Text"/>; otherwise null.</summary>
    public ModelText? TextValue => Kind == ParameterValueKind.Text ? _text : null;

    /// <summary>Gets the integer value when <see cref="Kind"/> is <see cref="ParameterValueKind.WholeNumber"/>; otherwise null.</summary>
    public int? IntegerValue => Kind == ParameterValueKind.WholeNumber ? _integer : null;

    /// <summary>Gets the numeric value when <see cref="Kind"/> is <see cref="ParameterValueKind.RealNumber"/>; otherwise null.</summary>
    public double? DoubleValue => Kind == ParameterValueKind.RealNumber ? _number : null;

    /// <summary>Gets the element reference when <see cref="Kind"/> is <see cref="ParameterValueKind.ElementId"/>; otherwise null.</summary>
    public ElementRef? ElementValue => Kind == ParameterValueKind.ElementId ? _element : null;

    /// <summary>Creates a text parameter value.</summary>
    /// <param name="text">Model text (typically <see cref="DataClass.FreeText"/>).</param>
    /// <returns>A text <see cref="ParameterData"/>.</returns>
    public static ParameterData FromText(ModelText text) => new(ParameterValueKind.Text, text, 0, 0, null);

    /// <summary>Creates an integer parameter value.</summary>
    /// <param name="value">Integer value.</param>
    /// <returns>An integer <see cref="ParameterData"/>.</returns>
    public static ParameterData FromInteger(int value) => new(ParameterValueKind.WholeNumber, default, value, 0, null);

    /// <summary>Creates a double parameter value.</summary>
    /// <param name="value">Converted numeric value.</param>
    /// <returns>A double <see cref="ParameterData"/>.</returns>
    public static ParameterData FromDouble(double value) => new(ParameterValueKind.RealNumber, default, 0, value, null);

    /// <summary>Creates an element reference parameter value.</summary>
    /// <param name="element">Referenced element.</param>
    /// <returns>An element reference <see cref="ParameterData"/>.</returns>
    public static ParameterData FromElement(ElementRef element)
    {
        if (element is null)
        {
            throw new ArgumentNullException(nameof(element));
        }

        return new(ParameterValueKind.ElementId, default, 0, 0, element);
    }

    /// <inheritdoc />
    public bool Equals(ParameterData other) => Kind == other.Kind && Kind switch
    {
        ParameterValueKind.None => true,
        ParameterValueKind.Text => _text.Equals(other._text),
        ParameterValueKind.WholeNumber => _integer == other._integer,
        ParameterValueKind.RealNumber => _number.Equals(other._number),
        ParameterValueKind.ElementId => Equals(_element, other._element),
        _ => false,
    };

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is ParameterData other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() => Kind switch
    {
        ParameterValueKind.Text => _text.GetHashCode(),
        ParameterValueKind.WholeNumber => _integer.GetHashCode(),
        ParameterValueKind.RealNumber => _number.GetHashCode(),
        ParameterValueKind.ElementId => _element?.GetHashCode() ?? 0,
        _ => 0,
    };

    /// <summary>Returns a placeholder without leaking model text.</summary>
    /// <returns>A safe placeholder string naming the kind.</returns>
    public override string ToString() => "<parameter data: " + Kind + ">";

    /// <summary>Equality operator.</summary>
    /// <param name="left">Left operand.</param>
    /// <param name="right">Right operand.</param>
    /// <returns>True when equal.</returns>
    public static bool operator ==(ParameterData left, ParameterData right) => left.Equals(right);

    /// <summary>Inequality operator.</summary>
    /// <param name="left">Left operand.</param>
    /// <param name="right">Right operand.</param>
    /// <returns>True when different.</returns>
    public static bool operator !=(ParameterData left, ParameterData right) => !left.Equals(right);
}

/// <summary>
/// Serializes <see cref="ParameterData"/> as a plain JSON value. String payloads are rendered through the ambient
/// <see cref="ModelTextEgress"/> renderer and throw outside the egress filter (fail-closed).
/// </summary>
public sealed class ParameterDataJsonConverter : JsonConverter<ParameterData>
{
    /// <inheritdoc />
    public override ParameterData Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.Null:
                return default;

            case JsonTokenType.String:
                string text = reader.GetString() ?? string.Empty;
                bool truncated = text.EndsWith(ModelText.TruncationMarker, StringComparison.Ordinal);
                return ParameterData.FromText(new ModelText(text, truncated, DataClass.FreeText));

            case JsonTokenType.Number:
                return reader.TryGetInt32(out int intValue)
                    ? ParameterData.FromInteger(intValue)
                    : ParameterData.FromDouble(reader.GetDouble());

            case JsonTokenType.StartObject:
                return ReadElementRef(ref reader);

            default:
                throw new JsonException("Unsupported JSON token for ParameterData: " + reader.TokenType + ".");
        }
    }

    /// <inheritdoc />
    public override void Write(Utf8JsonWriter writer, ParameterData value, JsonSerializerOptions options)
    {
        switch (value.Kind)
        {
            case ParameterValueKind.None:
                writer.WriteNullValue();
                break;

            case ParameterValueKind.Text:
                IModelTextRenderer renderer = ModelTextEgress.Current
                    ?? throw new InvalidOperationException("Model text can only be serialized by the egress filter (BIMproxy.Core.Privacy.EgressFilter).");
                writer.WriteStringValue(renderer.Render(value.TextValue!.Value));
                break;

            case ParameterValueKind.WholeNumber:
                writer.WriteNumberValue(value.IntegerValue!.Value);
                break;

            case ParameterValueKind.RealNumber:
                writer.WriteNumberValue(value.DoubleValue!.Value);
                break;

            case ParameterValueKind.ElementId:
                ElementRef element = value.ElementValue!;
                writer.WriteStartObject();
                writer.WriteNumber("id", element.Id);
                writer.WriteString("uniqueId", element.UniqueId);
                writer.WriteEndObject();
                break;

            default:
                throw new InvalidOperationException("Unsupported ParameterValueKind: " + value.Kind + ".");
        }
    }

    private static ParameterData ReadElementRef(ref Utf8JsonReader reader)
    {
        long? id = null;
        string? uniqueId = null;

        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject)
            {
                if (id is null || uniqueId is null)
                {
                    throw new JsonException("ElementRef parameter value requires both 'id' and 'uniqueId'.");
                }

                return ParameterData.FromElement(new ElementRef(id.Value, uniqueId));
            }

            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                throw new JsonException("Expected property name in ElementRef.");
            }

            string propertyName = reader.GetString() ?? string.Empty;
            if (!reader.Read())
            {
                throw new JsonException("Unexpected end of ElementRef.");
            }

            if (string.Equals(propertyName, "id", StringComparison.Ordinal))
            {
                id = reader.GetInt64();
            }
            else if (string.Equals(propertyName, "uniqueId", StringComparison.Ordinal))
            {
                uniqueId = reader.GetString() ?? string.Empty;
            }
            else
            {
                throw new JsonException("Unknown property in ElementRef: " + propertyName + ".");
            }
        }

        throw new JsonException("Unterminated ElementRef object.");
    }
}

/// <summary>One parameter of a Revit element, with its stable reference, typed value, unit and metadata.</summary>
/// <param name="Parameter">Parameter reference (built-in id and/or shared GUID plus display name).</param>
/// <param name="StorageType">Revit storage type: <c>string</c>, <c>integer</c>, <c>double</c>, <c>elementId</c>, or <c>none</c>.</param>
/// <param name="Value">Typed parameter value (string as <see cref="DataClass.FreeText"/>, integer, double in explicit unit, or <see cref="ElementRef"/>); null when unset.</param>
/// <param name="Unit">ForgeTypeId unit identifier for numeric values (e.g. <c>autodesk.unit.unit:meters-1.0.1</c>); null when unitless or non-double.</param>
/// <param name="DisplayValue">Formatted Revit display string (<c>AsValueString</c>); null when unavailable. It takes the data class of the value: <see cref="DataClass.FreeText"/> when it can carry text typed by the user (a text parameter; the name of a room, area or space an element-id parameter points to), <see cref="DataClass.Technical"/> for numbers, units and the name of any other referenced element.</param>
/// <param name="IsReadOnly">Whether the parameter cannot be modified through the Revit API.</param>
/// <param name="IsShared">Whether the parameter is a shared parameter.</param>
/// <param name="IsInstance">True when the parameter belongs to the element instance; false when it belongs to the element type.</param>
[Description("A Revit element parameter with its typed value, explicit unit, and metadata.")]
public sealed record ParameterValue(
    ParameterRef Parameter,
    string StorageType,
    ParameterData? Value,
    string? Unit,
    ModelText? DisplayValue,
    bool IsReadOnly,
    bool IsShared,
    bool IsInstance);
