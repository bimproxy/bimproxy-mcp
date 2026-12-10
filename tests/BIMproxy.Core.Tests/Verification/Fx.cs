// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Responses;
using BIMproxy.Core.Analysis;
using BIMproxy.Core.Verification;

namespace BIMproxy.Core.Tests.Verification;

/// <summary>Builders of facts for the rule tests. Every layout can be rotated by an arbitrary angle (degrees) about the origin.</summary>
internal static class Fx
{
    public static WallFact Wall(
        long id,
        double x1,
        double y1,
        double x2,
        double y2,
        double rot = 0,
        double baseZ = 0,
        double topZ = 3,
        double thickness = 0.2,
        long type = 1,
        bool joinedStart = false,
        bool joinedEnd = false,
        bool straight = true)
    {
        (double sx, double sy) = Rotate(x1, y1, rot);
        (double ex, double ey) = Rotate(x2, y2, rot);
        return new WallFact(id, type, 1, sx, sy, ex, ey, baseZ, topZ, thickness, straight, joinedStart, joinedEnd);
    }

    public static (double X, double Y) Rotate(double x, double y, double deg)
    {
        double r = deg * Math.PI / 180;
        return ((x * Math.Cos(r)) - (y * Math.Sin(r)), (x * Math.Sin(r)) + (y * Math.Cos(r)));
    }

    public static GridFact Grid(long id, double deg)
    {
        double r = deg * Math.PI / 180;
        return new GridFact(id, Math.Cos(r), Math.Sin(r));
    }

    public static VerificationFacts Facts(
        IReadOnlyList<WallFact>? touched = null,
        IReadOnlyList<WallFact>? neighbours = null,
        IReadOnlyList<GridFact>? grids = null,
        IReadOnlyList<RoomFact>? rooms = null,
        IReadOnlyList<HostedFact>? hosted = null,
        IReadOnlyList<LevelBasedFact>? levelBased = null,
        IReadOnlyList<DuplicateCandidate>? touchedCandidates = null,
        IReadOnlyList<DuplicateCandidate>? neighbourCandidates = null,
        IReadOnlyList<RevitWarningFact>? warnings = null,
        IReadOnlyList<SampleFact>? samples = null,
        int examined = 1) =>
        new(
            touched ?? [],
            neighbours ?? [],
            grids ?? [],
            rooms ?? [],
            hosted ?? [],
            levelBased ?? [],
            touchedCandidates ?? [],
            neighbourCandidates ?? [],
            warnings ?? [],
            samples ?? [],
            examined);

    public static VerificationFacts Walls(IReadOnlyList<WallFact> touched, IReadOnlyList<WallFact>? neighbours = null, IReadOnlyList<GridFact>? grids = null) =>
        Facts(touched, neighbours, grids, examined: touched.Count);

    public static DuplicateCandidate Candidate(long id, double x, double y, double z = 0, long category = 10, long type = 1) =>
        new(id, category, type, false, x, y, z, 0, 0, 0, 0);

    public static DuplicateCandidate CurveCandidate(long id, double x1, double y1, double x2, double y2, long category = -2000011, long type = 1) =>
        new(id, category, type, true, x1, y1, 0, x2, y2, 0, 0);

    public static RevitWarningFact Warning(string text, params long[] ids) => new("warning", ids, new ModelText(text, false));

    public static WriteCheckIssue? Issue(WriteCheck? check, string code) => check?.Issues?.FirstOrDefault(i => i.Code == code);
}
