// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using System.Linq;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Geometry;

namespace BIMproxy.Core.Tests;

/// <summary>Tests of <see cref="StairsSketch"/>: sketched runs are checked before Revit sees them.</summary>
public sealed class StairsSketchTests
{
    [Fact]
    public void A_straight_run_keeps_its_risers_and_walks_along_one_line()
    {
        SketchedRunLayout run = StairsSketch.Check(Left(), Right(), Risers(5), 0);

        run.Risers.Should().HaveCount(5);
        run.Risers[0].Left.Should().Be(new Point2D(0, 0.5));
        run.Risers[0].Right.Should().Be(new Point2D(0, -0.5));
        run.Path.Should().Equal(new Point2D(0, 0), new Point2D(1.2, 0));
    }

    [Fact]
    public void A_riser_drawn_from_the_right_to_the_left_is_turned_round()
    {
        double[][][] risers = [[[0, -0.5], [0, 0.5]], [[0.3, -0.5], [0.3, 0.5]]];

        SketchedRunLayout run = StairsSketch.Check(Left(), Right(), risers, 0);

        run.Risers.Select(r => r.Left.Y).Should().OnlyContain(y => y == 0.5);
    }

    [Fact]
    public void A_bent_run_walks_through_the_middle_of_every_riser_turning_where_the_run_turns()
    {
        double[][] left = [[0, 0.5], [1, 0.5], [1, 3]];
        double[][] right = [[0, -0.5], [2, -0.5], [2, 3]];
        double[][][] risers = [[[0, 0.5], [0, -0.5]], [[0.5, 0.5], [0.5, -0.5]], [[1, 1], [2, 1]], [[1, 2], [2, 2]]];

        SketchedRunLayout run = StairsSketch.Check(left, right, risers, 0);

        run.Path.Should().HaveCountGreaterThan(2);
        run.Path[0].Should().Be(new Point2D(0, 0));
        run.Path[^1].Should().Be(new Point2D(1.5, 2));
    }

    [Theory]
    [InlineData("risers", "'risers' must hold")]
    [InlineData("touching", "touch")]
    [InlineData("off", "does not join")]
    [InlineData("order", "not above")]
    [InlineData("point", "[x, y]")]
    public void A_bad_sketch_is_refused_with_the_run_and_the_reason(string fault, string message)
    {
        IReadOnlyList<IReadOnlyList<double>> left = Left();
        IReadOnlyList<IReadOnlyList<double>> right = Right();
        IReadOnlyList<IReadOnlyList<IReadOnlyList<double>>> risers = Risers(3);
        switch (fault)
        {
            case "risers":
                risers = Risers(1);
                break;
            case "touching":
                right = [[0, 0.52], [1.2, 0.52]];
                break;
            case "off":
                risers = [[[0, 0.5], [0, -0.5]], [[0.3, 0.2], [0.3, -0.5]]];
                break;
            case "order":
                risers = [[[0.3, 0.5], [0.3, -0.5]], [[0, 0.5], [0, -0.5]]];
                break;
            default:
                left = [[0, 0.5], [double.NaN, 0.5]];
                break;
        }

        BimproxyException error = FluentActions.Invoking(() => StairsSketch.Check(left, right, risers, 1)).Should().Throw<BimproxyException>().Which;

        error.Code.Should().Be("invalid_arguments");
        error.Message.Should().StartWith("Sketched run 2: ").And.Contain(message);
    }

    private static double[][] Left() => [[0, 0.5], [1.2, 0.5]];

    private static double[][] Right() => [[0, -0.5], [1.2, -0.5]];

    private static double[][][] Risers(int count) =>
        Enumerable.Range(0, count).Select(i => new[] { new[] { i * 0.3, 0.5 }, new[] { i * 0.3, -0.5 } }).ToArray();
}
