// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Linq;
using System.Text.Json;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools.Architecture;
using BIMproxy.Contracts.Tools.Geometry;
using BIMproxy.Contracts.Tools.Structural;
using BIMproxy.Contracts.Tools.Walls;

namespace BIMproxy.Contracts.Tests;

/// <summary>The input type of the geometric references.</summary>
public sealed class PlanPointInputTests
{
    private static PlanPointInput Read(string json) =>
        JsonSerializer.Deserialize(json, ContractsJsonContext.Default.PlanPointInput)!;

    private static string Write(PlanPointInput value) =>
        JsonSerializer.Serialize(value, ContractsJsonContext.Default.PlanPointInput);

    [Fact]
    public void Coordinates_are_read_and_written_as_x_y()
    {
        PlanPointInput point = Read("[1.5, -2]");

        point.IsReference.Should().BeFalse();
        (point.X, point.Y).Should().Be((1.5, -2.0));
        Write(point).Should().Be("[1.5,-2]");
    }

    [Theory]
    [InlineData("{\"grid\":[\"B\",\"2\"]}", PointReferenceKind.GridIntersection)]
    [InlineData("{\"grid\":[\"B\",\"2\"],\"offset\":[0.5,-1]}", PointReferenceKind.GridIntersection)]
    [InlineData("{\"on\":\"A\",\"at\":0.5}", PointReferenceKind.On)]
    [InlineData("{\"on\":4711,\"at\":0}", PointReferenceKind.On)]
    [InlineData("{\"on\":4711,\"from\":\"end\",\"distance\":1.2}", PointReferenceKind.On)]
    [InlineData("{\"near\":[3,4.5]}", PointReferenceKind.Near)]
    public void Each_reference_form_is_read_and_written_as_it_was_sent(string json, PointReferenceKind kind)
    {
        PlanPointInput point = Read(json);

        point.IsReference.Should().BeTrue();
        point.Reference!.Kind.Should().Be(kind);
        Write(point).Should().Be(json);
    }

    [Fact]
    public void The_fields_of_a_reference_are_read()
    {
        PointReference grid = Read("{\"grid\":[\"B\",\"2\"],\"offset\":[0.5,-1]}").Reference!;
        (grid.GridA, grid.GridB, grid.HasOffset, grid.OffsetX, grid.OffsetY).Should().Be(("B", "2", true, 0.5, -1.0));

        PointReference on = Read("{\"on\":\"A\",\"from\":\"start\",\"distance\":2}").Reference!;
        (on.OnGrid, on.OnElementId, on.At, on.From, on.Distance).Should().Be(("A", (long?)null, (double?)null, "start", (double?)2));
    }

    [Theory]
    [InlineData("\"B/2\"")]
    [InlineData("7")]
    [InlineData("[1]")]
    [InlineData("[1, 2, 3]")]
    [InlineData("[1, \"2\"]")]
    [InlineData("{}")]
    [InlineData("{\"x\":1}")]
    [InlineData("{\"x\":1,\"y\":2,\"z\":3}")]
    [InlineData("{\"x\":1,\"y\":\"2\"}")]
    [InlineData("{\"x\":1,\"x\":2,\"y\":2}")]
    [InlineData("{\"x\":1,\"y\":2,\"grid\":[\"B\",\"2\"]}")]
    [InlineData("{\"grid\":[\"B\",\"2\"],\"x\":1,\"y\":2}")]
    [InlineData("{\"grid\":[\"B\"]}")]
    [InlineData("{\"grid\":[\"B\",\"2\",\"3\"]}")]
    [InlineData("{\"grid\":[\"B\",2]}")]
    [InlineData("{\"grid\":[\"B\",\"2\"],\"at\":0.5}")]
    [InlineData("{\"grid\":[\"B\",\"2\"],\"near\":[1,2]}")]
    [InlineData("{\"offset\":[1,2]}")]
    [InlineData("{\"on\":\"A\"}")]
    [InlineData("{\"on\":\"A\",\"at\":0.5,\"distance\":1}")]
    [InlineData("{\"on\":\"A\",\"at\":0.5,\"from\":\"start\",\"distance\":1}")]
    [InlineData("{\"on\":\"A\",\"from\":\"middle\",\"distance\":1}")]
    [InlineData("{\"on\":\"A\",\"from\":\"start\"}")]
    [InlineData("{\"on\":true,\"at\":0.5}")]
    [InlineData("{\"on\":\"A\",\"at\":\"half\"}")]
    [InlineData("{\"near\":[1]}")]
    [InlineData("{\"near\":[1,2],\"near\":[1,2]}")]
    [InlineData("{\"near\":[1,2],\"extra\":1}")]
    public void Anything_else_is_refused_with_the_sentence_of_the_forms(string json)
    {
        Action act = () => Read(json);

        act.Should().Throw<JsonException>().WithMessage("*A point is [x, y] in metres (an object {x, y} is read the same way), or a reference: {grid:[a,b]}, {on:..,at:..}, {near:[x,y]}.*");
    }

    [Theory]
    [InlineData("{\"x\":1.5,\"y\":-2}")]
    [InlineData("{\"y\":-2,\"x\":1.5}")]
    [InlineData("{\"X\":1.5,\"Y\":-2}")]
    public void A_literal_object_is_read_exactly_like_the_array(string json)
    {
        PlanPointInput point = Read(json);

        point.IsReference.Should().BeFalse();
        (point.X, point.Y).Should().Be((1.5, -2.0));
        Write(point).Should().Be("[1.5,-2]");
    }

    [Fact]
    public void A_literal_object_is_accepted_in_every_point_field_with_references_mixed_in()
    {
        CreateWallRequest wall = JsonSerializer.Deserialize(
            "{\"points\":[{\"x\":0,\"y\":0},[1,0],{\"grid\":[\"B\",\"2\"]},{\"x\":3,\"y\":4}],\"baseLevelId\":5,\"height\":3}",
            ContractsJsonContext.Default.CreateWallRequest)!;
        wall.Points.Select(p => p.IsReference).Should().Equal(false, false, true, false);
        (wall.Points[0].X, wall.Points[3].Y).Should().Be((0.0, 4.0));

        CreateRoomRequest room = JsonSerializer.Deserialize("{\"levelId\":5,\"point\":{\"x\":1,\"y\":2}}", ContractsJsonContext.Default.CreateRoomRequest)!;
        (room.Point!.X, room.Point.Y).Should().Be((1.0, 2.0));

        CreateBeamRequest beam = JsonSerializer.Deserialize(
            "{\"start\":{\"x\":0,\"y\":1},\"end\":{\"near\":[5,1]},\"levelId\":5}", ContractsJsonContext.Default.CreateBeamRequest)!;
        (beam.Start!.X, beam.Start.Y).Should().Be((0.0, 1.0));
        beam.End!.Reference!.Kind.Should().Be(PointReferenceKind.Near);

        PlaceInstanceRequest place = JsonSerializer.Deserialize(
            "{\"typeId\":9,\"levelId\":5,\"point\":{\"x\":7,\"y\":8}}", ContractsJsonContext.Default.PlaceInstanceRequest)!;
        (place.Point.X, place.Point.Y).Should().Be((7.0, 8.0));
    }

    [Fact]
    public void An_unresolved_reference_cannot_be_read_as_a_point()
    {
        PlanPointInput point = Read("{\"grid\":[\"B\",\"2\"]}");

        Func<double> x = () => point.X;
        Func<double> y = () => point.Y;

        x.Should().Throw<InvalidOperationException>();
        y.Should().Throw<InvalidOperationException>();
        point.ToString().Should().NotBeNull();
    }

    [Fact]
    public void A_wall_request_takes_coordinates_and_references_in_one_list()
    {
        const string Json = "{\"points\":[[0,0],{\"grid\":[\"B\",\"2\"]},{\"near\":[1,1]}],\"baseLevelId\":5,\"height\":3}";

        CreateWallRequest request = JsonSerializer.Deserialize(Json, ContractsJsonContext.Default.CreateWallRequest)!;

        request.Points.Should().HaveCount(3);
        request.Points[0].IsReference.Should().BeFalse();
        request.Points[1].Reference!.GridA.Should().Be("B");
        request.Points[2].Reference!.Kind.Should().Be(PointReferenceKind.Near);
    }
}
