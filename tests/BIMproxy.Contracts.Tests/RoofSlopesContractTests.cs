// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Linq;
using System.Text.Json;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Architecture;

namespace BIMproxy.Contracts.Tests;

public sealed class RoofSlopesContractTests
{
    [Fact]
    public void A_footprint_roof_reads_edges_with_their_slope_and_overhang()
    {
        CreateRoofRequest? request = JsonSerializer.Deserialize(
            "{\"levelId\":3,\"outline\":[[0,0],[4,0],[4,6],[0,6]],\"slopeDegrees\":20,\"edges\":[{\"segment\":1,\"slopeDegrees\":10},{\"segment\":3,\"overhang\":0.5}]}",
            ContractsJsonContext.Default.CreateRoofRequest);

        request!.Edges.Should().HaveCount(2);
        request.Edges![0].Should().Be(new RoofEdgeInput { Segment = 1, SlopeDegrees = 10 });
        request.Edges[1].Overhang.Should().Be(0.5);
        request.Kind.Should().BeNull("footprint is the default");
    }

    [Fact]
    public void An_extrusion_roof_reads_profile_line_extent_and_arcs()
    {
        CreateRoofRequest? request = JsonSerializer.Deserialize(
            "{\"levelId\":3,\"kind\":\"extrusion\",\"profile\":[[0,4.5],[6,3.6],[12,4.5]],\"arcs\":[{\"segment\":1,\"through\":[3,3.7]}],\"line\":[[24,0],[24,12]],\"start\":0,\"end\":16}",
            ContractsJsonContext.Default.CreateRoofRequest);

        request!.Kind.Should().Be(RoofKinds.Extrusion);
        request.Profile.Should().HaveCount(3);
        request.Arcs.Should().ContainSingle().Which.Segment.Should().Be(1);
        request.Line.Should().HaveCount(2);
        (request.Start, request.End).Should().Be((0.0, 16.0));
        request.Outline.Should().BeNull();
    }

    [Theory]
    [InlineData("{\"levelId\":3,\"outline\":[[0,0],[4,0],[4,6]],\"edges\":[{\"slopeDegrees\":10}]}")]
    [InlineData("{\"levelId\":3,\"outline\":[[0,0],[4,0],[4,6]],\"edges\":[{\"segment\":1,\"angle\":10}]}")]
    public void An_edge_without_segment_or_with_an_unknown_member_is_refused(string json)
    {
        Action read = () => JsonSerializer.Deserialize(json, ContractsJsonContext.Default.CreateRoofRequest);

        read.Should().Throw<JsonException>();
    }

    [Fact]
    public void The_new_arguments_are_describe_only_so_the_tool_list_does_not_grow()
    {
        string[] described = [.. typeof(CreateRoofRequest).GetProperties()
            .Where(p => p.IsDefined(typeof(DescribeOnlyAttribute), inherit: true))
            .Select(p => p.Name)];

        described.Should().Contain(["Edges", "Kind", "Profile", "Line", "Start", "End"]);
        HostTools.CreateRoof.Description.Should().Contain("'edges'").And.Contain("extrusion");
    }
}
