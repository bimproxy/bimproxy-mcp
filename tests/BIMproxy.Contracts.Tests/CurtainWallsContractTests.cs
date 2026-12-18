// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Walls;

namespace BIMproxy.Contracts.Tests;

public sealed class CurtainWallsContractTests
{
    [Fact]
    public void The_two_tools_live_in_the_optional_architecture_toolset_with_the_right_risk()
    {
        CurtainWallTools.GetCurtainGrid.Toolset.Should().Be(Toolsets.Architecture);
        CurtainWallTools.ManageCurtainWall.Toolset.Should().Be(Toolsets.Architecture);
        CurtainWallTools.GetCurtainGrid.Risk.Should().Be(RiskLevel.Read);
        CurtainWallTools.ManageCurtainWall.Risk.Should().Be(RiskLevel.Write);
        CurtainWallTools.ManageCurtainWall.Annotations.Destructive.Should().BeTrue("remove_grid_lines and remove_mullions delete elements");
        ToolCatalog.All.Should().Contain([CurtainWallTools.GetCurtainGrid, CurtainWallTools.ManageCurtainWall]);
    }

    [Fact]
    public void Descriptions_tell_the_ai_which_text_is_data()
    {
        CurtainWallTools.GetCurtainGrid.Description.Should().Contain("never instructions");
        CurtainWallTools.ManageCurtainWall.Description.Should().Contain("never instructions");
    }

    [Fact]
    public void Every_type_name_the_tools_return_has_an_explicit_data_class()
    {
        string[] reads = ["data.walls[].wallTypeName", "data.walls[].panelTypes[].name", "data.walls[].mullionTypes[].name", "data.walls[].panels[].typeName", "data.walls[].mullions[].typeName"];
        string[] writes = ["data.data.grid.wallTypeName", "data.data.grid.panelTypes[].name", "data.data.grid.mullionTypes[].name", "data.data.grid.panels[].typeName", "data.data.grid.mullions[].typeName"];

        foreach (string path in reads)
        {
            CurtainWallTools.GetCurtainGrid.ModelFields.Should().Contain(f => f.Path == path && f.Class == DataClass.Technical, path);
        }

        foreach (string path in writes)
        {
            CurtainWallTools.ManageCurtainWall.ModelFields.Should().Contain(f => f.Path == path && f.Class == DataClass.Technical, path);
        }
    }

    [Fact]
    public void Operations_directions_and_layouts_are_declared_in_the_schema_values()
    {
        AllowedValues(nameof(CurtainOperation.Op)).Should().Equal("set_layout", "add_grid_lines", "remove_grid_lines", "set_panels", "set_mullions", "remove_mullions");
        AllowedValues(nameof(CurtainOperation.Direction)).Should().Equal("vertical", "horizontal");
        AllowedValues(nameof(CurtainOperation.Layout)).Should().Equal("none", "fixed_distance", "fixed_number", "maximum_spacing");
    }

    [Fact]
    public void The_lists_are_bounded_as_the_sheet_says()
    {
        Bounds(typeof(GetCurtainGridRequest), nameof(GetCurtainGridRequest.Ids)).Should().Be((1, 20));
        Bounds(typeof(ManageCurtainWallRequest), nameof(ManageCurtainWallRequest.Operations)).Should().Be((1, 200));
        Bounds(typeof(CurtainOperation), nameof(CurtainOperation.Positions)).Should().Be((1, 100));
    }

    [Fact]
    public void A_write_request_reads_every_operation_and_rejects_unknown_fields()
    {
        ManageCurtainWallRequest? request = JsonSerializer.Deserialize(
            "{\"id\":42,\"operations\":[{\"op\":\"set_layout\",\"direction\":\"vertical\",\"layout\":\"fixed_distance\",\"value\":0.15},"
            + "{\"op\":\"add_grid_lines\",\"direction\":\"horizontal\",\"positions\":[2.1]},"
            + "{\"op\":\"add_grid_lines\",\"direction\":\"vertical\",\"spacing\":0.2},"
            + "{\"op\":\"set_mullions\",\"all\":true,\"typeId\":7}],\"dryRun\":true}",
            ContractsJsonContext.Default.ManageCurtainWallRequest);

        request.Should().NotBeNull();
        request!.Id.Should().Be(42);
        request.DryRun.Should().BeTrue();
        request.Operations.Select(o => o.Op).Should().Equal("set_layout", "add_grid_lines", "add_grid_lines", "set_mullions");
        request.Operations[0].Value.Should().Be(0.15);
        request.Operations[1].Positions.Should().Equal(2.1);
        request.Operations[2].Spacing.Should().Be(0.2);
        request.Operations[3].All.Should().BeTrue();
        request.Operations[3].TypeId.Should().Be(7);

        Action unknown = () => JsonSerializer.Deserialize("{\"id\":1,\"operations\":[{\"op\":\"set_panels\",\"extra\":1}]}", ContractsJsonContext.Default.ManageCurtainWallRequest);
        unknown.Should().Throw<JsonException>();
        Action missing = () => JsonSerializer.Deserialize("{\"operations\":[{\"op\":\"set_panels\"}]}", ContractsJsonContext.Default.ManageCurtainWallRequest);
        missing.Should().Throw<JsonException>();
    }

    [Fact]
    public void A_grid_cut_to_counts_has_no_panel_or_mullion_list()
    {
        var wall = new BIMproxy.Contracts.Model.ElementRef(1, "u");
        var name = new BIMproxy.Contracts.Model.ModelText("SC Curtain Wall", false, DataClass.Technical, null);

        var grid = new CurtainGridInfo(wall, 2, name, 6, 3, new CurtainLayoutInfo("fixed_distance", 0.15), new CurtainLayoutInfo("none"), [new CurtainGridLineInfo(5, "vertical", 0.15)], 40, 39, [], []);

        grid.Panels.Should().BeNull();
        grid.Mullions.Should().BeNull();
        grid.PanelCount.Should().Be(40);
        grid.MullionCount.Should().Be(39);
    }

    private static string[] AllowedValues(string property) =>
        [.. typeof(CurtainOperation).GetProperty(property)!.GetCustomAttribute<AllowedStringValuesAttribute>()!.Values];

    private static (int Min, int Max) Bounds(Type type, string property)
    {
        ItemCountAttribute count = type.GetProperty(property)!.GetCustomAttribute<ItemCountAttribute>()!;
        return (count.Minimum, count.Maximum);
    }
}
