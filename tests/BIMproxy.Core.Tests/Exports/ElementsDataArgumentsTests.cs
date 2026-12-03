// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Linq;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Tools.Exports;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Exports;

namespace BIMproxy.Core.Tests.Exports;

public sealed class ElementsDataArgumentsTests
{
    private static ExportRequest Request(Func<ExportRequest, ExportRequest>? change = null)
    {
        var request = new ExportRequest
        {
            Format = "elements-data",
            Folder = "exports",
            Categories = ["OST_Walls"],
            Parameters = ["Mark", "Comments"],
        };
        return change is null ? request : change(request);
    }

    private static BimproxyException Refused(ExportRequest request)
    {
        Action act = () => ExportArguments.Validate(request);
        return act.Should().Throw<BimproxyException>().Which;
    }

    [Fact]
    public void Elements_data_is_a_known_format_with_a_csv_default()
    {
        ExportFormats.All.Should().Contain("elements-data");

        ValidatedExport v = ExportArguments.Validate(Request());

        v.Format.Should().Be("elements-data");
        v.Json.Should().BeFalse();
        v.Tab.Should().BeFalse();
        v.Categories.Should().Equal("OST_Walls");
        v.Parameters.Should().Equal("Mark", "Comments");
        ExportArguments.Extension("elements-data").Should().Be("csv");
    }

    [Fact]
    public void Names_and_ids_are_trimmed_and_deduplicated()
    {
        ValidatedExport v = ExportArguments.Validate(Request(r => r with
        {
            Categories = [" OST_Walls ", "ost_walls", "OST_Doors"],
            ElementIds = [5, 6, 5],
            Parameters = ["Mark", " mark ", "Comments"],
            DataFormat = "JSON",
            FileName = "walls.JSON",
        }));

        v.Categories.Should().Equal("OST_Walls", "OST_Doors");
        v.ElementIds.Should().Equal(5, 6);
        v.Parameters.Should().Equal("Mark", "Comments");
        v.Json.Should().BeTrue();
        v.FileName.Should().Be("walls");
    }

    [Fact]
    public void Element_ids_alone_are_enough_and_tab_is_a_csv_delimiter()
    {
        ValidatedExport v = ExportArguments.Validate(Request(r => r with { Categories = null, ElementIds = [10], Delimiter = "tab" }));

        v.Tab.Should().BeTrue();
        v.Json.Should().BeFalse();
    }

    [Fact]
    public void A_scope_of_elements_is_required()
    {
        Refused(Request(r => r with { Categories = null })).Message.Should().Contain("categories");
        Refused(Request(r => r with { Categories = [], ElementIds = [] })).Message.Should().Contain("categories");
    }

    [Fact]
    public void Parameters_are_required_and_limited()
    {
        Refused(Request(r => r with { Parameters = null })).Message.Should().Contain("parameters");
        Refused(Request(r => r with { Parameters = [] })).Message.Should().Contain("parameters");
        Refused(Request(r => r with { Parameters = Enumerable.Range(1, ExportTools.MaxParameters + 1).Select(i => "P" + i).ToList() }))
            .Message.Should().Contain("parameters");
        Refused(Request(r => r with { Parameters = ["Mark", " "] })).Message.Should().Contain("empty entry");
    }

    [Fact]
    public void Too_many_element_ids_or_invalid_ids_are_refused()
    {
        Refused(Request(r => r with { ElementIds = Enumerable.Range(1, ExportTools.MaxElements + 1).Select(i => (long)i).ToList() }))
            .Code.Should().Be(ErrorCodes.LimitExceeded);
        Refused(Request(r => r with { ElementIds = [0] })).Message.Should().Contain("invalid id");
    }

    [Fact]
    public void Views_and_sheets_do_not_apply()
    {
        Refused(Request(r => r with { ViewIds = [1] })).Message.Should().Contain("takes no views");
        Refused(Request(r => r with { SheetIds = [1] })).Message.Should().Contain("does not take sheets");
    }

    [Fact]
    public void A_delimiter_does_not_apply_to_json_and_the_format_value_is_checked()
    {
        Refused(Request(r => r with { DataFormat = "json", Delimiter = "tab" })).Message.Should().Contain("delimiter");
        Refused(Request(r => r with { DataFormat = "xml" })).Message.Should().Contain("dataFormat");
    }

    [Theory]
    [InlineData("room_data_csv")]
    [InlineData("ifc")]
    public void The_options_of_elements_data_are_refused_for_other_formats(string format)
    {
        BimproxyException error = Refused(new ExportRequest { Format = format, Folder = "exports", Parameters = ["Mark"] });

        error.Message.Should().Contain("does not apply");
    }
}
