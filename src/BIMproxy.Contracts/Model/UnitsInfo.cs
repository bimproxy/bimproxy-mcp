// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

namespace BIMproxy.Contracts.Model;

/// <summary>Units and coordinate system used by the numeric values of a response. Never implicit.</summary>
/// <param name="Length">Length unit symbol, e.g. <c>m</c>.</param>
/// <param name="Coordinates">Coordinate system: <c>internal</c>, <c>project</c> or <c>shared</c>.</param>
public sealed record UnitsInfo(string Length, string Coordinates)
{
    /// <summary>Metres in the project coordinate system (project base point). The BIMproxy default.</summary>
    public static UnitsInfo MetresProject { get; } = new("m", "project");
}
