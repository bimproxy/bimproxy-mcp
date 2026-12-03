// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Geometry;

namespace BIMproxy.Core.Tests;

/// <summary>Tests of <see cref="StairsLayout"/>: simple stairs are laid out before Revit sees them.</summary>
public sealed class StairsLayoutTests
{
    [Fact]
    public void A_straight_path_gives_one_run_of_the_exact_length_from_the_first_point()
    {
        IReadOnlyList<StairsRunLayout> runs = StairsLayout.Layout(Path([1, 2], [10, 2]), risers: 18, treadDepth: 0.28, width: 1);

        runs.Should().ContainSingle();
        runs[0].Start.Should().Be(new Point2D(1, 2));
        runs[0].End.X.Should().BeApproximately(1 + (17 * 0.28), 1e-9);
        runs[0].End.Y.Should().BeApproximately(2, 1e-9);
        runs[0].Risers.Should().Be(18);
    }

    [Fact]
    public void An_l_shaped_path_fills_the_first_leg_and_puts_the_rest_after_a_corner_landing()
    {
        // 18 risers of 0.28 m, width 1 m: first leg 4 m long holds floor(3.5 / 0.28) = 12 treads, so 13 risers.
        IReadOnlyList<StairsRunLayout> runs = StairsLayout.Layout(Path([0, 0], [4, 0], [4, 3]), 18, 0.28, 1);

        runs.Should().HaveCount(2);
        runs[0].Risers.Should().Be(13);
        runs[1].Risers.Should().Be(5);
        runs[0].End.X.Should().BeApproximately(3.5, 1e-9);
        runs[0].Start.X.Should().BeApproximately(3.5 - (12 * 0.28), 1e-9);
        runs[1].Start.Should().Be(new Point2D(4, 0.5));
        runs[1].End.Y.Should().BeApproximately(0.5 + (4 * 0.28), 1e-9);
    }

    [Fact]
    public void A_long_first_leg_still_leaves_one_tread_for_the_second_run()
    {
        IReadOnlyList<StairsRunLayout> runs = StairsLayout.Layout(Path([0, 0], [10, 0], [10, 3]), 18, 0.28, 1);

        runs[0].Risers.Should().Be(16);
        runs[1].Risers.Should().Be(2);
        runs[1].End.Y.Should().BeApproximately(0.5 + 0.28, 1e-9);
    }

    [Fact]
    public void A_path_that_is_too_short_says_how_much_length_is_needed()
    {
        BimproxyException error = FluentActions.Invoking(() => StairsLayout.Layout(Path([0, 0], [3, 0]), 18, 0.28, 1))
            .Should().Throw<BimproxyException>().Which;

        error.Code.Should().Be("invalid_arguments");
        error.Message.Should().Contain("4.76 m").And.Contain("3.00 m");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void An_l_shape_too_short_or_not_square_is_refused(bool square)
    {
        IReadOnlyList<IReadOnlyList<double>> path = square ? Path([0, 0], [2, 0], [2, 2]) : Path([0, 0], [4, 0], [6, 3]);

        BimproxyException error = FluentActions.Invoking(() => StairsLayout.Layout(path, 18, 0.28, 1)).Should().Throw<BimproxyException>().Which;

        error.Message.Should().Contain(square ? "do not fit" : "right angles");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public void Paths_need_two_or_three_points(int count)
    {
        var path = new List<IReadOnlyList<double>>();
        for (int i = 0; i < count; i++)
        {
            path.Add([i * 5.0, 0]);
        }

        FluentActions.Invoking(() => StairsLayout.Layout(path, 18, 0.28, 1)).Should().Throw<BimproxyException>().WithMessage("*2 points*");
    }

    private static double[][] Path(params double[][] points) => points;
}
