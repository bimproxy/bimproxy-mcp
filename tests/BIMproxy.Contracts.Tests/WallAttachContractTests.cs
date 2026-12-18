// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Linq;
using System.Text.Json;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools.Walls;

namespace BIMproxy.Contracts.Tests;

public sealed class WallAttachContractTests
{
    [Fact]
    public void Modify_wall_reads_the_location_line_and_the_attachments()
    {
        ModifyWallRequest? request = JsonSerializer.Deserialize(
            "{\"ids\":[5],\"locationLine\":\"finish_face_exterior\",\"keepLocationCurve\":true,\"attachTop\":[11,12],\"attachBase\":[13],\"detach\":[14]}",
            ContractsJsonContext.Default.ModifyWallRequest);

        request!.LocationLine.Should().Be("finish_face_exterior");
        request.KeepLocationCurve.Should().BeTrue();
        request.AttachTop.Should().Equal(11, 12);
        request.AttachBase.Should().Equal(13);
        request.Detach!.All.Should().BeFalse();
        request.Detach.Ids.Should().Equal(14);
    }

    [Fact]
    public void Modify_wall_without_the_new_arguments_reads_as_before()
    {
        ModifyWallRequest? request = JsonSerializer.Deserialize("{\"ids\":[5],\"flip\":true}", ContractsJsonContext.Default.ModifyWallRequest);

        request!.LocationLine.Should().BeNull();
        request.KeepLocationCurve.Should().BeFalse();
        request.AttachTop.Should().BeNull();
        request.AttachBase.Should().BeNull();
        request.Detach.Should().BeNull();
    }

    [Theory]
    [InlineData("\"all\"")]
    [InlineData("\"ALL\"")]
    public void Detach_all_is_read_whatever_its_case(string literal)
    {
        ModifyWallRequest? request = JsonSerializer.Deserialize(
            "{\"ids\":[5],\"detach\":" + literal + "}",
            ContractsJsonContext.Default.ModifyWallRequest);

        request!.Detach!.All.Should().BeTrue();
        request.Detach.Ids.Should().BeEmpty();
    }

    [Theory]
    [InlineData("\"none\"")]
    [InlineData("[]")]
    [InlineData("[1,2,3,4,5,6,7,8,9,10,11]")]
    [InlineData("[\"7\"]")]
    [InlineData("[1.5]")]
    [InlineData("7")]
    [InlineData("true")]
    [InlineData("{}")]
    public void Detach_is_refused_unless_it_is_one_to_ten_ids_or_all(string value)
    {
        Action read = () => JsonSerializer.Deserialize("{\"ids\":[5],\"detach\":" + value + "}", ContractsJsonContext.Default.ModifyWallRequest);

        read.Should().Throw<JsonException>().WithMessage("*detach*");
    }

    [Fact]
    public void Detach_is_written_as_it_was_read()
    {
        string ids = JsonSerializer.Serialize(WallDetach.FromIds([3, 4]), ContractsJsonContext.Default.WallDetach);
        string all = JsonSerializer.Serialize(WallDetach.EveryAttachment(), ContractsJsonContext.Default.WallDetach);

        ids.Should().Be("[3,4]");
        all.Should().Be("\"all\"");
    }

    [Fact]
    public void A_detach_of_more_than_ten_ids_cannot_be_built()
    {
        Action build = () => WallDetach.FromIds(new long[11]);

        build.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void A_wall_summary_carries_the_attachments_and_the_top_and_leaves_them_out_when_null()
    {
        var names = ContractsJsonContext.Default.WallSummary.Properties.Select(p => p.Name).ToList();

        names.Should().Contain(["attachedTop", "attachedBase", "zMax", "locationLine"]);
        ContractsJsonContext.Default.Options.DefaultIgnoreCondition.Should().Be(System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull);
        Summary(null, null, null).AttachedTop.Should().BeNull();
        Summary([11, 12], [13], 4.215).AttachedTop.Should().Equal(11, 12);
    }

    private static WallSummary Summary(long[]? top, long[]? baseIds, double? zMax) => new(
        new ElementRef(1, "u1"),
        new ElementRef(2, "u2"),
        new ModelText("SC Wing Wall", false, DataClass.Technical),
        new ElementRef(3, "u3"),
        null,
        0,
        null,
        3,
        0.2,
        false,
        WallLocationLines.WallCenterline,
        false,
        new CurveSummary(CurveKinds.Line, Points: []),
        AttachedTop: top,
        AttachedBase: baseIds,
        ZMax: zMax);
}
