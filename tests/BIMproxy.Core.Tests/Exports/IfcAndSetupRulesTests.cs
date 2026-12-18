// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Linq;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Tools.Exports;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Exports;

namespace BIMproxy.Core.Tests.Exports;

public sealed class IfcExportChoicesTests
{
    private static ExportRequest Ifc(Func<ExportRequest, ExportRequest> change) => change(new ExportRequest { Format = "ifc", Folder = "exports" });

    private static BimproxyException Refused(ExportRequest request)
    {
        Action act = () => ExportArguments.Validate(request);
        return act.Should().Throw<BimproxyException>().Which;
    }

    [Fact]
    public void Property_sets_turn_the_listed_sets_on_and_the_others_off()
    {
        ValidatedExport v = ExportArguments.Validate(Ifc(r => r with { IfcPropertySets = ["Common", "revit"], IfcBaseQuantities = true, IfcSpaceBoundaries = 2 }));

        v.Ifc!.BaseQuantities.Should().BeTrue();
        v.Ifc.SpaceBoundaries.Should().Be(2);
        var options = v.Ifc.ToOptions().ToDictionary(p => p.Key, p => p.Value);
        options["ExportIFCCommonPropertySets"].Should().Be("true");
        options["ExportInternalRevitPropertySets"].Should().Be("true");
        options["ExportSchedulesAsPsets"].Should().Be("false");
        options["ExportUserDefinedPsets"].Should().Be("false");
    }

    [Fact]
    public void Extras_are_mapped_and_nothing_is_set_by_default()
    {
        ExportArguments.Validate(Ifc(r => r)).Ifc!.IsEmpty.Should().BeTrue();
        ExportArguments.Validate(Ifc(r => r)).Ifc!.ToOptions().Should().BeEmpty();

        var extras = ExportArguments.Validate(Ifc(r => r with { IfcExtras = ["boundingBox", "siteElevation", "boundingBox"] })).Ifc!.ToOptions();

        extras.Select(p => p.Key).Should().Equal("ExportBoundingBox", "IncludeSiteElevation");
    }

    [Fact]
    public void Unknown_names_and_bad_ranges_are_refused_with_the_choices()
    {
        Refused(Ifc(r => r with { IfcPropertySets = ["everything"] })).Hint.Should().Contain("revit").And.Contain("common");
        Refused(Ifc(r => r with { IfcExtras = ["x"] })).Code.Should().Be(ErrorCodes.InvalidArguments);
        Refused(Ifc(r => r with { IfcSpaceBoundaries = 3 })).Message.Should().Contain("ifcSpaceBoundaries");
    }

    [Fact]
    public void User_property_sets_and_their_file_go_together()
    {
        Refused(Ifc(r => r with { IfcPropertySets = ["user"] })).Message.Should().Contain("file");
        Refused(Ifc(r => r with { IfcUserPsetsFile = "p.txt" })).Message.Should().Contain("only used");

        ExportArguments.Validate(Ifc(r => r with { IfcPropertySets = ["user"], IfcUserPsetsFile = " maps/p.txt " })).Ifc!.UserPsetsFile.Should().Be("maps/p.txt");
    }

    [Fact]
    public void Ifc_options_are_refused_for_another_format()
    {
        Refused(new ExportRequest { Format = "nwc", Folder = "exports", Scope = "model", IfcBaseQuantities = true }).Message.Should().Contain("ifc");
    }

    [Fact]
    public void Sat_needs_views_and_takes_no_scope()
    {
        Refused(new ExportRequest { Format = "sat", Folder = "exports" }).Message.Should().Contain("needs views");
        ExportArguments.Validate(new ExportRequest { Format = "sat", Folder = "exports", ViewIds = [4], FileName = "a.sat" }).FileName.Should().Be("a");
        Refused(new ExportRequest { Format = "sat", Folder = "exports", ViewIds = [4], Scope = "model" }).Message.Should().Contain("scope");
    }
}

public sealed class ExportSetupRulesTests
{
    private static ManageExportSetupsRequest Request(string operation = "modify", string kind = "dwg", Func<ManageExportSetupsRequest, ManageExportSetupsRequest>? change = null)
    {
        var request = new ManageExportSetupsRequest { Operation = operation, Kind = kind, Name = " Issue " };
        return change is null ? request : change(request);
    }

    private static BimproxyException Refused(ManageExportSetupsRequest request)
    {
        Action act = () => ExportSetupRules.Check(request);
        return act.Should().Throw<BimproxyException>().Which;
    }

    [Fact]
    public void A_modify_lists_the_options_it_sets()
    {
        ExportSetupPlan plan = ExportSetupRules.Check(Request(change: r => r with { HideScopeBoxes = true, Colors = "index", Unit = "meter" }));

        plan.Name.Should().Be("Issue");
        plan.OptionNames.Should().Equal("hideScopeBoxes", "colors", "unit");
    }

    [Fact]
    public void A_modify_that_changes_nothing_is_refused()
    {
        Refused(Request()).Message.Should().Contain("changes nothing");
        ExportSetupRules.Check(Request(change: r => r with { NewName = "Final" })).NewName.Should().Be("Final");
    }

    [Fact]
    public void Arguments_of_the_other_operation_or_kind_are_refused()
    {
        Refused(Request("create", change: r => r with { NewName = "x" })).Message.Should().Contain("modify");
        Refused(Request(change: r => r with { BasedOn = "x", HideScopeBoxes = true })).Message.Should().Contain("create");
        Refused(Request(kind: "dgn", change: r => r with { Unit = "meter" })).Message.Should().Contain("dwg");
        Refused(Request(kind: "dxf")).Message.Should().Contain("kind");
        Refused(Request("delete")).Message.Should().Contain("operation");
    }

    [Fact]
    public void Names_with_forbidden_characters_are_refused()
    {
        Refused(Request(change: r => r with { Name = "a|b", HideScopeBoxes = true })).Message.Should().Contain("name");
        ExportSetupRules.Check(Request("create", "dgn")).BasedOn.Should().BeNull();
    }
}
