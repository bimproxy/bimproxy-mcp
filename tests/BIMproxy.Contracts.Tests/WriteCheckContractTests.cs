// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Linq;
using System.Text.Json;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools.Elements;

namespace BIMproxy.Contracts.Tests;

/// <summary>Contract of the write check and of the cut element lists (ADR 0031 sections 3, 4, 5 and 7).</summary>
public sealed class WriteCheckContractTests
{
    private static string Write(WriteResult<DeleteElementsResult> result)
    {
        var response = new ToolResponse<WriteResult<DeleteElementsResult>>(result, null, null, null, [], []);
        using IDisposable egress = ModelTextEgress.Enter(new ClearRenderer());
        return JsonSerializer.Serialize(response, ContractsJsonContext.Default.ToolResponseWriteResultDeleteElementsResult);
    }

    private static WriteResult<DeleteElementsResult> Result(
        WriteCheck? check = null,
        int? createdTotal = null) =>
        new(
            new DeleteElementsResult([1], 1),
            DryRun: false,
            Summary: "s",
            Created: [new ElementRef(5, "u5")],
            Modified: [],
            Deleted: [],
            Changes: [],
            TotalChanges: 0,
            Undo: UndoAvailability.ForCall("c1"),
            Check: check,
            CreatedTotal: createdTotal);

    [Fact]
    public void Without_check_and_without_cut_the_json_is_what_it_was_before()
    {
        string json = Write(Result());

        json.Should().Be("{\"data\":{\"data\":{\"requestedIds\":[1],\"deletedCount\":1},\"dryRun\":false,\"summary\":\"s\",\"created\":[{\"id\":5,\"uniqueId\":\"u5\"}],\"modified\":[],\"deleted\":[],\"changes\":[],\"totalChanges\":0,\"undo\":{\"available\":true,\"callId\":\"c1\"}},\"untrustedFields\":[],\"warnings\":[]}");
        json.Should().NotContain("check").And.NotContain("Total");
    }

    [Fact]
    public void A_healthy_check_is_as_short_as_the_adr_says()
    {
        string json = JsonSerializer.Serialize(new WriteCheck(true, 12), ContractsJsonContext.Default.WriteCheck);

        json.Should().Be("{\"ok\":true,\"checked\":12}");
        Write(Result(new WriteCheck(true, 12))).Should().Contain("\"check\":{\"ok\":true,\"checked\":12}");
    }

    [Fact]
    public void A_check_with_issues_omits_absent_members_and_keeps_at_as_a_three_number_array()
    {
        var check = new WriteCheck(
            false,
            3,
            [
                new WriteCheckIssue(WriteCheckCodes.RevitWarning, 1, "Read the warning.", [new WriteCheckItem([7, 8], Detail: new ModelText("Highlighted walls overlap.", false))]),
                new WriteCheckIssue(WriteCheckCodes.WallEndNearMiss, 4, "Extend the wall.", [new WriteCheckItem([9], At: [1.5, 2, 0], Measure: 0.02), new WriteCheckItem([10])]),
            ]);

        using IDisposable egress = ModelTextEgress.Enter(new ClearRenderer());
        string json = JsonSerializer.Serialize(check, ContractsJsonContext.Default.WriteCheck);

        json.Should().Be("{\"ok\":false,\"checked\":3,\"issues\":[" +
            "{\"code\":\"revit_warning\",\"count\":1,\"fix\":\"Read the warning.\",\"items\":[{\"ids\":[7,8],\"detail\":\"Highlighted walls overlap.\"}]}," +
            "{\"code\":\"wall_end_near_miss\",\"count\":4,\"fix\":\"Extend the wall.\",\"items\":[{\"ids\":[9],\"at\":[1.5,2,0],\"measure\":0.02},{\"ids\":[10]}]}]}");
    }

    [Fact]
    public void Skipped_entries_omit_their_optional_members()
    {
        var check = new WriteCheck(
            true,
            200,
            Skipped: [new WriteCheckSkipped(WriteCheckSkipReasons.Sampled, Checked: 200, Of: 1500), new WriteCheckSkipped(WriteCheckSkipReasons.TimeBudget, WriteCheckCodes.Overlap), new WriteCheckSkipped(WriteCheckSkipReasons.ProbeFailed)]);

        string json = JsonSerializer.Serialize(check, ContractsJsonContext.Default.WriteCheck);

        json.Should().Be("{\"ok\":true,\"checked\":200,\"skipped\":[{\"reason\":\"sampled\",\"checked\":200,\"of\":1500},{\"reason\":\"time_budget\",\"code\":\"overlap\"},{\"reason\":\"probe_failed\"}]}");
    }

    [Fact]
    public void Every_record_round_trips_through_the_json_context()
    {
        var check = new WriteCheck(
            false,
            2,
            [new WriteCheckIssue(WriteCheckCodes.OffAxis, 1, "Align.", [new WriteCheckItem([1], [0, 0, 3], 0.4)])],
            [new WriteCheckSkipped(WriteCheckSkipReasons.Sampled, null, 1, 2)]);

        string json = JsonSerializer.Serialize(check, ContractsJsonContext.Default.WriteCheck);
        WriteCheck back = JsonSerializer.Deserialize(json, ContractsJsonContext.Default.WriteCheck)!;

        back.Ok.Should().BeFalse();
        back.Checked.Should().Be(2);
        back.Issues!.Single().Items.Single().At.Should().Equal(0, 0, 3);
        back.Issues!.Single().Items.Single().Measure.Should().Be(0.4);
        back.Skipped!.Single().Should().Be(new WriteCheckSkipped("sampled", null, 1, 2));
        JsonSerializer.Deserialize(JsonSerializer.Serialize(check.Issues![0], ContractsJsonContext.Default.WriteCheckIssue), ContractsJsonContext.Default.WriteCheckIssue)!.Code.Should().Be("off_axis");
        JsonSerializer.Deserialize(JsonSerializer.Serialize(check.Issues![0].Items[0], ContractsJsonContext.Default.WriteCheckItem), ContractsJsonContext.Default.WriteCheckItem)!.Ids.Should().Equal(1);
    }

    [Fact]
    public void Cut_lists_carry_their_total_only_when_cut()
    {
        Write(Result(createdTotal: 1500)).Should().Contain("\"createdTotal\":1500").And.NotContain("modifiedTotal").And.NotContain("deletedTotal");
        WriteResult.MaxListed.Should().Be(100);
    }

    [Fact]
    public void Codes_and_reasons_are_the_closed_lists_of_the_adr()
    {
        WriteCheckCodes.All.Should().Equal(
            "revit_warning",
            "duplicate",
            "overlap",
            "wall_end_near_miss",
            "off_axis",
            "room_not_enclosed",
            "room_not_placed",
            "host_missing",
            "no_level",
            "off_charter");
        WriteCheckSkipReasons.All.Should().Equal("sampled", "time_budget", "probe_failed");
        WriteCheck.MaxItems.Should().Be(20);
        WriteCheck.MaxIdsPerItem.Should().Be(5);
    }

    [Fact]
    public void The_warning_detail_is_declared_with_the_data_class_of_qa_check_warnings()
    {
        WriteModelFields.Base.Should().ContainSingle(f => f.Path == "data.check.issues[].items[].detail" && f.Class == DataClass.FreeText);
    }

    private sealed class ClearRenderer : IModelTextRenderer
    {
        public string Render(ModelText text) => text.Value;
    }

    [Fact]
    public void Warnings_on_created_elements_are_written_only_when_there_are_some()
    {
        JsonSerializer.Serialize(new WriteCheck(true, 3, WarningsOnCreated: 1), ContractsJsonContext.Default.WriteCheck)
            .Should().Be("{\"ok\":true,\"checked\":3,\"warningsOnCreated\":1}");
        JsonSerializer.Serialize(new WriteCheck(true, 3), ContractsJsonContext.Default.WriteCheck).Should().NotContain("warningsOnCreated");
    }
}
