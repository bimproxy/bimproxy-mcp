// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Text.Json;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools.Architecture;

namespace BIMproxy.Contracts.Tests;

public sealed class OutlineArcsContractTests
{
    [Fact]
    public void A_floor_reads_arcs_and_holes_with_their_own_arcs()
    {
        CreateFloorRequest? request = JsonSerializer.Deserialize(
            "{\"levelId\":3,\"outline\":[[0,0],[4,0],[4,6],[0,6]],\"arcs\":[{\"segment\":2,\"through\":[7,3]}]," +
            "\"holes\":[{\"outline\":[[1,2],[3,2]],\"arcs\":[{\"segment\":1,\"through\":[2,3]},{\"segment\":2,\"through\":[2,1]}]},{\"outline\":[[1,4],[2,4],[2,5]]}]}",
            ContractsJsonContext.Default.CreateFloorRequest);

        request!.Arcs.Should().ContainSingle().Which.Segment.Should().Be(2);
        request.Holes.Should().HaveCount(2);
        request.Holes![0].Outline.Should().HaveCount(2);
        request.Holes[0].Arcs.Should().HaveCount(2);
        request.Holes[1].Arcs.Should().BeNull();
    }

    [Fact]
    public void Ceilings_and_roofs_take_the_same_arguments()
    {
        const string json = "{\"levelId\":3,\"outline\":[[0,0],[4,0],[4,6]],\"arcs\":[{\"segment\":1,\"through\":[2,-1]}],\"holes\":[{\"outline\":[[1,1],[2,1],[2,2]]}]";

        JsonSerializer.Deserialize(json + ",\"offset\":2.6}", ContractsJsonContext.Default.CreateCeilingRequest)!.Holes.Should().ContainSingle();
        JsonSerializer.Deserialize(json + ",\"slopeDegrees\":20}", ContractsJsonContext.Default.CreateRoofRequest)!.Arcs.Should().ContainSingle();
    }

    [Theory]
    [InlineData("{\"levelId\":3,\"outline\":[[0,0],[4,0],[4,6]],\"holes\":[{\"arcs\":[]}]}")]
    [InlineData("{\"levelId\":3,\"outline\":[[0,0],[4,0],[4,6]],\"holes\":[{\"outline\":[[1,1],[2,1],[2,2]],\"radius\":2}]}")]
    [InlineData("{\"levelId\":3,\"outline\":[[0,0],[4,0],[4,6]],\"arcs\":[{\"segment\":1}]}")]
    public void A_hole_without_outline_or_with_an_unknown_member_and_an_arc_without_through_are_refused(string json)
    {
        Action read = () => JsonSerializer.Deserialize(json, ContractsJsonContext.Default.CreateFloorRequest);

        read.Should().Throw<JsonException>();
    }
}
