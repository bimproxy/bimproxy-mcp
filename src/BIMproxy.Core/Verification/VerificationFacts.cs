// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using BIMproxy.Contracts.Model;
using BIMproxy.Core.Analysis;
using BIMproxy.Core.Rules;

namespace BIMproxy.Core.Verification;

// Interface between the probes (BIMproxy.Revit/Verification, read the facts in Revit) and the rules
// (BIMproxy.Core/Verification, turn facts into a WriteCheck). Plain immutable records, no Revit type.
// Conventions for every member: lengths and coordinates in metres in the PROJECT frame (never shared coordinates),
// angles in degrees, areas in square metres, ids are 64-bit ElementId values. See docs/adr/0031-post-write-verification.md.

/// <summary>A straight wall (curved walls are out of the first version).</summary>
/// <param name="Id">Element id of the wall.</param>
/// <param name="TypeId">Element id of the wall type.</param>
/// <param name="LevelId">Element id of the base level; 0 when none.</param>
/// <param name="StartX">X of the start of the location line, metres, project frame.</param>
/// <param name="StartY">Y of the start of the location line, metres, project frame.</param>
/// <param name="EndX">X of the end of the location line, metres, project frame.</param>
/// <param name="EndY">Y of the end of the location line, metres, project frame.</param>
/// <param name="BaseElevation">Elevation of the bottom of the wall, metres, project frame (Z).</param>
/// <param name="TopElevation">Elevation of the top of the wall, metres, project frame (Z).</param>
/// <param name="Thickness">Wall thickness, metres.</param>
/// <param name="IsStraight">True for a straight wall; rules ignore a wall where this is false.</param>
/// <param name="JoinedAtStart">True when another wall is joined at the start of the location line.</param>
/// <param name="JoinedAtEnd">True when another wall is joined at the end of the location line.</param>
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
/// <param name="Id">Element id of the grid.</param>
/// <param name="DirX">X of the unit direction vector, project frame (dimensionless).</param>
/// <param name="DirY">Y of the unit direction vector, project frame (dimensionless).</param>
public sealed record GridFact(long Id, double DirX, double DirY);

/// <summary>A room.</summary>
/// <param name="Id">Element id of the room.</param>
/// <param name="IsPlaced">True when the room has a location.</param>
/// <param name="Area">Area in square metres; 0 when the room is not enclosed.</param>
public sealed record RoomFact(long Id, bool IsPlaced, double Area);

/// <summary>A hosted instance (door, window).</summary>
/// <param name="Id">Element id of the instance.</param>
/// <param name="HasHost">True when the instance has a host.</param>
public sealed record HostedFact(long Id, bool HasHost);

/// <summary>A level-based element.</summary>
/// <param name="Id">Element id of the element.</param>
/// <param name="HasLevel">True when the element has a level.</param>
public sealed record LevelBasedFact(long Id, bool HasLevel);

/// <summary>A touched element with its category and type, for the practice charter (ADR 0034).</summary>
/// <param name="Id">Element id of the element.</param>
/// <param name="CategoryId">Built-in category id, for example <c>OST_Walls</c>; empty when unknown.</param>
/// <param name="CategoryName">Category name; empty when unknown.</param>
/// <param name="TypeName">Name of the type of the element.</param>
public sealed record TypedElementFact(long Id, string CategoryId, string CategoryName, string TypeName);

/// <summary>A warning or failure Revit raised during the write.</summary>
/// <param name="Severity">Severity as captured by the write pipeline (for example <c>warning</c>, <c>error</c>).</param>
/// <param name="ElementIds">Ids of the elements concerned, possibly empty.</param>
/// <param name="Text">Text of the warning as Revit wrote it (model text, anonymized at egress).</param>
public sealed record RevitWarningFact(string Severity, IReadOnlyList<long> ElementIds, ModelText Text);

/// <summary>What the probes did not examine.</summary>
/// <param name="Reason">Reason, one of <c>WriteCheckSkipReasons</c>.</param>
/// <param name="Code">The rule concerned (one of <c>WriteCheckCodes</c>); null when the whole verification is concerned.</param>
/// <param name="Examined">Elements examined; 0 when not a sample.</param>
/// <param name="Total">Elements in all; 0 when not a sample.</param>
public sealed record SampleFact(string Reason, string? Code, int Examined, int Total);

/// <summary>Everything the rules need to verify one write. Lists are empty, never null.</summary>
/// <param name="TouchedWalls">Straight and curved walls created or modified by the write.</param>
/// <param name="NeighbourWalls">Walls the write did not touch that are close to a touched wall.</param>
/// <param name="Grids">Every straight grid of the document (models have few; off_axis needs the nearest direction).</param>
/// <param name="TouchedRooms">Rooms created or modified by the write.</param>
/// <param name="TouchedHosted">Touched hosted instances (doors, windows).</param>
/// <param name="TouchedLevelBased">Touched elements of level-based categories.</param>
/// <param name="TouchedDuplicateCandidates">Duplicate candidates for the touched elements (positions in metres, project frame).</param>
/// <param name="NeighbourDuplicateCandidates">Duplicate candidates for untouched elements close to touched ones.</param>
/// <param name="Warnings">Warnings and failures Revit raised during the write.</param>
/// <param name="Samples">What was not examined.</param>
/// <param name="ExaminedCount">Touched elements examined (the <c>checked</c> of the report).</param>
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
    /// <summary>Gets the elements the write created or whose type it changed, with category and type name. Filled only when <see cref="Charter"/> is set.</summary>
    public IReadOnlyList<TypedElementFact> TouchedTypes { get; init; } = [];

    /// <summary>Gets the practice charter to test the touched types against; null when there is none (nothing is read or tested).</summary>
    public PracticeCharter? Charter { get; init; }
}
