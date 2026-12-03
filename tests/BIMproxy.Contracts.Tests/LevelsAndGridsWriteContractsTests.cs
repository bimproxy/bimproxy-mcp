// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Text.Json;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Grids;
using BIMproxy.Contracts.Tools.Levels;

namespace BIMproxy.Contracts.Tests;

public sealed class LevelsAndGridsWriteContractsTests
{
    [Fact]
    public void Create_level_request_defaults_create_floor_plan_to_true_and_enforces_required_fields()
    {
        Action missing = () => JsonSerializer.Deserialize("{}", ContractsJsonContext.Default.CreateLevelRequest);
        missing.Should().Throw<JsonException>();

        CreateLevelRequest? minimal = JsonSerializer.Deserialize(
            "{\"name\":\"L02\",\"elevation\":6.4}",
            ContractsJsonContext.Default.CreateLevelRequest);
        minimal.Should().NotBeNull();
        minimal!.Name.Should().Be("L02");
        minimal.Elevation.Should().Be(6.4);
        minimal.CreateFloorPlan.Should().BeNull("omitted createFloorPlan defaults to true in the handler");
        minimal.BuildingStory.Should().BeNull();
        minimal.DryRun.Should().BeFalse();

        CreateLevelRequest? full = JsonSerializer.Deserialize(
            "{\"name\":\"Roof\",\"elevation\":9.6,\"createFloorPlan\":false,\"buildingStory\":false,\"dryRun\":true,\"idempotencyKey\":\"k1\"}",
            ContractsJsonContext.Default.CreateLevelRequest);
        full.Should().NotBeNull();
        full!.CreateFloorPlan.Should().BeFalse();
        full.BuildingStory.Should().BeFalse();
        full.DryRun.Should().BeTrue();
        full.IdempotencyKey.Should().Be("k1");

        Action unknown = () => JsonSerializer.Deserialize(
            "{\"name\":\"L02\",\"elevation\":6.4,\"extra\":1}",
            ContractsJsonContext.Default.CreateLevelRequest);
        unknown.Should().Throw<JsonException>();
    }

    [Fact]
    public void Modify_level_request_requires_id_and_deserializes_optional_fields()
    {
        Action missing = () => JsonSerializer.Deserialize("{}", ContractsJsonContext.Default.ModifyLevelRequest);
        missing.Should().Throw<JsonException>();

        ModifyLevelRequest? parsed = JsonSerializer.Deserialize(
            "{\"id\":311,\"name\":\"L01 Renamed\",\"elevation\":3.5,\"modelVersion\":\"doc.e.1\"}",
            ContractsJsonContext.Default.ModifyLevelRequest);
        parsed.Should().NotBeNull();
        parsed!.Id.Should().Be(311L);
        parsed.Name.Should().Be("L01 Renamed");
        parsed.Elevation.Should().Be(3.5);
        parsed.ModelVersion.Should().Be("doc.e.1");
    }

    [Fact]
    public void Delete_level_request_requires_id_and_descriptor_is_destructive()
    {
        Action missing = () => JsonSerializer.Deserialize("{}", ContractsJsonContext.Default.DeleteLevelRequest);
        missing.Should().Throw<JsonException>();

        DeleteLevelRequest? parsed = JsonSerializer.Deserialize(
            "{\"id\":311,\"confirm\":true,\"idempotencyKey\":\"del-1\"}",
            ContractsJsonContext.Default.DeleteLevelRequest);
        parsed.Should().NotBeNull();
        parsed!.Id.Should().Be(311L);
        parsed.Confirm.Should().BeTrue();
        parsed.IdempotencyKey.Should().Be("del-1");

        DeleteLevelTool.Descriptor.Risk.Should().Be(RiskLevel.Destructive);
        DeleteLevelTool.Descriptor.Annotations.Destructive.Should().BeTrue();
        DeleteLevelTool.Descriptor.Annotations.ReadOnly.Should().BeFalse();
    }

    [Fact]
    public void Create_grid_request_deserializes_straight_and_arc_inputs()
    {
        Action missing = () => JsonSerializer.Deserialize("{}", ContractsJsonContext.Default.CreateGridRequest);
        missing.Should().Throw<JsonException>();

        CreateGridRequest? straight = JsonSerializer.Deserialize(
            "{\"name\":\"B\",\"start\":[0,5],\"end\":[20,5]}",
            ContractsJsonContext.Default.CreateGridRequest);
        straight.Should().NotBeNull();
        straight!.Name.Should().Be("B");
        straight.Start.Should().Equal(0.0, 5.0);
        straight.End.Should().Equal(20.0, 5.0);
        straight.Arc.Should().BeNull();

        CreateGridRequest? curved = JsonSerializer.Deserialize(
            "{\"name\":\"R1\",\"arc\":{\"center\":[1,2],\"radius\":10.5,\"startAngle\":0,\"endAngle\":90}}",
            ContractsJsonContext.Default.CreateGridRequest);
        curved.Should().NotBeNull();
        curved!.Name.Should().Be("R1");
        curved.Start.Should().BeNull();
        curved.End.Should().BeNull();
        curved.Arc.Should().NotBeNull();
        curved.Arc!.Center.Should().Equal(1.0, 2.0);
        curved.Arc.Radius.Should().Be(10.5);
        curved.Arc.StartAngle.Should().Be(0.0);
        curved.Arc.EndAngle.Should().Be(90.0);

        Action unknown = () => JsonSerializer.Deserialize(
            "{\"name\":\"R1\",\"arc\":{\"center\":[0,0],\"radius\":5,\"startAngle\":0,\"endAngle\":90,\"segments\":2}}",
            ContractsJsonContext.Default.CreateGridRequest);
        unknown.Should().Throw<JsonException>();
    }

    [Fact]
    public void Write_responses_serialize_through_egress_and_fail_closed_outside_egress()
    {
        var createLevel = new ToolResponse<WriteResult<CreateLevelResult>>(
            new WriteResult<CreateLevelResult>(
                new CreateLevelResult(
                    new LevelInfo(new ElementRef(101, "u-101"), new ModelText("L03", false, DataClass.Technical), 9.6, true),
                    new ElementRef(102, "u-102")),
                DryRun: false,
                Summary: "Create 1 level and 1 floor plan view.",
                Created: [new ElementRef(101, "u-101"), new ElementRef(102, "u-102")],
                Modified: [],
                Deleted: [],
                Changes: [],
                TotalChanges: 0,
                Undo: UndoAvailability.ForCall("c1")),
            new DocumentRef("d1", new ModelText("Model", false, DataClass.FilePath), true),
            "d1.e.2",
            UnitsInfo.MetresProject,
            CreateLevelTool.Descriptor.UntrustedFields,
            []);

        Action outsideEgress = () => _ = JsonSerializer.Serialize(
            createLevel,
            ContractsJsonContext.Default.ToolResponseWriteResultCreateLevelResult);
        outsideEgress.Should().Throw<InvalidOperationException>();

        var createGrid = new ToolResponse<WriteResult<CreateGridResult>>(
            new WriteResult<CreateGridResult>(
                new CreateGridResult(
                    new GridInfo(new ElementRef(201, "u-201"), new ModelText("B", false, DataClass.Technical), false, 20.0),
                    new CurveSummary(CurveKinds.Line, Points: [new Point3D(0, 5, 0), new Point3D(20, 5, 0)])),
                DryRun: false,
                Summary: "Create 1 straight grid line.",
                Created: [new ElementRef(201, "u-201")],
                Modified: [],
                Deleted: [],
                Changes: [],
                TotalChanges: 0,
                Undo: UndoAvailability.ForCall("c2")),
            new DocumentRef("d1", new ModelText("Model", false, DataClass.FilePath), true),
            "d1.e.3",
            UnitsInfo.MetresProject,
            CreateGridTool.Descriptor.UntrustedFields,
            []);

        using IDisposable egress = ModelTextEgress.Enter(new ClearRenderer());
        string levelJson = JsonSerializer.Serialize(
            createLevel,
            ContractsJsonContext.Default.ToolResponseWriteResultCreateLevelResult);
        levelJson.Should().Contain("\"floorPlanView\":{\"id\":102,\"uniqueId\":\"u-102\"}");
        levelJson.Should().Contain("\"data.data.level.name\"");

        string gridJson = JsonSerializer.Serialize(
            createGrid,
            ContractsJsonContext.Default.ToolResponseWriteResultCreateGridResult);
        gridJson.Should().Contain("\"kind\":\"line\"");
        gridJson.Should().Contain("\"data.data.grid.name\"");
    }

    private sealed class ClearRenderer : IModelTextRenderer
    {
        public string Render(ModelText text) => text.Value;
    }
}
