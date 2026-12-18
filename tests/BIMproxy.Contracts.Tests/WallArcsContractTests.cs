// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Text.Json;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools.Walls;

namespace BIMproxy.Contracts.Tests;

public sealed class WallArcsContractTests
{
    [Fact]
    public void Create_wall_reads_arcs_as_a_segment_number_and_a_point()
    {
        CreateWallRequest? request = JsonSerializer.Deserialize(
            "{\"points\":[[24,16],[30,16],[34,20],[34,24]],\"typeId\":7,\"baseLevelId\":3,\"height\":0.9,\"arcs\":[{\"segment\":2,\"through\":[32.83,17.17]}]}",
            ContractsJsonContext.Default.CreateWallRequest);

        request!.Arcs.Should().ContainSingle();
        request.Arcs![0].Segment.Should().Be(2);
        request.Arcs[0].Through.X.Should().Be(32.83);
        request.Arcs[0].Through.Y.Should().Be(17.17);
    }

    [Fact]
    public void Create_wall_without_arcs_has_none()
    {
        CreateWallRequest? request = JsonSerializer.Deserialize(
            "{\"points\":[[0,0],[6,0]],\"typeId\":7,\"baseLevelId\":3,\"height\":3}",
            ContractsJsonContext.Default.CreateWallRequest);

        request!.Arcs.Should().BeNull();
    }

    [Theory]
    [InlineData("{\"points\":[[0,0],[6,0]],\"baseLevelId\":3,\"arcs\":[{\"segment\":1}]}")]
    [InlineData("{\"points\":[[0,0],[6,0]],\"baseLevelId\":3,\"arcs\":[{\"through\":[3,1]}]}")]
    [InlineData("{\"points\":[[0,0],[6,0]],\"baseLevelId\":3,\"arcs\":[{\"segment\":1,\"through\":[3,1],\"radius\":2}]}")]
    [InlineData("{\"points\":[[0,0],[6,0]],\"baseLevelId\":3,\"arcs\":[{\"segment\":1,\"through\":[3]}]}")]
    public void An_arc_without_its_segment_or_point_or_with_an_unknown_member_is_refused(string json)
    {
        Action read = () => JsonSerializer.Deserialize(json, ContractsJsonContext.Default.CreateWallRequest);

        read.Should().Throw<JsonException>();
    }

    [Fact]
    public void The_junctions_of_a_result_appear_only_when_there_are_arcs()
    {
        string straight = JsonSerializer.Serialize(new CreateWallResult("project", []), typeof(CreateWallResult), ContractsJsonContext.Default);
        string arcs = JsonSerializer.Serialize(
            new CreateWallResult("project", [], [new WallJunction(1, 2, true, 0.012)]),
            typeof(CreateWallResult),
            ContractsJsonContext.Default);

        straight.Should().NotContain("junctions");
        arcs.Should().Contain("\"junctions\":[{\"from\":1,\"to\":2,\"tangent\":true,\"deflection\":0.012}]");
    }
}
