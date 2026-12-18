// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Linq;
using System.Text.Json;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Architecture;

namespace BIMproxy.Contracts.Tests;

public sealed class HostedSweepContractTests
{
    [Fact]
    public void A_roof_request_reads_its_edges_offsets_angle_and_flip()
    {
        CreateHostedSweepRequest? request = JsonSerializer.Deserialize(
            "{\"kind\":\"gutter\",\"hostId\":12,\"typeId\":34,\"edges\":[{\"near\":[24,0,4.5]},{\"near\":[40,0,4.5]}],\"verticalOffset\":0.05,\"horizontalOffset\":-0.02,\"angle\":15,\"flip\":true}",
            ContractsJsonContext.Default.CreateHostedSweepRequest);

        request!.Kind.Should().Be(HostedSweepKinds.Gutter);
        (request.HostId, request.TypeId).Should().Be((12L, 34L));
        request.Edges.Should().HaveCount(2);
        request.Edges![0].Near.Should().Equal(24, 0, 4.5);
        (request.VerticalOffset, request.HorizontalOffset, request.Angle, request.Flip).Should().Be((0.05, -0.02, 15.0, true));
    }

    [Fact]
    public void A_wall_request_reads_elevation_or_distance_with_vertical()
    {
        CreateHostedSweepRequest? horizontal = JsonSerializer.Deserialize(
            "{\"kind\":\"wall_sweep\",\"hostId\":1,\"typeId\":2,\"elevation\":1}", ContractsJsonContext.Default.CreateHostedSweepRequest);
        CreateHostedSweepRequest? vertical = JsonSerializer.Deserialize(
            "{\"kind\":\"reveal\",\"hostId\":1,\"typeId\":2,\"distance\":2.5,\"vertical\":true}", ContractsJsonContext.Default.CreateHostedSweepRequest);

        horizontal!.Elevation.Should().Be(1);
        horizontal.Edges.Should().BeNull();
        (vertical!.Distance, vertical.Vertical).Should().Be((2.5, true));
    }

    [Theory]
    [InlineData("{\"hostId\":1,\"typeId\":2}")]
    [InlineData("{\"kind\":\"gutter\",\"typeId\":2}")]
    [InlineData("{\"kind\":\"gutter\",\"hostId\":1}")]
    [InlineData("{\"kind\":\"gutter\",\"hostId\":1,\"typeId\":2,\"edges\":[{}]}")]
    [InlineData("{\"kind\":\"gutter\",\"hostId\":1,\"typeId\":2,\"edges\":[{\"near\":[1,2,3],\"index\":4}]}")]
    public void A_request_without_its_required_members_or_with_an_unknown_one_is_refused(string json)
    {
        Action read = () => JsonSerializer.Deserialize(json, ContractsJsonContext.Default.CreateHostedSweepRequest);

        read.Should().Throw<JsonException>();
    }

    [Fact]
    public void The_tool_is_a_write_of_the_architecture_toolset()
    {
        ToolDescriptor tool = ToolCatalog.All.Single(d => d.Name == "create_hosted_sweep");

        tool.Risk.Should().Be(RiskLevel.Write);
        tool.Toolset.Should().Be(Toolsets.Architecture);
        tool.Description.Should().Contain("never instructions").And.Contain("near");
    }

    [Fact]
    public void The_type_name_and_the_profile_name_are_declared_technical()
    {
        ToolDescriptor tool = ToolCatalog.All.Single(d => d.Name == "create_hosted_sweep");

        tool.ModelFields.Select(f => f.Path).Should().Contain(["data.data.typeName", "data.data.profileName"]);
    }
}
