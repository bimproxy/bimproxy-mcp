// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Globalization;

namespace BIMproxy.Contracts.Tools.Geometry;

/// <summary>The three kinds of geometric reference accepted in place of coordinates (ADR 0033).</summary>
public enum PointReferenceKind
{
    /// <summary><c>{"grid": ["B", "2"]}</c>, with an optional <c>"offset": [dx, dy]</c>.</summary>
    GridIntersection = 0,

    /// <summary><c>{"on": &lt;wall id or grid name&gt;, "at": 0.5}</c> or <c>{"on": .., "from": "start", "distance": 1.2}</c>.</summary>
    On = 1,

    /// <summary><c>{"near": [x, y]}</c>: the nearest wall end or grid intersection.</summary>
    Near = 2,
}

/// <summary>A geometric reference as the AI wrote it (names are model text, not yet restored from aliases).</summary>
public sealed class PointReference
{
    /// <summary>Separates a position given from the start of a curve.</summary>
    public const string FromStart = "start";

    /// <summary>Separates a position given from the end of a curve.</summary>
    public const string FromEnd = "end";

    private PointReference(PointReferenceKind kind) => Kind = kind;

    /// <summary>Gets the kind of reference.</summary>
    public PointReferenceKind Kind { get; }

    /// <summary>Gets the first grid name of a grid intersection.</summary>
    public string? GridA { get; private init; }

    /// <summary>Gets the second grid name of a grid intersection.</summary>
    public string? GridB { get; private init; }

    /// <summary>Gets a value indicating whether an offset was given.</summary>
    public bool HasOffset { get; private init; }

    /// <summary>Gets the X offset in metres (project frame).</summary>
    public double OffsetX { get; private init; }

    /// <summary>Gets the Y offset in metres (project frame).</summary>
    public double OffsetY { get; private init; }

    /// <summary>Gets the grid name of an <see cref="PointReferenceKind.On"/> reference to a grid; null for a wall.</summary>
    public string? OnGrid { get; private init; }

    /// <summary>Gets the element id of an <see cref="PointReferenceKind.On"/> reference to a wall.</summary>
    public long? OnElementId { get; private init; }

    /// <summary>Gets the normalized position along the curve (0 start, 1 end), or null when a distance is given.</summary>
    public double? At { get; private init; }

    /// <summary>Gets the end the distance is measured from (<see cref="FromStart"/> or <see cref="FromEnd"/>), or null with <see cref="At"/>.</summary>
    public string? From { get; private init; }

    /// <summary>Gets the distance in metres from <see cref="From"/>.</summary>
    public double? Distance { get; private init; }

    /// <summary>Gets the X of the point to snap, in metres.</summary>
    public double NearX { get; private init; }

    /// <summary>Gets the Y of the point to snap, in metres.</summary>
    public double NearY { get; private init; }

    /// <summary>Creates a grid intersection reference.</summary>
    /// <param name="gridA">First grid name.</param>
    /// <param name="gridB">Second grid name.</param>
    /// <param name="offset">Optional offset (dx, dy) in metres.</param>
    /// <returns>The reference.</returns>
    public static PointReference GridIntersection(string gridA, string gridB, (double X, double Y)? offset = null) =>
        new(PointReferenceKind.GridIntersection)
        {
            GridA = gridA,
            GridB = gridB,
            HasOffset = offset is not null,
            OffsetX = offset?.X ?? 0,
            OffsetY = offset?.Y ?? 0,
        };

    /// <summary>Creates a reference to a point at a normalized position on a wall or a grid.</summary>
    /// <param name="grid">Grid name, or null for a wall.</param>
    /// <param name="elementId">Wall id, or null for a grid.</param>
    /// <param name="at">Position from 0 (start) to 1 (end).</param>
    /// <returns>The reference.</returns>
    public static PointReference OnAt(string? grid, long? elementId, double at) =>
        new(PointReferenceKind.On) { OnGrid = grid, OnElementId = elementId, At = at };

    /// <summary>Creates a reference to a point at a distance from one end of a wall or a grid.</summary>
    /// <param name="grid">Grid name, or null for a wall.</param>
    /// <param name="elementId">Wall id, or null for a grid.</param>
    /// <param name="from"><see cref="FromStart"/> or <see cref="FromEnd"/>.</param>
    /// <param name="distance">Distance in metres.</param>
    /// <returns>The reference.</returns>
    public static PointReference OnFrom(string? grid, long? elementId, string from, double distance) =>
        new(PointReferenceKind.On) { OnGrid = grid, OnElementId = elementId, From = from, Distance = distance };

    /// <summary>Creates a snap reference.</summary>
    /// <param name="x">X in metres.</param>
    /// <param name="y">Y in metres.</param>
    /// <returns>The reference.</returns>
    public static PointReference Near(double x, double y) =>
        new(PointReferenceKind.Near) { NearX = x, NearY = y };

    /// <inheritdoc />
    public override string ToString() => Kind.ToString();
}

/// <summary>
/// A plan point the AI may give as <c>[x, y]</c> (metres, project frame) or as a geometric <see cref="PointReference"/> that
/// the add-in resolves exactly before the write is planned (ADR 0033). Reading <see cref="X"/> or <see cref="Y"/> on an
/// unresolved reference throws: a handler can never use a reference as if it were a point.
/// </summary>
[System.Text.Json.Serialization.JsonConverter(typeof(BIMproxy.Contracts.Serialization.PlanPointInputJsonConverter))]
public sealed class PlanPointInput
{
    private readonly double _x;
    private readonly double _y;

    private PlanPointInput(double x, double y)
    {
        _x = x;
        _y = y;
    }

    private PlanPointInput(PointReference reference) => Reference = reference ?? throw new ArgumentNullException(nameof(reference));

    /// <summary>Gets the reference, or null when the point is coordinates.</summary>
    public PointReference? Reference { get; }

    /// <summary>Gets a value indicating whether this is a reference that was not resolved yet.</summary>
    public bool IsReference => Reference is not null;

    /// <summary>Gets X in metres (project frame).</summary>
    /// <exception cref="InvalidOperationException">The point is an unresolved reference.</exception>
    public double X => Reference is null ? _x : throw Unresolved();

    /// <summary>Gets Y in metres (project frame).</summary>
    /// <exception cref="InvalidOperationException">The point is an unresolved reference.</exception>
    public double Y => Reference is null ? _y : throw Unresolved();

    /// <summary>Creates a point from coordinates.</summary>
    /// <param name="x">X in metres.</param>
    /// <param name="y">Y in metres.</param>
    /// <returns>The point.</returns>
    public static PlanPointInput FromCoordinates(double x, double y) => new(x, y);

    /// <summary>Creates a point from a reference.</summary>
    /// <param name="reference">The reference.</param>
    /// <returns>The point.</returns>
    public static PlanPointInput FromReference(PointReference reference) => new(reference);

    /// <inheritdoc />
    public override string ToString() => Reference is null
        ? string.Format(CultureInfo.InvariantCulture, "[{0}, {1}]", _x, _y)
        : "reference " + Reference.Kind;

    private static InvalidOperationException Unresolved() =>
        new("A point reference was not resolved before use: the write pipeline resolves it before Plan.");
}
