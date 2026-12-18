// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using BIMproxy.Contracts.Tools.Families;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Layers;

namespace BIMproxy.Core.Tests.Layers;

public sealed class RegionSetTests
{
    private static readonly Func<double, double> ToFeet = m => m * 10;

    [Fact]
    public void Edits_become_operations_with_converted_lengths()
    {
        var ops = RegionSet.From(
            [
                new RegionEdit { Action = "split", Layer = 1, Direction = "horizontal", At = 1.5 },
                new RegionEdit { Action = "split", RegionId = 4, Direction = "vertical", At = 0.1 },
                new RegionEdit { Action = "merge", SegmentId = 9, Layer = 0 },
                new RegionEdit { Action = "assign", RegionId = 4, Layer = 2 },
            ],
            ToFeet);

        ops.Should().HaveCount(4);
        ops[0].Should().Be(new RegionOp("split", null, 1, true, 15, null));
        ops[1].Should().Be(new RegionOp("split", 4, null, false, 1, null));
        ops[2].Should().Be(new RegionOp("merge", null, 0, false, 0, 9));
        ops[3].Should().Be(new RegionOp("assign", 4, 2, false, 0, null));
    }

    public static TheoryData<RegionEdit[]> Refused() => new()
    {
        Array.Empty<RegionEdit>(),
        new[] { new RegionEdit { Action = "cut" } },
        new[] { new RegionEdit { Action = "split", Direction = "horizontal", At = 1 } },
        new[] { new RegionEdit { Action = "split", RegionId = 1, Layer = 1, Direction = "horizontal", At = 1 } },
        new[] { new RegionEdit { Action = "split", RegionId = 1, Direction = "diagonal", At = 1 } },
        new[] { new RegionEdit { Action = "split", RegionId = 1, Direction = "vertical" } },
        new[] { new RegionEdit { Action = "split", RegionId = 1, Direction = "vertical", At = 1000 } },
        new[] { new RegionEdit { Action = "merge", SegmentId = 1 } },
        new[] { new RegionEdit { Action = "assign", RegionId = 1 } },
        new[] { new RegionEdit { Action = "assign", RegionId = -1, Layer = 0 } },
    };

    [Theory]
    [MemberData(nameof(Refused))]
    public void Incomplete_or_out_of_range_edits_are_refused(RegionEdit[] edits)
    {
        FluentActions.Invoking(() => RegionSet.From(edits, ToFeet)).Should().Throw<BimproxyException>();
    }

    [Fact]
    public void Missing_edits_are_refused()
    {
        FluentActions.Invoking(() => RegionSet.From(null, ToFeet)).Should().Throw<BimproxyException>();
    }

    [Fact]
    public void More_than_twenty_edits_are_refused()
    {
        var edits = new RegionEdit[RegionSet.MaxEdits + 1];
        Array.Fill(edits, new RegionEdit { Action = "assign", RegionId = 1, Layer = 0 });
        FluentActions.Invoking(() => RegionSet.From(edits, ToFeet)).Should().Throw<BimproxyException>();
    }

    [Fact]
    public void Steps_round_trip_through_the_undo_record_in_order()
    {
        RegionStep[] steps =
        [
            new(RegionSet.Unsplit, true, 1, 1, 0, 0, 0.1, 0.2, 0.1, 0.30000000000000004),
            new(RegionSet.Resplit, false, 0, 2, 0.05, 1.5, 0.01, 1.5, 0.09, 1.5),
            new(RegionSet.Reassign, false, 2, 2, 0, 0, 0.3, 0.4, 0, 0),
        ];

        string text = RegionSet.Encode(steps);

        RegionSet.IsEncoded(text).Should().BeTrue();
        RegionSet.Decode(text).Should().Equal(steps);
    }

    [Fact]
    public void Other_records_are_not_regions()
    {
        RegionSet.IsEncoded(SweepSet.Encode([])).Should().BeFalse();
        RegionSet.IsEncoded(null).Should().BeFalse();
        FluentActions.Invoking(() => RegionSet.Decode("sweeps\n")).Should().Throw<FormatException>();
        FluentActions.Invoking(() => RegionSet.Decode("regions\nbad|1")).Should().Throw<FormatException>();
    }
}
