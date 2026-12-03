// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Tools.Walls;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Geometry;

namespace BIMproxy.Core.Tests.Geometry;

public sealed class WallPathBuilderTests
{
    [Fact]
    public void Open_polyline_builds_one_segment_per_consecutive_pair()
    {
        IReadOnlyList<IReadOnlyList<double>> points =
        [
            [0.0, 0.0],
            [6.0, 0.0],
            [6.0, 4.0],
        ];

        IReadOnlyList<WallSegment2D> segments = WallPathBuilder.BuildSegments(points, closed: false);

        segments.Should().Equal(
            new WallSegment2D(0.0, 0.0, 6.0, 0.0),
            new WallSegment2D(6.0, 0.0, 6.0, 4.0));
        segments[0].LengthMetres.Should().BeApproximately(6.0, 1e-9);
        segments[1].LengthMetres.Should().BeApproximately(4.0, 1e-9);
    }

    [Fact]
    public void Closed_rectangle_adds_closing_segment_back_to_start()
    {
        IReadOnlyList<IReadOnlyList<double>> points =
        [
            [0.0, 0.0],
            [20.0, 0.0],
            [20.0, 12.0],
            [0.0, 12.0],
        ];

        IReadOnlyList<WallSegment2D> segments = WallPathBuilder.BuildSegments(points, closed: true);

        segments.Should().Equal(
            new WallSegment2D(0.0, 0.0, 20.0, 0.0),
            new WallSegment2D(20.0, 0.0, 20.0, 12.0),
            new WallSegment2D(20.0, 12.0, 0.0, 12.0),
            new WallSegment2D(0.0, 12.0, 0.0, 0.0));
    }

    [Fact]
    public void Closed_rectangle_with_repeated_first_vertex_does_not_create_zero_length_segment()
    {
        IReadOnlyList<IReadOnlyList<double>> points =
        [
            [0.0, 0.0],
            [20.0, 0.0],
            [20.0, 12.0],
            [0.0, 12.0],
            [0.0, 0.0],
        ];

        IReadOnlyList<WallSegment2D> segments = WallPathBuilder.BuildSegments(points, closed: true);

        segments.Should().HaveCount(4);
        segments[3].Should().Be(new WallSegment2D(0.0, 12.0, 0.0, 0.0));
    }

    [Fact]
    public void Open_polyline_at_maximum_200_points_succeeds()
    {
        var points = new List<IReadOnlyList<double>>(CreateWallTool.MaxPoints);
        for (int i = 0; i < CreateWallTool.MaxPoints; i++)
        {
            points.Add([i * 1.0, (i % 2) * 1.0]);
        }

        IReadOnlyList<WallSegment2D> segments = WallPathBuilder.BuildSegments(points, closed: false);

        segments.Should().HaveCount(CreateWallTool.MaxPoints - 1);
    }

    [Fact]
    public void Rejects_fewer_than_two_points_or_more_than_200_points()
    {
        Action nullPoints = () => WallPathBuilder.BuildSegments(null, closed: false);
        Action singlePoint = () => WallPathBuilder.BuildSegments([[0.0, 0.0]], closed: false);

        var tooMany = new List<IReadOnlyList<double>>(CreateWallTool.MaxPoints + 1);
        for (int i = 0; i <= CreateWallTool.MaxPoints; i++)
        {
            tooMany.Add([i * 1.0, 0.0]);
        }

        Action overLimit = () => WallPathBuilder.BuildSegments(tooMany, closed: false);

        nullPoints.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.InvalidArguments);
        singlePoint.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.InvalidArguments);
        overLimit.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.InvalidArguments);
    }

    [Fact]
    public void Closed_loop_requires_at_least_three_distinct_vertices()
    {
        Action twoPoints = () => WallPathBuilder.BuildSegments([[0.0, 0.0], [5.0, 0.0]], closed: true);
        Action twoDistinctWithRepeat = () => WallPathBuilder.BuildSegments([[0.0, 0.0], [5.0, 0.0], [0.0, 0.0]], closed: true);

        twoPoints.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.InvalidArguments);
        twoDistinctWithRepeat.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.InvalidArguments);
    }

    [Fact]
    public void Rejects_malformed_non_finite_out_of_range_or_short_segments()
    {
        Action wrongDim = () => WallPathBuilder.BuildSegments([[0.0, 0.0, 0.0], [5.0, 0.0]], closed: false);
        Action nanCoord = () => WallPathBuilder.BuildSegments([[double.NaN, 0.0], [5.0, 0.0]], closed: false);
        Action infCoord = () => WallPathBuilder.BuildSegments([[0.0, double.PositiveInfinity], [5.0, 0.0]], closed: false);
        Action hugeCoord = () => WallPathBuilder.BuildSegments([[9500.0, 0.0], [9505.0, 0.0]], closed: false);
        Action shortSegment = () => WallPathBuilder.BuildSegments([[0.0, 0.0], [0.0005, 0.0]], closed: false);
        Action shortCustom = () => WallPathBuilder.BuildSegments([[0.0, 0.0], [0.004, 0.0]], closed: false, minSegmentLengthMetres: 0.005);

        wrongDim.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.InvalidArguments);
        nanCoord.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.InvalidArguments);
        infCoord.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.InvalidArguments);
        hugeCoord.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.InvalidArguments);
        shortSegment.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.InvalidArguments);
        shortCustom.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.InvalidArguments);
    }

    [Theory]
    [InlineData(null, WallLocationLines.WallCenterline)]
    [InlineData("wall_centerline", WallLocationLines.WallCenterline)]
    [InlineData(" CORE_CENTERLINE ", WallLocationLines.CoreCenterline)]
    [InlineData("finish_face_exterior", WallLocationLines.FinishFaceExterior)]
    [InlineData("Finish_Face_Interior", WallLocationLines.FinishFaceInterior)]
    [InlineData("core_exterior", WallLocationLines.CoreExterior)]
    [InlineData("core_interior", WallLocationLines.CoreInterior)]
    public void ParseLocationLine_normalizes_valid_values(string? raw, string expected)
    {
        WallPathBuilder.ParseLocationLine(raw).Should().Be(expected);
    }

    [Fact]
    public void ParseLocationLine_rejects_unknown_value()
    {
        Action act = () => WallPathBuilder.ParseLocationLine("exterior_face");
        act.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.InvalidArguments);
    }

    [Fact]
    public void ValidateHeight_and_ValidateOffset_enforce_bounds()
    {
        WallPathBuilder.ValidateHeight(3.2).Should().Be(3.2);
        WallPathBuilder.ValidateOffset(-0.25, "baseOffset").Should().Be(-0.25);
        WallPathBuilder.ValidateOffset(0.0, "topOffset").Should().Be(0.0);

        Action zeroHeight = () => WallPathBuilder.ValidateHeight(0.0);
        Action negativeHeight = () => WallPathBuilder.ValidateHeight(-1.0);
        Action nanHeight = () => WallPathBuilder.ValidateHeight(double.NaN);
        Action hugeHeight = () => WallPathBuilder.ValidateHeight(9500.0);
        Action nanOffset = () => WallPathBuilder.ValidateOffset(double.NaN, "baseOffset");
        Action hugeOffset = () => WallPathBuilder.ValidateOffset(-9500.0, "topOffset");

        zeroHeight.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.InvalidArguments);
        negativeHeight.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.InvalidArguments);
        nanHeight.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.InvalidArguments);
        hugeHeight.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.InvalidArguments);
        nanOffset.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.InvalidArguments);
        hugeOffset.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.InvalidArguments);
    }

    [Fact]
    public void ValidateWallIds_deduplicates_and_rejects_invalid_lists()
    {
        WallPathBuilder.ValidateWallIds([10, 20, 10, 30]).Should().Equal(10, 20, 30);

        Action empty = () => WallPathBuilder.ValidateWallIds([]);
        Action nonPositive = () => WallPathBuilder.ValidateWallIds([10, 0]);
        var tooMany = new long[ModifyWallTool.MaxIds + 1];
        for (int i = 0; i < tooMany.Length; i++)
        {
            tooMany[i] = i + 1;
        }

        Action overLimit = () => WallPathBuilder.ValidateWallIds(tooMany);

        empty.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.InvalidArguments);
        nonPositive.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.InvalidArguments);
        overLimit.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.InvalidArguments);
    }
}
