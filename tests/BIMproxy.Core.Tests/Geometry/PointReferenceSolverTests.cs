// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Tools.Geometry;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Geometry.References;

namespace BIMproxy.Core.Tests.Geometry;

/// <summary>Resolution of the references against a model: exact, and a mistake is an error that lists the candidates.</summary>
public sealed class PointReferenceSolverTests
{
    private static readonly GridEntry[] DefaultGrids =
    [
        new("A", false, new PlanLine(0, 0, 0, 20)),
        new("B", false, new PlanLine(-2, 5, 30, 5)),
        new("1", false, new PlanLine(10, -2, 10, 22)),
        new("2", false, new PlanLine(-2, 0, 30, 0)),
        new("C", true, null),
        new("PAR", false, new PlanLine(-2, 9, 30, 9)),
    ];

    private static PointReferenceSolver Solver(FakeSource? source = null, Func<string, string>? restore = null, long? level = null) =>
        new(source ?? new FakeSource(), restore ?? (name => name), level);

    private static PointReference Ref(string json) =>
        System.Text.Json.JsonSerializer.Deserialize(json, BIMproxy.Contracts.Serialization.ContractsJsonContext.Default.PlanPointInput)!.Reference!;

    [Fact]
    public void A_grid_crossing_is_the_exact_intersection_with_its_offset()
    {
        ResolvedPoint point = Solver().Resolve(Ref("{\"grid\":[\"B\",\"1\"],\"offset\":[0.25,-0.5]}"));

        (point.X, point.Y).Should().Be((10.25, 4.5));
        PointReferenceWalker.Render(point.Effective).Should().Be("{\"grid\":[\"B\",\"1\"],\"offset\":[0.25,-0.5]}");
    }

    [Fact]
    public void Grid_names_match_exactly_then_without_case()
    {
        var source = new FakeSource(new GridEntry("b", false, new PlanLine(0, 1, 5, 1)), new GridEntry("B", false, new PlanLine(0, 2, 5, 2)), new GridEntry("x", false, new PlanLine(1, 0, 1, 5)));

        Solver(source).Resolve(Ref("{\"grid\":[\"B\",\"X\"]}")).Y.Should().Be(2, "the exact match wins");
        Solver(source).Resolve(Ref("{\"grid\":[\"b\",\"X\"]}")).Y.Should().Be(1);
        Action ambiguous = () => Solver(new FakeSource(new GridEntry("ab", false, new PlanLine(0, 1, 5, 1)), new GridEntry("AB", false, new PlanLine(0, 2, 5, 2)), new GridEntry("x", false, new PlanLine(1, 0, 1, 5)))).Resolve(Ref("{\"grid\":[\"Ab\",\"x\"]}"));
        ambiguous.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.InvalidArguments);
    }

    [Fact]
    public void A_name_holding_an_alias_is_restored_before_the_lookup()
    {
        var source = new FakeSource(new GridEntry("Canary-Axis", false, new PlanLine(0, 0, 0, 5)), new GridEntry("2", false, new PlanLine(-1, 3, 5, 3)));

        ResolvedPoint point = Solver(source, name => name == "PROJECT_1" ? "Canary-Axis" : name).Resolve(Ref("{\"grid\":[\"PROJECT_1\",\"2\"]}"));

        (point.X, point.Y).Should().Be((0.0, 3.0));
        point.Effective.GridA.Should().Be("Canary-Axis");
    }

    [Fact]
    public void An_unknown_grid_is_reference_not_found_and_lists_the_candidates_as_model_text()
    {
        BimproxyException error = Capture(() => Solver().Resolve(Ref("{\"grid\":[\"Z\",\"1\"]}")));

        error.Code.Should().Be(ErrorCodes.ReferenceNotFound);
        error.Details!["grids"].Value.Should().Be("A, B, 1, 2, C, PAR");
        error.Details["grids"].Class.Should().Be(BIMproxy.Contracts.Privacy.DataClass.Technical);
        error.Message.Should().NotContain("Z", "the message never echoes names: they go through the classified details");
    }

    [Fact]
    public void The_candidates_are_at_most_ten_names()
    {
        GridEntry[] many = Enumerable.Range(1, 25).Select(i => new GridEntry("G" + i, false, new PlanLine(i, 0, i, 5))).ToArray();

        BimproxyException error = Capture(() => Solver(new FakeSource(many)).Resolve(Ref("{\"grid\":[\"Q\",\"G1\"]}")));

        error.Details!["grids"].Value.Split(',').Should().HaveCount(10);
    }

    [Fact]
    public void Parallel_grids_do_not_intersect()
    {
        BimproxyException error = Capture(() => Solver().Resolve(Ref("{\"grid\":[\"B\",\"PAR\"]}")));

        error.Code.Should().Be(ErrorCodes.ReferenceNotFound);
    }

    [Fact]
    public void A_curved_grid_is_refused_with_a_hint()
    {
        BimproxyException error = Capture(() => Solver().Resolve(Ref("{\"grid\":[\"C\",\"1\"]}")));

        error.Code.Should().Be(ErrorCodes.InvalidArguments);
        error.Hint.Should().NotBeNullOrEmpty();
    }

    [Theory]
    [InlineData("{\"on\":\"A\",\"at\":0}", 0, 0)]
    [InlineData("{\"on\":\"A\",\"at\":0.5}", 0, 10)]
    [InlineData("{\"on\":\"A\",\"at\":1}", 0, 20)]
    [InlineData("{\"on\":\"A\",\"from\":\"start\",\"distance\":3}", 0, 3)]
    [InlineData("{\"on\":\"A\",\"from\":\"end\",\"distance\":3}", 0, 17)]
    [InlineData("{\"on\":77,\"at\":0.5}", 5, 7)]
    public void A_point_on_a_grid_or_a_wall(string json, double x, double y)
    {
        var source = new FakeSource { Wall = (77, new PlanLine(5, 4, 5, 10)) };

        ResolvedPoint point = Solver(source).Resolve(Ref(json));

        (point.X, point.Y).Should().Be((x, y));
    }

    [Theory]
    [InlineData("{\"on\":\"A\",\"at\":1.01}")]
    [InlineData("{\"on\":\"A\",\"at\":-0.1}")]
    [InlineData("{\"on\":\"A\",\"from\":\"start\",\"distance\":20.5}")]
    [InlineData("{\"on\":\"A\",\"from\":\"end\",\"distance\":-1}")]
    [InlineData("{\"on\":\"C\",\"at\":0.5}")]
    public void A_position_outside_the_curve_is_invalid_arguments(string json)
    {
        Capture(() => Solver().Resolve(Ref(json))).Code.Should().Be(ErrorCodes.InvalidArguments);
    }

    [Fact]
    public void A_wall_id_that_is_missing_not_a_wall_or_curved_is_refused()
    {
        var source = new FakeSource { Wall = (77, new PlanLine(0, 0, 1, 0)) };

        Capture(() => Solver(source).Resolve(Ref("{\"on\":99,\"at\":0.5}"))).Code.Should().Be(ErrorCodes.ReferenceNotFound);
        Capture(() => Solver(source).Resolve(Ref("{\"on\":5,\"at\":0.5}"))).Code.Should().Be(ErrorCodes.InvalidArguments);
        Capture(() => Solver(source).Resolve(Ref("{\"on\":6,\"at\":0.5}"))).Code.Should().Be(ErrorCodes.InvalidArguments);
    }

    [Fact]
    public void A_snap_takes_the_nearest_wall_end_or_grid_crossing_within_thirty_centimetres()
    {
        var source = new FakeSource { Ends = [new PlanXY(3, 3)] };

        Solver(source).Resolve(Ref("{\"near\":[3.12,3]}")).Should().Match<ResolvedPoint>(p => p.X == 3 && p.Y == 3);
        Solver(source).Resolve(Ref("{\"near\":[10.1,5.05]}")).Should().Match<ResolvedPoint>(p => p.X == 10 && p.Y == 5, "the crossing of B and 1");
        Capture(() => Solver(source).Resolve(Ref("{\"near\":[3.5,3]}"))).Code.Should().Be(ErrorCodes.ReferenceNotFound);
    }

    [Fact]
    public void A_snap_tie_is_refused_and_the_level_reaches_the_source()
    {
        var source = new FakeSource { Ends = [new PlanXY(3.1, 3), new PlanXY(2.9, 3)] };

        Capture(() => Solver(source, level: 12).Resolve(Ref("{\"near\":[3,3]}"))).Code.Should().Be(ErrorCodes.InvalidArguments);
        source.LevelsAsked.Should().Equal(12L);
    }

    private static BimproxyException Capture(Action action)
    {
        try
        {
            action();
        }
        catch (BimproxyException error)
        {
            return error;
        }

        throw new InvalidOperationException("No error was raised.");
    }

    internal sealed class FakeSource : IReferenceSource
    {
        private readonly IReadOnlyList<GridEntry> _grids;

        public FakeSource(params GridEntry[] grids) => _grids = grids.Length == 0 ? DefaultGrids : grids;

        public (long Id, PlanLine Line)? Wall { get; init; }

        public IReadOnlyList<PlanXY> Ends { get; init; } = [];

        public List<long?> LevelsAsked { get; } = [];

        public int GridReads { get; private set; }

        public IReadOnlyList<GridEntry> Grids()
        {
            GridReads++;
            return _grids;
        }

        public WallLookup GetWall(long elementId, out PlanLine line)
        {
            line = default;
            if (Wall is { } wall && wall.Id == elementId)
            {
                line = wall.Line;
                return WallLookup.Ok;
            }

            return elementId switch { 5 => WallLookup.NotAWall, 6 => WallLookup.NotStraight, _ => WallLookup.NotFound };
        }

        public IReadOnlyList<PlanXY> WallEnds(long? levelId)
        {
            LevelsAsked.Add(levelId);
            return Ends;
        }
    }
}
