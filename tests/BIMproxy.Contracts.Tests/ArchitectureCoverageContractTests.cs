// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Architecture;
using BIMproxy.Contracts.Tools.Elements;
using BIMproxy.Contracts.Tools.Grids;

namespace BIMproxy.Contracts.Tests;

public sealed class ArchitectureCoverageContractTests
{
    [Fact]
    public void The_new_tools_are_write_tools_of_the_architecture_toolset()
    {
        foreach (ToolDescriptor tool in new[] { RailingTools.CreateRailing, SlabShapeTool.Descriptor, PartsTool.Descriptor, CreateFromMassTool.Descriptor, ModifyGridTool.Descriptor })
        {
            tool.Toolset.Should().Be(Toolsets.Architecture);
            tool.Risk.Should().Be(RiskLevel.Write);
            ToolCatalog.All.Should().Contain(tool);
        }
    }

    [Fact]
    public void The_operations_are_declared_in_the_schemas()
    {
        Values(typeof(EditSlabShapeRequest), nameof(EditSlabShapeRequest.Operation))
            .Should().Equal("list", "reset", "add_points", "set_offsets", "add_split_line", "delete_points");
        Values(typeof(ManagePartsRequest), nameof(ManagePartsRequest.Operation)).Should().Equal("list", "create", "divide");
        Values(typeof(CreateFromMassRequest), nameof(CreateFromMassRequest.Operation)).Should().Equal("faces", "walls", "curtain_system", "floors");
        Values(typeof(ModifyElementsRequest), nameof(ModifyElementsRequest.Operation)).Should().Contain("align_face");
        Values(typeof(ManageGroupsRequest), nameof(ManageGroupsRequest.Operation)).Should().Contain(["place", "assembly_views"]);
        AssemblyViewKinds.All.Should().HaveCount(14).And.EndWith("sheet");
    }

    [Fact]
    public void Requests_are_read_and_reject_unknown_fields()
    {
        EditSlabShapeRequest? shape = JsonSerializer.Deserialize(
            "{\"id\":9,\"operation\":\"set_offsets\",\"vertices\":[{\"index\":4,\"offset\":0.3}],\"creases\":[{\"index\":1,\"offset\":-0.1}]}",
            ContractsJsonContext.Default.EditSlabShapeRequest);
        shape!.Vertices.Should().ContainSingle().Which.Offset.Should().Be(0.3);
        shape.Creases![0].Index.Should().Be(1);

        CreateStairsRequest? stairs = JsonSerializer.Deserialize(
            "{\"baseLevelId\":1,\"topLevelId\":2,\"spiral\":{\"center\":[2,3],\"radius\":1.5,\"startAngle\":0,\"sweepAngle\":270,\"clockwise\":true}}",
            ContractsJsonContext.Default.CreateStairsRequest);
        stairs!.Path.Should().BeNull();
        stairs.Spiral!.SweepAngle.Should().Be(270);

        CreateStairsRequest? sketched = JsonSerializer.Deserialize(
            "{\"baseLevelId\":1,\"topLevelId\":2,\"sketchedRuns\":[{\"left\":[[0,0.5],[3,0.5]],\"right\":[[0,-0.5],[3,-0.5]],\"risers\":[[[0,0.5],[0,-0.5]],[[3,0.5],[3,-0.5]]]}]}",
            ContractsJsonContext.Default.CreateStairsRequest);
        sketched!.SketchedRuns.Should().ContainSingle().Which.Risers.Should().HaveCount(2);

        CreateFloorRequest? floor = JsonSerializer.Deserialize(
            "{\"levelId\":1,\"outline\":[[0,0],[5,0],[5,5]],\"slopeArrow\":{\"start\":[0,0],\"end\":[5,0],\"degrees\":3}}",
            ContractsJsonContext.Default.CreateFloorRequest);
        floor!.SlopeArrow!.Degrees.Should().Be(3);

        ModifyGridRequest? grid = JsonSerializer.Deserialize(
            "{\"id\":5,\"viewId\":6,\"viewStart\":[0,1],\"bubbleAtEnd\":false,\"resetViewExtent\":false}",
            ContractsJsonContext.Default.ModifyGridRequest);
        grid!.BubbleAtEnd.Should().BeFalse();

        QueryElementsRequest? query = JsonSerializer.Deserialize(
            "{\"worksetId\":2,\"phaseId\":40,\"phaseStatus\":\"existing\"}",
            ContractsJsonContext.Default.QueryElementsRequest);
        query!.WorksetId.Should().Be(2);

        Action unknown = () => JsonSerializer.Deserialize("{\"operation\":\"list\",\"extra\":1}", ContractsJsonContext.Default.ManagePartsRequest);
        unknown.Should().Throw<JsonException>();
    }

    private static string[] Values(Type request, string property) =>
        request.GetProperty(property)!.GetCustomAttribute<AllowedStringValuesAttribute>()!.Values.ToArray();
}
