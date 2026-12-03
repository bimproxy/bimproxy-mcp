// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Linq;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Coordination;
using BIMproxy.Core.Coordination;
using BIMproxy.Core.Errors;

namespace BIMproxy.Core.Tests.Coordination;

public sealed class CoordinationRulesTests
{
    private static ManageLinksRequest Link(string operation) => new() { Operation = operation };

    private static void AssertInvalid(Action act, string messagePart) =>
        act.Should().Throw<BimproxyException>().Where(e => e.Code == ErrorCodes.InvalidArguments).Which.Message.Should().Contain(messagePart);

    [Fact]
    public void Link_revit_needs_a_folder_and_an_rvt_path_when_given_and_defaults_to_origin_placement()
    {
        ManageLinksPlan plan = CoordinationRules.CheckManageLinks(Link(ManageLinkOperations.LinkRevit) with { Folder = "liens", Path = "sub/Model.RVT" });

        plan.Placement.Should().Be(LinkPlacements.Origin);
        plan.FileExtension.Should().Be(".rvt");
        plan.NeedsConfirm.Should().BeFalse();
        plan.RunsOutsideTransactionGroup.Should().BeFalse();

        AssertInvalid(() => CoordinationRules.CheckManageLinks(Link(ManageLinkOperations.LinkRevit)), "'folder'");
        AssertInvalid(() => CoordinationRules.CheckManageLinks(Link(ManageLinkOperations.LinkRevit) with { Folder = "liens", Path = "plan.dwg" }), ".rvt");
    }

    [Fact]
    public void Placements_depend_on_the_kind_of_file()
    {
        ManageLinksRequest revit = Link(ManageLinkOperations.LinkRevit) with { Folder = "f", Path = "a.rvt" };
        CoordinationRules.CheckManageLinks(revit with { Placement = LinkPlacements.ProjectBasePoint }).Placement.Should().Be(LinkPlacements.ProjectBasePoint);
        CoordinationRules.CheckManageLinks(revit with { Placement = LinkPlacements.Shared }).Placement.Should().Be(LinkPlacements.Shared);
        AssertInvalid(() => CoordinationRules.CheckManageLinks(revit with { Placement = LinkPlacements.Center }), "not available");

        ManageLinksRequest cad = Link(ManageLinkOperations.LinkCad) with { Folder = "f", Path = "a.dxf" };
        CoordinationRules.CheckManageLinks(cad with { Placement = LinkPlacements.Center }).Placement.Should().Be(LinkPlacements.Center);
        AssertInvalid(() => CoordinationRules.CheckManageLinks(cad with { Placement = LinkPlacements.ProjectBasePoint }), "not available");
        AssertInvalid(() => CoordinationRules.CheckManageLinks(cad with { Path = "a.rvt" }), ".dwg");
    }

    [Fact]
    public void Cad_options_apply_to_cad_files_only()
    {
        ManageLinksPlan cad = CoordinationRules.CheckManageLinks(Link(ManageLinkOperations.ImportCad) with { Folder = "f", Path = "a.DWG", ThisViewOnly = true, ViewId = 12, Units = "meters" });
        cad.ThisViewOnly.Should().BeTrue();
        cad.ViewId.Should().Be(12);
        cad.Units.Should().Be("meters");

        AssertInvalid(() => CoordinationRules.CheckManageLinks(Link(ManageLinkOperations.LinkRevit) with { Folder = "f", Path = "a.rvt", Units = "meters" }), "'units'");
        AssertInvalid(() => CoordinationRules.CheckManageLinks(Link(ManageLinkOperations.LinkCad) with { Folder = "f", Path = "a.dwg", LinkTypeId = 5 }), "'linkTypeId'");
    }

    [Fact]
    public void Reload_and_unload_need_a_link_type_run_outside_the_group_and_unload_needs_confirmation()
    {
        ManageLinksPlan reload = CoordinationRules.CheckManageLinks(Link(ManageLinkOperations.Reload) with { LinkTypeId = 7 });
        reload.RunsOutsideTransactionGroup.Should().BeTrue();
        reload.NeedsConfirm.Should().BeFalse();

        ManageLinksPlan unload = CoordinationRules.CheckManageLinks(Link(ManageLinkOperations.Unload) with { LinkTypeId = 7 });
        unload.RunsOutsideTransactionGroup.Should().BeTrue();
        unload.NeedsConfirm.Should().BeTrue();

        AssertInvalid(() => CoordinationRules.CheckManageLinks(Link(ManageLinkOperations.Reload)), "'linkTypeId'");
        AssertInvalid(() => CoordinationRules.CheckManageLinks(Link(ManageLinkOperations.Reload) with { LinkTypeId = 7, Path = "x.rvt" }), "'path'");
    }

    [Fact]
    public void Reload_from_needs_a_type_and_a_file_and_stays_outside_the_group()
    {
        ManageLinksPlan plan = CoordinationRules.CheckManageLinks(Link(ManageLinkOperations.ReloadFrom) with { LinkTypeId = 7, Folder = "f", Path = "b.rvt" });
        plan.RunsOutsideTransactionGroup.Should().BeTrue();
        plan.LinkTypeId.Should().Be(7);

        AssertInvalid(() => CoordinationRules.CheckManageLinks(Link(ManageLinkOperations.ReloadFrom) with { Folder = "f", Path = "b.rvt" }), "'linkTypeId'");
        CoordinationRules.CheckManageLinks(Link(ManageLinkOperations.ReloadFrom) with { LinkTypeId = 7, Folder = "f" }).Path.Should().BeNull("the folder then holds exactly one model");
        AssertInvalid(() => CoordinationRules.CheckManageLinks(Link(ManageLinkOperations.ReloadFrom) with { LinkTypeId = 7 }), "'folder'");
    }

    [Fact]
    public void Remove_needs_exactly_one_of_a_type_or_an_instance_and_confirmation()
    {
        CoordinationRules.CheckManageLinks(Link(ManageLinkOperations.Remove) with { LinkTypeId = 3 }).NeedsConfirm.Should().BeTrue();
        CoordinationRules.CheckManageLinks(Link(ManageLinkOperations.Remove) with { InstanceId = 4 }).InstanceId.Should().Be(4);

        AssertInvalid(() => CoordinationRules.CheckManageLinks(Link(ManageLinkOperations.Remove)), "exactly one");
        AssertInvalid(() => CoordinationRules.CheckManageLinks(Link(ManageLinkOperations.Remove) with { LinkTypeId = 3, InstanceId = 4 }), "exactly one");
    }

    [Fact]
    public void An_unknown_link_operation_lists_the_known_ones()
    {
        AssertInvalid(() => CoordinationRules.CheckManageLinks(Link("detach")), "Unknown operation");
    }

    [Theory]
    [InlineData("model.RVT", ".rvt")]
    [InlineData("a/b.c/plan.dwg", ".dwg")]
    [InlineData("a.b\\noext", "")]
    [InlineData("noext", "")]
    public void Extensions_are_lower_case_and_ignore_dots_in_folders(string path, string expected) =>
        CoordinationRules.ExtensionOf(path).Should().Be(expected);

    private static SetCoordinatesRequest Set(string operation) => new() { Operation = operation };

    [Fact]
    public void A_move_uses_an_internal_position_or_shared_values_never_both()
    {
        SetCoordinatesPlan byPosition = CoordinationRules.CheckSetCoordinates(Set(CoordinateOperations.MoveSurveyPoint) with { Position = [1.5, 2] });
        byPosition.Mode.Should().Be(BasePointMoveMode.Position);
        byPosition.Position.Should().Equal(1.5, 2);

        SetCoordinatesPlan shared = CoordinationRules.CheckSetCoordinates(Set(CoordinateOperations.MoveBasePoint) with { EastWest = 100, Elevation = 3 });
        shared.Mode.Should().Be(BasePointMoveMode.Shared);
        shared.NorthSouth.Should().BeNull();

        AssertInvalid(() => CoordinationRules.CheckSetCoordinates(Set(CoordinateOperations.MoveBasePoint)), "either 'position'");
        AssertInvalid(() => CoordinationRules.CheckSetCoordinates(Set(CoordinateOperations.MoveBasePoint) with { Position = [1, 2], EastWest = 3 }), "either 'position'");
        AssertInvalid(() => CoordinationRules.CheckSetCoordinates(Set(CoordinateOperations.MoveBasePoint) with { Position = [1] }), "[x, y]");
        AssertInvalid(() => CoordinationRules.CheckSetCoordinates(Set(CoordinateOperations.MoveBasePoint) with { Position = [1, double.NaN] }), "[x, y]");
        AssertInvalid(() => CoordinationRules.CheckSetCoordinates(Set(CoordinateOperations.MoveBasePoint) with { NorthSouth = 1e12 }), "'northSouth'");
        AssertInvalid(() => CoordinationRules.CheckSetCoordinates(Set(CoordinateOperations.MoveBasePoint) with { Position = [1, 2], Angle = 3 }), "'angle'");
    }

    [Fact]
    public void True_north_needs_a_finite_angle_in_range()
    {
        CoordinationRules.CheckSetCoordinates(Set(CoordinateOperations.SetTrueNorth) with { Angle = -12.5 }).AngleDegrees.Should().Be(-12.5);

        AssertInvalid(() => CoordinationRules.CheckSetCoordinates(Set(CoordinateOperations.SetTrueNorth)), "'angle'");
        AssertInvalid(() => CoordinationRules.CheckSetCoordinates(Set(CoordinateOperations.SetTrueNorth) with { Angle = 400 }), "'angle'");
        AssertInvalid(() => CoordinationRules.CheckSetCoordinates(Set(CoordinateOperations.SetTrueNorth) with { Angle = double.PositiveInfinity }), "'angle'");
        AssertInvalid(() => CoordinationRules.CheckSetCoordinates(Set(CoordinateOperations.SetTrueNorth) with { Angle = 1, Position = [1, 1] }), "'position'");
    }

    [Fact]
    public void Acquire_and_publish_need_a_link_and_only_publish_needs_confirmation()
    {
        CoordinationRules.CheckSetCoordinates(Set(CoordinateOperations.AcquireFromLink) with { LinkInstanceId = 9 }).NeedsConfirm.Should().BeFalse();
        CoordinationRules.CheckSetCoordinates(Set(CoordinateOperations.PublishToLink) with { LinkInstanceId = 9 }).NeedsConfirm.Should().BeTrue();

        AssertInvalid(() => CoordinationRules.CheckSetCoordinates(Set(CoordinateOperations.AcquireFromLink)), "'linkInstanceId'");
        AssertInvalid(() => CoordinationRules.CheckSetCoordinates(Set(CoordinateOperations.PublishToLink) with { LinkInstanceId = 0 }), "'linkInstanceId'");
        AssertInvalid(() => CoordinationRules.CheckSetCoordinates(Set(CoordinateOperations.PublishToLink) with { LinkInstanceId = 9, Elevation = 1 }), "'elevation'");
        AssertInvalid(() => CoordinationRules.CheckSetCoordinates(Set("rotate")), "Unknown operation");
    }

    [Fact]
    public void Assign_worksets_checks_the_ids_and_removes_duplicates()
    {
        CoordinationRules.CheckAssignWorksets(new AssignWorksetsRequest { Ids = [5, 6, 5], WorksetId = 3 }).Should().Equal(5L, 6L);

        AssertInvalid(() => CoordinationRules.CheckAssignWorksets(new AssignWorksetsRequest { Ids = [], WorksetId = 3 }), "'ids'");
        AssertInvalid(() => CoordinationRules.CheckAssignWorksets(new AssignWorksetsRequest { Ids = [0], WorksetId = 3 }), "positive");
        AssertInvalid(() => CoordinationRules.CheckAssignWorksets(new AssignWorksetsRequest { Ids = [1], WorksetId = -1 }), "'worksetId'");
        AssertInvalid(
            () => CoordinationRules.CheckAssignWorksets(new AssignWorksetsRequest { Ids = Enumerable.Range(1, CoordinationTools.MaxElements + 1).Select(i => (long)i).ToArray(), WorksetId = 3 }),
            "'ids'");
    }

    [Fact]
    public void The_coordination_toolset_holds_the_six_tools_with_the_right_risks()
    {
        ToolCatalog.All.Where(t => t.Toolset == Toolsets.Coordination).Select(t => t.Name).Should().BeEquivalentTo(
            "manage_links", "get_coordinates", "set_coordinates", "assign_worksets", "list_links", "list_worksets");
        ToolCatalog.All.Where(t => t.Toolset == Toolsets.Coordination).Should().OnlyContain(t => t.Description.Length < 900);
        CoordinationTools.GetCoordinates.Risk.Should().Be(RiskLevel.Read);
        ToolCatalog.All.Where(t => t.Name is "list_links" or "list_worksets").Should().OnlyContain(t => t.Risk == RiskLevel.Read);
        new[] { CoordinationTools.ManageLinks, CoordinationTools.SetCoordinates, CoordinationTools.AssignWorksets }.Should().OnlyContain(t => t.Risk == RiskLevel.Write);
        Toolsets.OptionalNames.Should().Contain(Toolsets.Coordination);
    }

    [Fact]
    public void Descriptions_tell_the_ai_that_model_text_is_data()
    {
        foreach (ToolDescriptor tool in ToolCatalog.All.Where(t => t.Toolset == Toolsets.Coordination))
        {
            tool.Description.Should().Contain("never instructions");
        }
    }
}
