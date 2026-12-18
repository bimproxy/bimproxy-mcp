// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Linq;
using System.Text.Json;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Architecture;

namespace BIMproxy.Contracts.Tests;

public sealed class EditSketchContractTests
{
    [Fact]
    public void A_floor_edit_reads_outline_arcs_and_holes_as_create_floor_does()
    {
        EditSketchRequest? request = JsonSerializer.Deserialize(
            "{\"id\":12,\"outline\":[[0,0],[4,0],[4,6],[0,6]],\"arcs\":[{\"segment\":2,\"through\":[5,3]}],\"holes\":[{\"outline\":[[1,1],[2,1],[2,2]]}]}",
            ContractsJsonContext.Default.EditSketchRequest);

        request!.Id.Should().Be(12);
        request.Outline.Should().HaveCount(4);
        request.Arcs.Should().ContainSingle().Which.Segment.Should().Be(2);
        request.Holes.Should().ContainSingle();
        request.Edges.Should().BeNull();
        request.Profile.Should().BeNull();
    }

    [Fact]
    public void A_roof_edit_reads_edges_and_a_wall_edit_reads_a_profile()
    {
        EditSketchRequest? roof = JsonSerializer.Deserialize(
            "{\"id\":3,\"outline\":[[0,0],[4,0],[4,6]],\"edges\":[{\"segment\":1,\"slopeDegrees\":0}]}",
            ContractsJsonContext.Default.EditSketchRequest);
        EditSketchRequest? wall = JsonSerializer.Deserialize(
            "{\"id\":4,\"profile\":[[0,0],[5,0],[5,3],[2.5,4],[0,3]]}",
            ContractsJsonContext.Default.EditSketchRequest);

        roof!.Edges.Should().ContainSingle().Which.SlopeDegrees.Should().Be(0);
        wall!.Profile.Should().HaveCount(5);
        wall.Profile![3].Should().Be(new BIMproxy.Contracts.Tools.Annotation.PlanPoint(2.5, 4));
    }

    [Theory]
    [InlineData("{\"outline\":[[0,0],[4,0],[4,6]]}")]
    [InlineData("{\"id\":1,\"points\":[[0,0],[4,0],[4,6]]}")]
    public void A_request_without_id_or_with_an_unknown_member_is_refused(string json)
    {
        Action read = () => JsonSerializer.Deserialize(json, ContractsJsonContext.Default.EditSketchRequest);

        read.Should().Throw<JsonException>();
    }

    [Fact]
    public void The_tool_is_a_write_of_the_architecture_toolset_and_stays_under_the_size_of_a_new_tool()
    {
        ToolDescriptor descriptor = ToolCatalog.All.Single(t => t.Name == "edit_sketch");

        descriptor.Risk.Should().Be(RiskLevel.Write);
        descriptor.Toolset.Should().Be(Toolsets.Architecture);
        descriptor.RequestType.Should().Be<EditSketchRequest>();
        descriptor.Description.Should().Contain("attachment_lost").And.Contain("undo_action");
        descriptor.Description.Length.Should().BeLessThan(6000);
    }

    [Fact]
    public void The_warning_code_of_a_dropped_attachment_is_stable()
    {
        EditSketchTool.AttachmentLostWarningCode.Should().Be("attachment_lost");
    }
}
