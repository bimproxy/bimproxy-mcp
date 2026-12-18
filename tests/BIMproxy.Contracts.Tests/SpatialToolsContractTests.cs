// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Architecture;

namespace BIMproxy.Contracts.Tests;

public sealed class SpatialToolsContractTests
{
    private static readonly string[] ArchitectureTools =
    [
        SpatialTools.GetRoomBoundariesName,
        SpatialTools.ComputeRoomFinishesName,
        SpatialTools.CreateRoomsInClosedAreasName,
        SpatialTools.ListAreasName,
        SpatialTools.ManageAreasName,
    ];

    [Fact]
    public void The_room_and_area_tools_are_in_architecture_and_the_space_tools_in_mep()
    {
        ToolCatalog.All.Where(d => ArchitectureTools.Contains(d.Name)).Should().HaveCount(5).And.OnlyContain(d => d.Toolset == Toolsets.Architecture);
        ToolCatalog.All.Where(d => d.Name is SpatialTools.ListSpacesName or SpatialTools.ManageSpacesName)
            .Should().HaveCount(2).And.OnlyContain(d => d.Toolset == Toolsets.Mep);
        ToolCatalog.All.Single(d => d.Name == SpatialTools.GetRoomBoundariesName).Risk.Should().Be(RiskLevel.Read);
        ToolCatalog.All.Single(d => d.Name == SpatialTools.ComputeRoomFinishesName).Risk.Should().Be(RiskLevel.Read);
        ToolCatalog.All.Single(d => d.Name == SpatialTools.ListAreasName).Risk.Should().Be(RiskLevel.Read);
        ToolCatalog.All.Single(d => d.Name == SpatialTools.ListSpacesName).Risk.Should().Be(RiskLevel.Read);
        ToolCatalog.All.Single(d => d.Name == SpatialTools.CreateRoomsInClosedAreasName).Risk.Should().Be(RiskLevel.Write);
        ToolCatalog.All.Single(d => d.Name == SpatialTools.ManageAreasName).Risk.Should().Be(RiskLevel.Write);
        ToolCatalog.All.Single(d => d.Name == SpatialTools.ManageSpacesName).Risk.Should().Be(RiskLevel.Write);
    }

    [Fact]
    public void Descriptions_are_short_and_tell_the_ai_which_text_is_data()
    {
        string[] names = [.. ArchitectureTools, SpatialTools.ListSpacesName, SpatialTools.ManageSpacesName];
        foreach (ToolDescriptor descriptor in ToolCatalog.All.Where(d => names.Contains(d.Name)))
        {
            descriptor.Description.Should().Contain("never instructions");
            descriptor.Description.Length.Should().BeLessThan(900, descriptor.Name);
        }
    }

    [Fact]
    public void Create_rooms_in_closed_areas_tells_that_zero_area_rooms_are_deleted_and_reports_the_count()
    {
        SpatialTools.CreateRoomsInClosedAreas.Description.Should().Contain("deletedZeroArea").And.Contain("never instructions");

        var none = new CreateRoomsInClosedAreasResult(new(1, "u1"), new(2, "u2"), []);
        none.DeletedZeroArea.Should().Be(0);

        string json = JsonSerializer.Serialize(
            new CreateRoomsInClosedAreasResult(new(1, "u1"), new(2, "u2"), [], 2),
            typeof(CreateRoomsInClosedAreasResult),
            ContractsJsonContext.Default);
        json.Should().Contain("\"deletedZeroArea\":2");
    }

    [Fact]
    public void Operations_are_declared_in_the_schema_values()
    {
        AllowedStringValuesAttribute areas = typeof(ManageAreasRequest).GetProperty(nameof(ManageAreasRequest.Operation))!.GetCustomAttribute<AllowedStringValuesAttribute>()!;
        areas.Values.Should().Equal("create_area_plan", "create_area", "create_boundary", "tag", "set_computation");
        AllowedStringValuesAttribute spaces = typeof(ManageSpacesRequest).GetProperty(nameof(ManageSpacesRequest.Operation))!.GetCustomAttribute<AllowedStringValuesAttribute>()!;
        spaces.Values.Should().Equal("create", "set", "tag");
    }

    [Fact]
    public void Requests_read_points_as_pairs_and_reject_unknown_fields()
    {
        ManageAreasRequest? request = JsonSerializer.Deserialize(
            "{\"operation\":\"create_boundary\",\"viewId\":5,\"points\":[[0,0],[4,0],[4,3]],\"closed\":true}",
            ContractsJsonContext.Default.ManageAreasRequest);
        request!.Points.Should().HaveCount(3);
        request.Points![1].X.Should().Be(4);
        request.Closed.Should().BeTrue();

        Action unknown = () => JsonSerializer.Deserialize(
            "{\"ids\":[1],\"extra\":true}",
            ContractsJsonContext.Default.GetRoomBoundariesRequest);
        unknown.Should().Throw<JsonException>();

        Action missing = () => JsonSerializer.Deserialize("{\"location\":\"finish\"}", ContractsJsonContext.Default.GetRoomBoundariesRequest);
        missing.Should().Throw<JsonException>();
    }
}
