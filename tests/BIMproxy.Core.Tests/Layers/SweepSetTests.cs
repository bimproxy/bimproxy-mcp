// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using BIMproxy.Contracts.Tools.Families;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Layers;

namespace BIMproxy.Core.Tests.Layers;

public sealed class SweepSetTests
{
    private static readonly Func<double, double> ToFeet = m => m * 10;

    [Fact]
    public void Edits_become_sweeps_with_defaults_and_converted_lengths()
    {
        var sweeps = SweepSet.From(
            [
                new SweepEdit { Kind = "sweep", Side = "exterior", Distance = 0.3, MaterialId = 7 },
                new SweepEdit { Kind = "reveal", Side = "interior", Distance = 2.5, FromTop = true, Offset = -0.01, MaterialId = 7, CutByInserts = false },
            ],
            ToFeet);

        sweeps.Should().HaveCount(2);
        sweeps[0].Should().Be(new AssemblySweep(false, true, -1, 7, 3, false, 0, false, false, true, 0, false));
        sweeps[1].Reveal.Should().BeTrue();
        sweeps[1].MaterialId.Should().Be(-1, "a reveal has no material");
        sweeps[1].Offset.Should().BeApproximately(-0.1, 1e-12);
        sweeps[1].CutByInserts.Should().BeFalse();
    }

    [Fact]
    public void An_empty_list_removes_every_sweep_but_none_is_refused()
    {
        SweepSet.From([], ToFeet).Should().BeEmpty();
        FluentActions.Invoking(() => SweepSet.From(null, ToFeet)).Should().Throw<BimproxyException>();
    }

    [Theory]
    [InlineData("rib", "exterior", 0.1)]
    [InlineData("sweep", "left", 0.1)]
    [InlineData("sweep", "exterior", -0.1)]
    [InlineData("sweep", "exterior", 1000)]
    public void Bad_kinds_sides_and_distances_are_refused(string kind, string side, double distance)
    {
        FluentActions.Invoking(() => SweepSet.From([new SweepEdit { Kind = kind, Side = side, Distance = distance }], ToFeet)).Should().Throw<BimproxyException>();
    }

    [Fact]
    public void Too_many_sweeps_and_bad_ids_are_refused()
    {
        var many = new SweepEdit[SweepSet.MaxSweeps + 1];
        Array.Fill(many, new SweepEdit { Kind = "sweep", Side = "exterior", Distance = 0.1 });

        FluentActions.Invoking(() => SweepSet.From(many, ToFeet)).Should().Throw<BimproxyException>();
        FluentActions.Invoking(() => SweepSet.From([new SweepEdit { Kind = "sweep", Side = "exterior", Distance = 0.1, ProfileId = 0 }], ToFeet)).Should().Throw<BimproxyException>();
    }

    [Fact]
    public void Encode_and_decode_keep_every_value_exactly()
    {
        AssemblySweep[] sweeps =
        [
            new(false, true, 4242, 7, 0.065616797900262469, false, -0.0328, true, true, false, 0.1, true),
            new(true, false, -1, -1, 8.2, true, 0, false, false, true, 0, false),
        ];

        SweepSet.IsEncoded(SweepSet.Encode(sweeps)).Should().BeTrue();
        SweepSet.Decode(SweepSet.Encode(sweeps)).Should().Equal(sweeps);
        SweepSet.Decode(SweepSet.Encode([])).Should().BeEmpty();
    }

    [Fact]
    public void A_layer_record_is_not_a_sweep_record()
    {
        SweepSet.IsEncoded("1;1;-1;2;0;0\nfinish1|0.1|1;-1;-1;1|\n").Should().BeFalse();
        SweepSet.IsEncoded(null).Should().BeFalse();
        FluentActions.Invoking(() => SweepSet.Decode("sweeps\n1|2\n")).Should().Throw<FormatException>();
    }

    [Fact]
    public void Describe_names_each_sweep_and_none_when_empty()
    {
        SweepSet.Describe([], f => f / 10).Should().Be("none");
        SweepSet.Describe([new AssemblySweep(true, false, -1, -1, 3, true, 0, false, false, true, 0, false)], f => f / 10).Should().Be("reveal interior 0.3 from top");
    }
}
