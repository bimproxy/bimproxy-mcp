// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;

namespace BIMproxy.Contracts.Tools;

/// <summary>Declares the inclusive range of a numeric request property, emitted as JSON Schema <c>minimum</c> and <c>maximum</c>.</summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class ValueRangeAttribute : Attribute
{
    /// <summary>Initializes a new instance.</summary>
    /// <param name="minimum">Smallest accepted value.</param>
    /// <param name="maximum">Largest accepted value.</param>
    public ValueRangeAttribute(double minimum, double maximum)
    {
        Minimum = minimum;
        Maximum = maximum;
    }

    /// <summary>Gets the smallest accepted value.</summary>
    public double Minimum { get; }

    /// <summary>Gets the largest accepted value.</summary>
    public double Maximum { get; }
}

/// <summary>Declares the number of items of an array request property, emitted as JSON Schema <c>minItems</c> and <c>maxItems</c>.</summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class ItemCountAttribute : Attribute
{
    /// <summary>Initializes a new instance.</summary>
    /// <param name="minimum">Smallest accepted number of items.</param>
    /// <param name="maximum">Largest accepted number of items.</param>
    public ItemCountAttribute(int minimum, int maximum)
    {
        Minimum = minimum;
        Maximum = maximum;
    }

    /// <summary>Gets the smallest accepted number of items.</summary>
    public int Minimum { get; }

    /// <summary>Gets the largest accepted number of items.</summary>
    public int Maximum { get; }
}

/// <summary>
/// Declares the JSON Schema shape of a request property read as raw JSON (<see cref="System.Text.Json.JsonElement"/>): the
/// input schema describes <see cref="Shape"/>, with unknown properties refused, so clients send a typed JSON value, never a string.
/// </summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class SchemaShapeAttribute : Attribute
{
    /// <summary>Initializes a new instance.</summary>
    /// <param name="shape">Contract type whose schema describes the property.</param>
    public SchemaShapeAttribute(Type shape)
    {
        Shape = shape;
    }

    /// <summary>Gets the contract type whose schema describes the property.</summary>
    public Type Shape { get; }
}

/// <summary>
/// Marks an optional request property of a core tool as accepted and documented by <c>describe_tool</c>, but not listed in
/// <c>tools/list</c> (ADR 0022 amendment): the listed schema is shorter, the full schema is unchanged and the
/// server accepts the argument exactly as before. Never put it on a required property.
/// </summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class DescribeOnlyAttribute : Attribute
{
}
