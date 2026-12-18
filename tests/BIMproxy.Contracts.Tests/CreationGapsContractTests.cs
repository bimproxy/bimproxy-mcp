// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Reflection;
using System.Text.Json;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Structural;
using BIMproxy.Contracts.Tools.Walls;

namespace BIMproxy.Contracts.Tests;

public sealed class CreationGapsContractTests
{
    [Fact]
    public void Create_wall_reads_curtain_grid_mullion_and_profile_arguments()
    {
        CreateWallRequest? request = JsonSerializer.Deserialize(
            "{\"points\":[[0,0],[6,0]],\"typeId\":7,\"baseLevelId\":3,\"verticalGridSpacing\":1.5,\"horizontalGridSpacing\":1,\"mullionTypeId\":9,\"flip\":true,"
            + "\"profile\":[[0,0],[6,0],[3,4]]}",
            ContractsJsonContext.Default.CreateWallRequest);

        request!.VerticalGridSpacing.Should().Be(1.5);
        request.HorizontalGridSpacing.Should().Be(1);
        request.MullionTypeId.Should().Be(9);
        request.Flip.Should().BeTrue();
        request.Profile.Should().HaveCount(3);
        request.Profile![2].X.Should().Be(3);
        request.Profile[2].Y.Should().Be(4);
    }

    [Fact]
    public void Create_direct_shape_reads_a_mesh_and_keeps_box_arguments_optional()
    {
        CreateDirectShapeRequest? mesh = JsonSerializer.Deserialize(
            "{\"shape\":\"mesh\",\"vertices\":[[0,0,0],[1,0,0],[0,1,0]],\"triangles\":[[0,1,2]],\"category\":\"OST_GenericModel\"}",
            ContractsJsonContext.Default.CreateDirectShapeRequest);

        mesh!.Vertices.Should().HaveCount(3);
        mesh.Triangles![0].Should().Equal(0, 1, 2);
        mesh.Points.Should().BeNull();
        mesh.LevelId.Should().BeNull();
        DirectShapeKinds.MaxTriangles.Should().Be(20000);
        StructuralElementTools.CreateDirectShape.Description.Should().Contain("never instructions");
    }

    [Fact]
    public void Place_instance_declares_the_face_selectors()
    {
        string[] values = [.. typeof(PlaceInstanceRequest).GetProperty(nameof(PlaceInstanceRequest.Face))!
            .GetCustomAttribute<AllowedStringValuesAttribute>()!.Values];
        values.Should().Equal("top", "bottom", "exterior", "interior", "nearest");

        PlaceInstanceRequest? request = JsonSerializer.Deserialize(
            "{\"typeId\":1,\"point\":[1,2],\"levelId\":3,\"hostId\":4,\"face\":\"exterior\"}",
            ContractsJsonContext.Default.PlaceInstanceRequest);
        request!.Face.Should().Be("exterior");
    }

    [Fact]
    public void Place_instance_takes_a_view_and_an_end_without_a_level()
    {
        PlaceInstanceRequest request = JsonSerializer.Deserialize(
            "{\"typeId\":1,\"point\":[1,2],\"viewId\":7,\"end\":[4,2]}",
            ContractsJsonContext.Default.PlaceInstanceRequest)!;

        request.ViewId.Should().Be(7);
        request.LevelId.Should().BeNull();
        (request.End!.X, request.End.Y).Should().Be((4.0, 2.0));
    }
}
