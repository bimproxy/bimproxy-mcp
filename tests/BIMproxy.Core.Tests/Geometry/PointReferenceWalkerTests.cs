// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools.Architecture;
using BIMproxy.Contracts.Tools.Meta;
using BIMproxy.Contracts.Tools.Structural;
using BIMproxy.Contracts.Tools.Walls;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Geometry.References;

namespace BIMproxy.Core.Tests.Geometry;

/// <summary>The walk of a request: references become coordinates, a request without any is returned as it is.</summary>
public sealed class PointReferenceWalkerTests
{
    private static CreateWallRequest Wall(string points) =>
        JsonSerializer.Deserialize("{\"points\":" + points + ",\"baseLevelId\":5,\"height\":3}", ContractsJsonContext.Default.CreateWallRequest)!;

    private static PointReferenceSolver Solver(PointReferenceSolverTests.FakeSource source) => new(source, name => name, null);

    [Fact]
    public void A_request_without_reference_is_returned_as_it_is_and_reads_no_grid()
    {
        var source = new FailingSource();
        CreateWallRequest request = Wall("[[0,0],[4,0],[4,3]]");

        CreateWallRequest result = PointReferenceWalker.Resolve(
            request,
            ContractsJsonContext.Default.CreateWallRequest,
            reference => new PointReferenceSolver(source, name => name, null).Resolve(reference),
            out IReadOnlyList<ResolvedReference>? resolved);

        result.Should().BeSameAs(request);
        resolved.Should().BeNull();
    }

    [Fact]
    public void A_request_type_without_a_point_input_is_returned_as_it_is()
    {
        UndoActionRequest request = JsonSerializer.Deserialize("{\"callId\":\"c1\"}", ContractsJsonContext.Default.UndoActionRequest)!;

        UndoActionRequest result = PointReferenceWalker.Resolve(request, ContractsJsonContext.Default.UndoActionRequest, _ => throw new InvalidOperationException(), out IReadOnlyList<ResolvedReference>? resolved);

        result.Should().BeSameAs(request);
        resolved.Should().BeNull();
    }

    [Fact]
    public void References_become_coordinates_in_order_and_are_listed()
    {
        var source = new PointReferenceSolverTests.FakeSource();
        CreateWallRequest request = Wall("[{\"grid\":[\"A\",\"B\"]},[7,8],{\"grid\":[\"B\",\"1\"],\"offset\":[0,1]}]");

        CreateWallRequest result = PointReferenceWalker.Resolve(request, ContractsJsonContext.Default.CreateWallRequest, Solver(source).Resolve, out IReadOnlyList<ResolvedReference>? resolved);

        result.Points.Select(p => p.IsReference).Should().AllBeEquivalentTo(false);
        result.Points.Select(p => (p.X, p.Y)).Should().Equal((0.0, 5.0), (7.0, 8.0), (10.0, 6.0));
        resolved!.Select(r => (r.X, r.Y)).Should().Equal((0.0, 5.0), (10.0, 6.0));
        resolved![0].Reference.Value.Should().Be("{\"grid\":[\"A\",\"B\"]}");
        resolved[0].Reference.Class.Should().Be(BIMproxy.Contracts.Privacy.DataClass.Technical);
        source.GridReads.Should().BeGreaterThan(0);
        result.BaseLevelId.Should().Be(5);
    }

    [Fact]
    public void Single_point_fields_of_the_room_the_beam_and_the_instance_are_resolved()
    {
        var source = new PointReferenceSolverTests.FakeSource();

        CreateRoomRequest room = PointReferenceWalker.Resolve(
            JsonSerializer.Deserialize("{\"levelId\":5,\"point\":{\"grid\":[\"A\",\"B\"]}}", ContractsJsonContext.Default.CreateRoomRequest)!,
            ContractsJsonContext.Default.CreateRoomRequest,
            Solver(source).Resolve,
            out _);
        room.Point!.IsReference.Should().BeFalse();
        (room.Point.X, room.Point.Y).Should().Be((0.0, 5.0));

        CreateBeamRequest beam = PointReferenceWalker.Resolve(
            JsonSerializer.Deserialize("{\"levelId\":5,\"start\":{\"grid\":[\"A\",\"B\"]},\"end\":{\"grid\":[\"1\",\"B\"]}}", ContractsJsonContext.Default.CreateBeamRequest)!,
            ContractsJsonContext.Default.CreateBeamRequest,
            Solver(source).Resolve,
            out IReadOnlyList<ResolvedReference>? resolved);
        (beam.Start!.X, beam.End!.X).Should().Be((0.0, 10.0));
        resolved.Should().HaveCount(2);

        PlaceInstanceRequest instance = PointReferenceWalker.Resolve(
            JsonSerializer.Deserialize("{\"typeId\":9,\"levelId\":5,\"point\":{\"grid\":[\"1\",\"2\"],\"offset\":[0.3,0.4]}}", ContractsJsonContext.Default.PlaceInstanceRequest)!,
            ContractsJsonContext.Default.PlaceInstanceRequest,
            Solver(source).Resolve,
            out _);
        (instance.Point.X, instance.Point.Y).Should().Be((10.3, 0.4));
    }

    [Fact]
    public void At_most_twenty_references_are_listed_but_all_are_resolved()
    {
        string points = "[" + string.Join(",", Enumerable.Repeat("{\"grid\":[\"A\",\"B\"]}", 25)) + "]";

        CreateWallRequest result = PointReferenceWalker.Resolve(Wall(points), ContractsJsonContext.Default.CreateWallRequest, Solver(new PointReferenceSolverTests.FakeSource()).Resolve, out IReadOnlyList<ResolvedReference>? resolved);

        result.Points.Should().HaveCount(25).And.OnlyContain(p => !p.IsReference);
        resolved.Should().HaveCount(20);
    }

    [Fact]
    public void A_failing_reference_stops_the_walk_with_its_error()
    {
        Action act = () => PointReferenceWalker.Resolve(Wall("[[0,0],{\"grid\":[\"Z\",\"2\"]}]"), ContractsJsonContext.Default.CreateWallRequest, Solver(new PointReferenceSolverTests.FakeSource()).Resolve, out _);

        act.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.ReferenceNotFound);
    }

    private sealed class FailingSource : IReferenceSource
    {
        public IReadOnlyList<GridEntry> Grids() => throw new InvalidOperationException("The grids must not be read.");

        public WallLookup GetWall(long elementId, out PlanLine line) => throw new InvalidOperationException("The walls must not be read.");

        public IReadOnlyList<PlanXY> WallEnds(long? levelId) => throw new InvalidOperationException("The walls must not be read.");
    }
}
