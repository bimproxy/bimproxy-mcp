// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

namespace BIMproxy.Contracts.Tools.Geometry;

/// <summary>Description text shared by the five fields that take a <see cref="PlanPointInput"/> (size-budgeted).</summary>
public static class PointReferenceText
{
    /// <summary>The reference forms, in the shortest wording an AI uses correctly.</summary>
    public const string Forms =
        "{grid:[\"B\",\"2\"],offset:[dx,dy]?} grid crossing; {on:wallId|gridName,at:0-1} or {on,from:\"start\"|\"end\",distance:m}; " +
        "{near:[x,y]} snaps to a wall end or crossing within 0.3 m. Response 'resolved' gives the points.";
}
