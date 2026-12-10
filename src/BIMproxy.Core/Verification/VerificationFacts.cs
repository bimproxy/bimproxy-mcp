// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using BIMproxy.Contracts.Model;
using BIMproxy.Core.Analysis;
using BIMproxy.Core.Rules;

namespace BIMproxy.Core.Verification;

// Facts between the probes (BIMproxy.Revit/Verification) and the rules (this folder). Plain immutable records, no
// Revit type.
// Units: metres in the PROJECT frame (never shared coordinates), degrees, square metres, 64-bit ElementId. ADR 0031.

/// <summary>A straight wall (curved walls are out of the first version).</summary>
public sealed record WallFact(
    long Id,
    long TypeId,
    long LevelId,
    double StartX,
    double StartY,
    double EndX,
    double EndY,
    double BaseElevation,
    double TopElevation,
    double Thickness,
    bool IsStraight,
    bool JoinedAtStart,
    bool JoinedAtEnd);

/// <summary>A straight grid line.</summary>
public sealed record GridFact(long Id, double DirX, double DirY);

/// <summary>A room.</summary>
/// <param name="Id">Element id of the room</param>
/// <param name="IsPlaced">True when the room has a location</param>
/// <param name="Area">Area in square metres; 0 when the room is not enclosed</param>
public sealed record RoomFact(long Id, bool IsPlaced, double Area);

/// <summary>A hosted instance (door, window).</summary>
public sealed record HostedFact(long Id, bool HasHost);

/// <summary>A level-based element.</summary>
public sealed record LevelBasedFact(long Id, bool HasLevel);

/// <summary>A touched element with its category and type, for the practice charter (ADR 0034).</summary>
public sealed record TypedElementFact(long Id, string CategoryId, string CategoryName, string TypeName);

/// <summary>A warning or failure Revit raised during the write.</summary>
public sealed record RevitWarningFact(string Severity, IReadOnlyList<long> ElementIds, ModelText Text);

/// <summary>What the probes did not examine.</summary>
/// <param name="Reason">Reason, one of <c>WriteCheckSkipReasons</c></param>
/// <param name="Code">The rule concerned (one of <c>WriteCheckCodes</c>)</param>
/// <param name="Examined">Elements examined; 0 when not a sample</param>
/// <param name="Total">Elements in all; 0 when not a sample</param>
public sealed record SampleFact(string Reason, string? Code, int Examined, int Total);

/// <summary>Everything the rules need to verify one write. Lists are empty, never null.</summary>
public sealed record VerificationFacts(
    IReadOnlyList<WallFact> TouchedWalls,
    IReadOnlyList<WallFact> NeighbourWalls,
    IReadOnlyList<GridFact> Grids,
    IReadOnlyList<RoomFact> TouchedRooms,
    IReadOnlyList<HostedFact> TouchedHosted,
    IReadOnlyList<LevelBasedFact> TouchedLevelBased,
    IReadOnlyList<DuplicateCandidate> TouchedDuplicateCandidates,
    IReadOnlyList<DuplicateCandidate> NeighbourDuplicateCandidates,
    IReadOnlyList<RevitWarningFact> Warnings,
    IReadOnlyList<SampleFact> Samples,
    int ExaminedCount)
{
    /// <summary>Gets the elements the write created or whose type it changed, with category and type name.</summary>
    public IReadOnlyList<TypedElementFact> TouchedTypes { get; init; } = [];

    /// <summary>Gets the practice charter to test the touched types against; null when there is none.</summary>
    public PracticeCharter? Charter { get; init; }
}
