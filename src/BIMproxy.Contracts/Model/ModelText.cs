// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Text.Json;
using System.Text.Json.Serialization;
using BIMproxy.Contracts.Privacy;

namespace BIMproxy.Contracts.Model;

/// <summary>
/// Text read from the Revit file (names, comments, parameter values, annotations, project information).
/// It is untrusted data: BIMproxy never interprets it and never concatenates it into sentences of its own.
/// It carries its <see cref="DataClass"/>; it can only be serialized through the egress filter, which renders it
/// as clear text, a typed alias (e.g. <c>PERSON_3</c>) or a mask, depending on the class and the privacy level.
/// Instances are created by <c>BIMproxy.Core.Content.ModelTextFactory</c>, which applies the length limit.
/// </summary>
[JsonConverter(typeof(ModelTextJsonConverter))]
public readonly struct ModelText : IEquatable<ModelText>
{
    /// <summary>Marker appended when the text was truncated. It is part of the documented contract.</summary>
    public const string TruncationMarker = "…[truncated]";

    private readonly string? _value;
    private readonly string? _aliasCategory;

    /// <summary>Initializes a new instance. Callers must use the factory to apply limits.</summary>
    /// <param name="value">The raw text (the full text when a render limit is given).</param>
    /// <param name="isTruncated">Whether the original text was truncated.</param>
    /// <param name="dataClass">Data class of the value.</param>
    /// <param name="aliasCategory">Alias category (see <see cref="Aliases"/>); null for the default of the class.</param>
    /// <param name="isFiltered">Whether the producer already filtered the text (see <see cref="IsFiltered"/>).</param>
    /// <param name="renderLimit">
    /// Maximum length of the rendered text, 0 for none. The cut is applied by the egress filter after anonymization,
    /// never before, so that a sensitive value split by the cut is still replaced.
    /// </param>
    public ModelText(string value, bool isTruncated, DataClass dataClass = DataClass.FreeText, string? aliasCategory = null, int renderLimit = 0, bool isFiltered = false)
    {
        IsFiltered = isFiltered;
        _value = value;
        IsTruncated = isTruncated;
        Class = dataClass;
        _aliasCategory = aliasCategory;
        RenderLimit = renderLimit;
    }

    /// <summary>
    /// Gets a value indicating whether the text was already passed through the egress filter by its producer (a script result is filtered leaf by leaf,
    /// ADR 0027): the filter then writes it as it is instead of aliasing the aliases it issued a moment ago (<c>PROJECT_1</c> would become <c>TEXT_3</c>).
    /// Only the producer of such a text sets it.
    /// </summary>
    public bool IsFiltered { get; }

    /// <summary>Gets the maximum length of the rendered text (0 for none). The truncation marker is appended when the cut happens.</summary>
    public int RenderLimit { get; }

    /// <summary>Gets the raw value (the full text when <see cref="RenderLimit"/> is set). Never null. Never send it directly.</summary>
    public string Value => _value ?? string.Empty;

    /// <summary>Gets a value indicating whether the original text was truncated.</summary>
    public bool IsTruncated { get; }

    /// <summary>Gets the data class. The default value of the struct is <see cref="DataClass.FreeText"/>.</summary>
    public DataClass Class { get; }

    /// <summary>Gets the alias category used when the value is aliased.</summary>
    public string AliasCategory => _aliasCategory ?? Aliases.DefaultCategory(Class);

    /// <inheritdoc />
    public bool Equals(ModelText other) =>
        string.Equals(Value, other.Value, StringComparison.Ordinal) && IsTruncated == other.IsTruncated && Class == other.Class;

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is ModelText other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(Value);

    /// <summary>Returns a placeholder, never the value: model text must not leak through string formatting.</summary>
    /// <returns>A placeholder naming the data class.</returns>
    public override string ToString() => "<model text: " + Class + ">";

    /// <summary>Equality operator.</summary>
    /// <param name="left">Left operand.</param>
    /// <param name="right">Right operand.</param>
    /// <returns>True when equal.</returns>
    public static bool operator ==(ModelText left, ModelText right) => left.Equals(right);

    /// <summary>Inequality operator.</summary>
    /// <param name="left">Left operand.</param>
    /// <param name="right">Right operand.</param>
    /// <returns>True when different.</returns>
    public static bool operator !=(ModelText left, ModelText right) => !left.Equals(right);
}

/// <summary>
/// Serializes <see cref="ModelText"/> through the ambient egress renderer. Outside the egress filter it throws:
/// model text can never be written to an outgoing message without anonymization (fail-closed).
/// </summary>
public sealed class ModelTextJsonConverter : JsonConverter<ModelText>
{
    /// <inheritdoc />
    public override ModelText Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        string value = reader.GetString() ?? string.Empty;
        return new ModelText(value, value.EndsWith(ModelText.TruncationMarker, StringComparison.Ordinal));
    }

    /// <inheritdoc />
    public override void Write(Utf8JsonWriter writer, ModelText value, JsonSerializerOptions options)
    {
        IModelTextRenderer renderer = ModelTextEgress.Current
            ?? throw new InvalidOperationException("Model text can only be serialized by the egress filter (BIMproxy.Core.Privacy.EgressFilter).");
        writer.WriteStringValue(renderer.Render(value));
    }
}
