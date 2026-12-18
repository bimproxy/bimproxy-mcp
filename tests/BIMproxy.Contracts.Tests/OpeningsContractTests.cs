// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Reflection;
using System.Text.Json;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Annotation;
using BIMproxy.Contracts.Tools.Architecture;
using BIMproxy.Contracts.Tools.Grids;

namespace BIMproxy.Contracts.Tests;

public sealed class OpeningsContractTests
{
    [Fact]
    public void The_opening_tool_is_a_write_tool_of_the_architecture_toolset()
    {
        OpeningTools.CreateOpening.Toolset.Should().Be(Toolsets.Architecture);
        OpeningTools.CreateOpening.Risk.Should().Be(RiskLevel.Write);
        ToolCatalog.All.Should().Contain(OpeningTools.CreateOpening);
    }

    [Fact]
    public void The_kinds_are_declared_in_the_schema()
    {
        typeof(CreateOpeningRequest).GetProperty(nameof(CreateOpeningRequest.Kind))!.GetCustomAttribute<AllowedStringValuesAttribute>()!.Values
            .Should().Equal("wall", "shaft", "vertical", "by_face");
        typeof(DrawDetailRequest).GetProperty(nameof(DrawDetailRequest.Kind))!.GetCustomAttribute<AllowedStringValuesAttribute>()!.Values
            .Should().Contain("model_line");
    }

    [Fact]
    public void Requests_read_each_kind_and_reject_unknown_fields()
    {
        CreateOpeningRequest? wall = JsonSerializer.Deserialize(
            "{\"kind\":\"wall\",\"hostId\":42,\"from\":1,\"to\":2.2,\"top\":2.1,\"dryRun\":true}",
            ContractsJsonContext.Default.CreateOpeningRequest);
        wall!.HostId.Should().Be(42);
        wall.To.Should().Be(2.2);
        wall.DryRun.Should().BeTrue();

        CreateOpeningRequest? shaft = JsonSerializer.Deserialize(
            "{\"kind\":\"shaft\",\"bottomLevelId\":1,\"topLevelId\":2,\"profile\":[[0,0],[1,0],[1,1]]}",
            ContractsJsonContext.Default.CreateOpeningRequest);
        shaft!.Profile.Should().HaveCount(3);

        Action unknown = () => JsonSerializer.Deserialize("{\"kind\":\"wall\",\"extra\":1}", ContractsJsonContext.Default.CreateOpeningRequest);
        unknown.Should().Throw<JsonException>();
    }

    [Fact]
    public void Model_lines_need_no_view_and_multi_segment_grids_take_points()
    {
        DrawDetailRequest? lines = JsonSerializer.Deserialize(
            "{\"kind\":\"model_line\",\"points\":[[0,0,0],[1,0,2]]}",
            ContractsJsonContext.Default.DrawDetailRequest);
        lines!.ViewId.Should().BeNull();

        CreateGridRequest? grid = JsonSerializer.Deserialize(
            "{\"name\":\"G\",\"points\":[[0,0],[5,0],[8,4]],\"bottom\":-1,\"top\":12}",
            ContractsJsonContext.Default.CreateGridRequest);
        grid!.Points.Should().HaveCount(3);
        grid.Top.Should().Be(12);
    }
}
