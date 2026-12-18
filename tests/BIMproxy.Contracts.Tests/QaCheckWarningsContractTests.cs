// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Text.Json;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools.Qa;

namespace BIMproxy.Contracts.Tests;

/// <summary>Filters and elements of the 'warnings' check of <c>qa_check</c>.</summary>
public sealed class QaCheckWarningsContractTests
{
    [Fact]
    public void The_three_filters_are_read_from_the_request()
    {
        const string json = "{\"check\":\"warnings\",\"ids\":[4,5],\"box\":{\"min\":[0,0,0],\"max\":[5,5,3]},\"failureNames\":[\"OverlapFailures.WallsOverlap\"]}";

        QaCheckRequest request = JsonSerializer.Deserialize(json, ContractsJsonContext.Default.QaCheckRequest)!;

        request.Ids.Should().Equal(4, 5);
        request.Box!.Max.Should().Equal(5, 5, 3);
        request.FailureNames.Should().Equal("OverlapFailures.WallsOverlap");
    }

    [Fact]
    public void A_request_of_0_3_still_parses_and_has_no_filter()
    {
        QaCheckRequest request = JsonSerializer.Deserialize("{\"check\":\"warnings\",\"limit\":5}", ContractsJsonContext.Default.QaCheckRequest)!;

        request.Ids.Should().BeNull();
        request.Box.Should().BeNull();
        request.FailureNames.Should().BeNull();
    }

    [Fact]
    public void A_warning_issue_carries_its_failure_and_every_element_but_other_issues_do_not()
    {
        var warning = new QaIssue(new ElementRef(4, "u4"), "revit_warning", null, null, "hint", "9f0f8fc0-0000-0000-0000-000000000001", "OverlapFailures.WallsOverlap", [4, 5], 2);
        var room = new QaIssue(null, "room_not_placed", null, "delete_elements", "hint");

        string json = JsonSerializer.Serialize(new QaCheckResult("warnings", 2, [], [warning, room], null), ContractsJsonContext.Default.QaCheckResult);

        json.Should().Contain("\"failureId\":\"9f0f8fc0-0000-0000-0000-000000000001\"")
            .And.Contain("\"failureName\":\"OverlapFailures.WallsOverlap\"")
            .And.Contain("\"elements\":[4,5],\"elementCount\":2");
        json.Split("room_not_placed")[1].Should().NotContain("failureId").And.NotContain("elementCount");
    }
}
