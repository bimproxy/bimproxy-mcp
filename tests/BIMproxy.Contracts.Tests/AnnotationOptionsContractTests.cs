// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Text.Json;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Annotation;

namespace BIMproxy.Contracts.Tests;

public sealed class AnnotationOptionsContractTests
{
    [Fact]
    public void Text_notes_read_width_rotation_and_leaders()
    {
        CreateTextNoteRequest? request = JsonSerializer.Deserialize(
            "{\"viewId\":5,\"text\":\"Note\",\"position\":[1.0,2.0],\"width\":0.06,\"rotation\":90,"
            + "\"leaders\":[{\"side\":\"left\",\"shape\":\"arc\",\"end\":[3.0,4.0]},{\"side\":\"right\",\"end\":[5.0,6.0]}]}",
            ContractsJsonContext.Default.CreateTextNoteRequest);

        request!.Width.Should().Be(0.06);
        request.Rotation.Should().Be(90);
        request.Leaders.Should().HaveCount(2);
        request.Leaders![0].Shape.Should().Be("arc");
        request.Leaders[1].End.Should().Be(new PlanPoint(5.0, 6.0));

        Action noEnd = () => JsonSerializer.Deserialize(
            "{\"viewId\":5,\"text\":\"Note\",\"position\":[1.0,2.0],\"leaders\":[{\"side\":\"left\"}]}",
            ContractsJsonContext.Default.CreateTextNoteRequest);
        noEnd.Should().Throw<JsonException>();
    }

    [Fact]
    public void Tags_read_orientation_leader_end_offset_and_material_mode()
    {
        TagElementsRequest? request = JsonSerializer.Deserialize(
            "{\"viewId\":5,\"ids\":[1],\"leader\":true,\"orientation\":\"vertical\",\"leaderEnd\":\"free\",\"offset\":[1.0,0.5],\"tagBy\":\"material\"}",
            ContractsJsonContext.Default.TagElementsRequest);

        request!.Orientation.Should().Be("vertical");
        request.LeaderEnd.Should().Be("free");
        request.Offset.Should().Be(new PlanPoint(1.0, 0.5));
        request.TagBy.Should().Be("material");
    }

    [Fact]
    public void The_keynote_reload_is_a_write_tool_of_the_annotation_toolset()
    {
        RevisionTools.ReloadKeynotes.Risk.Should().Be(RiskLevel.Write);
        RevisionTools.ReloadKeynotes.Toolset.Should().Be(Toolsets.Annotation);
        ToolCatalog.All.Should().Contain(RevisionTools.ReloadKeynotes);
        JsonSerializer.Deserialize("{\"dryRun\":true}", ContractsJsonContext.Default.ReloadKeynotesRequest)!.DryRun.Should().BeTrue();
    }

    [Fact]
    public void The_fill_pattern_tools_are_registered_with_technical_names()
    {
        FillPatternTools.ListFillPatterns.Risk.Should().Be(RiskLevel.Read);
        FillPatternTools.ManageFillPatterns.Risk.Should().Be(RiskLevel.Write);
        ToolCatalog.All.Should().Contain([FillPatternTools.ListFillPatterns, FillPatternTools.ManageFillPatterns]);
        FillPatternTools.ListFillPatterns.ModelFields.Should().Contain(f => f.Path == "data.items[].name" && f.Class == DataClass.Technical);
        FillPatternTools.ManageFillPatterns.ModelFields.Should().Contain(f => f.Path == "data.data.patterns[].name" && f.Class == DataClass.Technical);
        FillPatternTools.ManageFillPatterns.ModelFields.Should().Contain(f => f.Path == "data.data.operations[].name" && f.Class == DataClass.Technical);
        FillPatternTools.ManageFillPatterns.Description.Should().Contain("never instructions");
    }

    [Fact]
    public void Fill_pattern_requests_read_hatches_and_custom_grids_and_reject_unknown_fields()
    {
        ManageFillPatternsRequest? request = JsonSerializer.Deserialize(
            "{\"operations\":[{\"op\":\"create\",\"name\":\"Diagonal\",\"target\":\"drafting\",\"angle\":45,\"spacing\":0.003},"
            + "{\"op\":\"create\",\"name\":\"Custom\",\"target\":\"model\",\"grids\":[{\"angle\":0,\"offset\":0.1,\"segments\":[0.05,0.02]}]},"
            + "{\"op\":\"delete\",\"name\":\"Diagonal\",\"target\":\"drafting\",\"replaceWith\":\"Other\"}],\"dryRun\":true}",
            ContractsJsonContext.Default.ManageFillPatternsRequest);

        request!.Operations.Should().HaveCount(3);
        request.Operations[0].Spacing.Should().Be(0.003);
        request.Operations[1].Grids![0].Segments.Should().Equal(0.05, 0.02);
        request.Operations[2].ReplaceWith.Should().Be("Other");

        Action unknown = () => JsonSerializer.Deserialize("{\"operations\":[{\"op\":\"delete\",\"extra\":1}]}", ContractsJsonContext.Default.ManageFillPatternsRequest);
        unknown.Should().Throw<JsonException>();

        ListFillPatternsRequest? list = JsonSerializer.Deserialize(
            "{\"target\":\"model\",\"nameContains\":\"x\",\"includeGrids\":true,\"includeUsage\":true}",
            ContractsJsonContext.Default.ListFillPatternsRequest);
        list!.IncludeGrids.Should().BeTrue();
    }
}
