// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

namespace BIMproxy.Core.Verification;

/// <summary>Tolerances and limits of the verification rules (ADR 0031 sections 4 and 5). Metres and degrees. One place, no setting.</summary>
public static class VerificationTolerances
{
    /// <summary>Overlap: the axes of two walls are within this distance (metres).</summary>
    public const double OverlapAxisDistance = 0.01;

    /// <summary>Overlap: the axes of two walls make at most this angle (degrees).</summary>
    public const double OverlapAngle = 0.1;

    /// <summary>Overlap: the common length must exceed this (metres).</summary>
    public const double OverlapMinCommonLength = 0.05;

    /// <summary>Two height ranges intersect when they share more than this (metres).</summary>
    public const double HeightOverlap = 0.001;

    /// <summary>Near miss: smallest gap reported (metres).</summary>
    public const double NearMissMinGap = 0.001;

    /// <summary>Near miss: largest gap reported (metres).</summary>
    public const double NearMissMaxGap = 0.50;

    /// <summary>Off axis: walls shorter than this are ignored (metres).</summary>
    public const double OffAxisMinLength = 0.20;

    /// <summary>Off axis: smallest angle to the nearest grid direction reported (degrees).</summary>
    public const double OffAxisMinAngle = 0.01;

    /// <summary>Off axis: largest angle to the nearest grid direction reported (degrees).</summary>
    public const double OffAxisMaxAngle = 1.0;

    /// <summary>A room whose area is not above this (square metres) has no area.</summary>
    public const double RoomMinArea = 1e-6;

    /// <summary>Walls shorter than this (metres) are treated as zero length and ignored.</summary>
    public const double MinWallLength = 1e-6;

    /// <summary>Default comparison budget of the rules that compare wall pairs.</summary>
    public const int DefaultWallComparisons = 5_000_000;
}

/// <summary>Work caps of one evaluation. The defaults are the product values; tests lower them.</summary>
/// <param name="MaxWallComparisons">Maximum wall pairs compared by each of the overlap and near miss rules.</param>
/// <param name="MaxDuplicateComparisons">Maximum pairs compared by the duplicate rule.</param>
public sealed record VerificationOptions(
    int MaxWallComparisons = VerificationTolerances.DefaultWallComparisons,
    int MaxDuplicateComparisons = BIMproxy.Core.Analysis.RelationshipRules.DefaultMaxComparisons);
