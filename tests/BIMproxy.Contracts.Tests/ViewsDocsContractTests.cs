// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Linq;
using System.Text.Json;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Annotation;
using BIMproxy.Contracts.Tools.Architecture;
using BIMproxy.Contracts.Tools.Schedules;
using BIMproxy.Contracts.Tools.Sheets;
using BIMproxy.Contracts.Tools.Views;

namespace BIMproxy.Contracts.Tests;

public sealed class ViewsDocsContractTests
{
    [Fact]
    public void Schedule_changes_read_fonts_colours_and_unit_formats()
    {
        EditScheduleRequest request = JsonSerializer.Deserialize(
            """
            {"scheduleId":7,"changes":[
              {"action":"update_field","fieldIndex":1,"fontName":"Arial","fontSizePt":10,"bold":true,"textColor":"#112233","unit":"millimeters","symbol":"mm","accuracy":1,"suppressTrailingZeros":true},
              {"action":"set_style","target":"title","backgroundColor":"#FFEEDD","italic":true}]}
            """,
            ContractsJsonContext.Default.EditScheduleRequest)!;

        request.Changes[0].FontSizePt.Should().Be(10);
        request.Changes[0].Unit.Should().Be("millimeters");
        request.Changes[0].Accuracy.Should().Be(1);
        request.Changes[1].Target.Should().Be("title");
        request.Changes[1].Italic.Should().BeTrue();
    }

    [Fact]
    public void Crop_region_reads_a_polygon_and_the_shape_removal()
    {
        SetCropRegionRequest request = JsonSerializer.Deserialize(
            """{"viewId":5,"shape":[[0,0],[6,0],[6,4],[3,6],[0,4]]}""",
            ContractsJsonContext.Default.SetCropRegionRequest)!;
        request.Shape.Should().HaveCount(5);
        request.Shape![3].Y.Should().Be(6);

        SetCropRegionRequest removal = JsonSerializer.Deserialize(
            """{"viewId":5,"removeShape":true}""",
            ContractsJsonContext.Default.SetCropRegionRequest)!;
        removal.RemoveShape.Should().BeTrue();
        removal.Shape.Should().BeNull();
    }

    [Fact]
    public void View_properties_read_link_display_sun_and_shadows()
    {
        SetViewPropertiesRequest request = JsonSerializer.Deserialize(
            """
            {"viewIds":[1],"shadows":true,"sunPath":false,
             "linkDisplays":[{"linkId":10,"mode":"byLinkView","linkedViewId":99}],
             "sun":{"type":"singleDay","start":"2026-06-21T07:00:00Z","end":"2026-06-21T19:00:00Z"}}
            """,
            ContractsJsonContext.Default.SetViewPropertiesRequest)!;

        request.Shadows.Should().BeTrue();
        request.LinkDisplays!.Single().LinkedViewId.Should().Be(99);
        request.Sun!.Type.Should().Be(SunStudyTypes.SingleDay);
    }

    [Fact]
    public void Revision_requests_read_numbering_sequences_and_visibility()
    {
        ManageRevisionsRequest numbering = JsonSerializer.Deserialize(
            """{"operation":"set_numbering","numbering":"perSheet","cloudSpacingMm":12}""",
            ContractsJsonContext.Default.ManageRevisionsRequest)!;
        numbering.Numbering.Should().Be("perSheet");
        numbering.CloudSpacingMm.Should().Be(12);

        ManageRevisionsRequest sequence = JsonSerializer.Deserialize(
            """{"operation":"create_sequence","sequenceName":"Letters","characters":["A","B","C"],"prefix":"R-"}""",
            ContractsJsonContext.Default.ManageRevisionsRequest)!;
        sequence.Characters.Should().Equal("A", "B", "C");

        ManageRevisionsRequest modify = JsonSerializer.Deserialize(
            """{"operation":"modify","revisionId":3,"sequenceId":4,"visibility":"tag"}""",
            ContractsJsonContext.Default.ManageRevisionsRequest)!;
        modify.SequenceId.Should().Be(4);
        modify.Visibility.Should().Be("tag");
    }

    [Fact]
    public void Area_computation_and_guide_grid_operations_are_declared()
    {
        ManageAreasRequest areas = JsonSerializer.Deserialize(
            """{"operation":"set_computation","computeVolumes":true,"roomBoundary":"coreCenter"}""",
            ContractsJsonContext.Default.ManageAreasRequest)!;
        areas.ComputeVolumes.Should().BeTrue();
        areas.RoomBoundary.Should().Be(RoomBoundaryLocations.CoreCenter);

        ManageSheetsRequest sheets = JsonSerializer.Deserialize(
            """{"operation":"assign_guide_grid","sheetIds":[1,2],"guideGridId":50}""",
            ContractsJsonContext.Default.ManageSheetsRequest)!;
        sheets.GuideGridId.Should().Be(50);
        sheets.Operation.Should().Be(SheetOperations.AssignGuideGrid);
    }

    [Fact]
    public void Color_fill_requests_read_entries_of_any_value_type()
    {
        ManageColorFillRequest request = JsonSerializer.Deserialize(
            """
            {"operation":"modify","schemeId":9,"title":"Departments","parameter":"ROOM_DEPARTMENT",
             "entries":[{"value":"Office","color":"#00AA00","caption":"Offices"},{"value":12.5,"visible":false}],
             "legendPoint":[1,2]}
            """,
            ContractsJsonContext.Default.ManageColorFillRequest)!;

        request.Entries.Should().HaveCount(2);
        request.Entries![0].Value.GetString().Should().Be("Office");
        request.Entries[1].Value.GetDouble().Should().Be(12.5);
        request.LegendPoint!.X.Should().Be(1);
    }

    [Fact]
    public void The_new_tools_are_registered_in_their_toolsets()
    {
        ToolCatalog.All.Single(d => d.Name == ColorFillTools.ManageName).Toolset.Should().Be(Toolsets.Architecture);
        ToolCatalog.All.Single(d => d.Name == ColorFillTools.ListName).Risk.Should().Be(RiskLevel.Read);
        ToolCatalog.All.Single(d => d.Name == LegendComponentTool.Name).Toolset.Should().Be(Toolsets.Views);
    }
}
