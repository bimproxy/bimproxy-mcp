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
