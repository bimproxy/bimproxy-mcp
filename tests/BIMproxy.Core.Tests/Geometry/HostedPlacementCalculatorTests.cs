// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using BIMproxy.Contracts.Responses;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Geometry;

namespace BIMproxy.Core.Tests.Geometry;

public sealed class HostedPlacementCalculatorTests
{
    [Fact]
    public void ValidatePoint2D_accepts_valid_point_and_rejects_malformed_or_out_of_range()
    {
        (double x, double y) = HostedPlacementCalculator.ValidatePoint2D([4.5, -1.25]);
        x.Should().Be(4.5);
        y.Should().Be(-1.25);

        Action nullPoint = () => HostedPlacementCalculator.ValidatePoint2D(null);
        Action wrongDim = () => HostedPlacementCalculator.ValidatePoint2D([1.0, 2.0, 3.0]);
        Action nanPoint = () => HostedPlacementCalculator.ValidatePoint2D([double.NaN, 0.0]);
        Action infPoint = () => HostedPlacementCalculator.ValidatePoint2D([0.0, double.NegativeInfinity]);
        Action hugePoint = () => HostedPlacementCalculator.ValidatePoint2D([9500.0, 0.0]);

        nullPoint.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.InvalidArguments);
        wrongDim.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.InvalidArguments);
        nanPoint.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.InvalidArguments);
        infPoint.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.InvalidArguments);
        hugePoint.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.InvalidArguments);
    }

    [Fact]
    public void ValidateDistanceAlongWall_accepts_fitting_opening_and_rejects_out_of_bounds_with_dimensions()
    {
        HostedPlacementCalculator.ValidateDistanceAlongWall(4.0, wallLengthMetres: 20.0, typeWidthMetres: 0.915)
            .Should().Be(4.0);

        // Unknown type width still allows positions inside [0, L] and refuses positions outside.
        HostedPlacementCalculator.ValidateDistanceAlongWall(2.5, wallLengthMetres: 5.0, typeWidthMetres: null)
            .Should().Be(2.5);
        Action outsideUnknownWidth = () => HostedPlacementCalculator.ValidateDistanceAlongWall(5.5, 5.0, null);
        outsideUnknownWidth.Should().Throw<BimproxyException>().Which.Message.Should().Contain("5");

        // Opening wider than or equal to the wall length: message must include wall length and type width.
        Action widerThanWall = () => HostedPlacementCalculator.ValidateDistanceAlongWall(0.3, wallLengthMetres: 0.6, typeWidthMetres: 0.915);
        BimproxyException widerEx = widerThanWall.Should().Throw<BimproxyException>().Which;
        widerEx.Code.Should().Be(ErrorCodes.InvalidArguments);
        widerEx.Message.Should().Contain("0.915").And.Contain("0.6");
        widerEx.Details!["wallLengthMetres"].Value.Should().Be("0.6");
        widerEx.Details["typeWidthMetres"].Value.Should().Be("0.915");

        // Opening extends past wall start (0.2 < 0.915 / 2 = 0.4575).
        Action tooCloseToStart = () => HostedPlacementCalculator.ValidateDistanceAlongWall(0.2, wallLengthMetres: 20.0, typeWidthMetres: 0.915);
        BimproxyException startEx = tooCloseToStart.Should().Throw<BimproxyException>().Which;
        startEx.Code.Should().Be(ErrorCodes.InvalidArguments);
        startEx.Message.Should().Contain("0.915").And.Contain("20");
        startEx.Details!["wallLengthMetres"].Value.Should().Be("20");
        startEx.Details["typeWidthMetres"].Value.Should().Be("0.915");

        // Opening extends past wall end (19.8 > 20 - 0.4575).
        Action tooCloseToEnd = () => HostedPlacementCalculator.ValidateDistanceAlongWall(19.8, wallLengthMetres: 20.0, typeWidthMetres: 0.915);
        BimproxyException endEx = tooCloseToEnd.Should().Throw<BimproxyException>().Which;
        endEx.Code.Should().Be(ErrorCodes.InvalidArguments);
        endEx.Message.Should().Contain("0.915").And.Contain("20");

        // Negative and non-finite distances are rejected.
        Action negative = () => HostedPlacementCalculator.ValidateDistanceAlongWall(-1.0, 20.0, 0.915);
        Action nan = () => HostedPlacementCalculator.ValidateDistanceAlongWall(double.NaN, 20.0, 0.915);
        negative.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.InvalidArguments);
        nan.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.InvalidArguments);
    }

    [Fact]
    public void ProjectPointOntoLine2D_projects_on_straight_and_diagonal_walls_and_enforces_tolerance_and_fit()
    {
        // Point slightly offset (0.15 m, e.g. on wall face) from a horizontal wall (0,0) -> (20,0).
        HostedWallProjection proj = HostedPlacementCalculator.ProjectPointOntoLine2D(
            pointX: 4.0,
            pointY: 0.15,
            startX: 0.0,
            startY: 0.0,
            endX: 20.0,
            endY: 0.0,
            maxPerpendicularDistanceMetres: 0.5,
            typeWidthMetres: 0.915);
        proj.DistanceAlongWallMetres.Should().BeApproximately(4.0, 1e-9);
        proj.ProjectedX.Should().BeApproximately(4.0, 1e-9);
        proj.ProjectedY.Should().BeApproximately(0.0, 1e-9);
        proj.PerpendicularDistanceMetres.Should().BeApproximately(0.15, 1e-9);

        // Diagonal wall (3-4-5 triangle, length 5 m): midpoint (1.5, 2.0) projects to 2.5 m.
        HostedWallProjection diag = HostedPlacementCalculator.ProjectPointOntoLine2D(
            pointX: 1.5,
            pointY: 2.0,
            startX: 0.0,
            startY: 0.0,
            endX: 3.0,
            endY: 4.0,
            maxPerpendicularDistanceMetres: 0.5,
            typeWidthMetres: 0.9);
        diag.DistanceAlongWallMetres.Should().BeApproximately(2.5, 1e-9);
        diag.PerpendicularDistanceMetres.Should().BeApproximately(0.0, 1e-9);

        // Point too far perpendicular from wall.
        Action tooFar = () => HostedPlacementCalculator.ProjectPointOntoLine2D(
            4.0, 3.0, 0.0, 0.0, 20.0, 0.0, 0.5, 0.915);
        tooFar.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.InvalidArguments);

        // Point along the line but past the wall end -> fails fit check with wall length and type width.
        Action pastEnd = () => HostedPlacementCalculator.ProjectPointOntoLine2D(
            21.0, 0.0, 0.0, 0.0, 20.0, 0.0, 0.5, 0.915);
        BimproxyException pastEx = pastEnd.Should().Throw<BimproxyException>().Which;
        pastEx.Code.Should().Be(ErrorCodes.InvalidArguments);
        pastEx.Message.Should().Contain("0.915").And.Contain("20");
    }

    [Fact]
    public void ComputeMaxPointProjectionDistance_respects_floor_and_wall_width()
    {
        HostedPlacementCalculator.ComputeMaxPointProjectionDistance(0.2).Should().Be(0.5);
        HostedPlacementCalculator.ComputeMaxPointProjectionDistance(0.4).Should().BeApproximately(0.65, 1e-9);
        HostedPlacementCalculator.ComputeMaxPointProjectionDistance(double.NaN).Should().Be(0.5);
        HostedPlacementCalculator.ComputeMaxPointProjectionDistance(-1.0).Should().Be(0.5);
    }

    [Fact]
    public void ValidateSillHeight_and_default_vertical_fit_enforce_wall_height_bounds()
    {
        HostedPlacementCalculator.ValidateSillHeight(1.0, wallBaseOffsetMetres: 0.0, wallHeightMetres: 3.2, typeHeightMetres: 1.2, wallLengthMetres: 20.0, typeWidthMetres: 1.2)
            .Should().Be(1.0);

        // Negative base offset allows negative sill within wall span.
        HostedPlacementCalculator.ValidateSillHeight(-0.2, wallBaseOffsetMetres: -0.5, wallHeightMetres: 3.0, typeHeightMetres: 1.0, wallLengthMetres: 10.0, typeWidthMetres: 1.0)
            .Should().Be(-0.2);

        // Sill below wall base.
        Action belowBase = () => HostedPlacementCalculator.ValidateSillHeight(-0.5, 0.0, 3.2, 1.2, 20.0, 1.2);
        belowBase.Should().Throw<BimproxyException>().Which.Message.Should().Contain("20").And.Contain("1.2");

        // Sill + opening height exceeds wall top (2.5 + 1.2 = 3.7 > 3.2).
        Action exceedsTop = () => HostedPlacementCalculator.ValidateSillHeight(2.5, 0.0, 3.2, 1.2, 20.0, 0.9);
        BimproxyException topEx = exceedsTop.Should().Throw<BimproxyException>().Which;
        topEx.Code.Should().Be(ErrorCodes.InvalidArguments);
        topEx.Message.Should().Contain("20").And.Contain("0.9");

        // Non-finite sill height.
        Action nanSill = () => HostedPlacementCalculator.ValidateSillHeight(double.NaN, 0.0, 3.2, 1.2, 20.0, 0.9);
        nanSill.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.InvalidArguments);

        // Default sill vertical fit: 2.134 m door does not fit in a 1.5 m dwarf wall.
        Action tallDoor = () => HostedPlacementCalculator.ValidateVerticalFitForDefaultSill(1.5, 2.134, 10.0, 0.915);
        BimproxyException tallEx = tallDoor.Should().Throw<BimproxyException>().Which;
        tallEx.Code.Should().Be(ErrorCodes.InvalidArguments);
        tallEx.Message.Should().Contain("10").And.Contain("0.915");
    }
}
