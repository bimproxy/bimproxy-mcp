// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using BIMproxy.Contracts.Model;
using BIMproxy.Core.Geometry;

namespace BIMproxy.Core.Tests.Geometry;

public sealed class CoordinateFrameTransformTests
{
    [Fact]
    public void Internal_frame_is_identity_with_project_north_units()
    {
        CoordinateFrameTransform frame = CoordinateFrameTransform.Identity;

        frame.Frame.Should().Be(CoordinateFrames.Internal);
        frame.Units.Should().Be(GeometryUnits.MetresProjectNorth);
        frame.TransformPoint(new Point3D(1.23456, -2.5, 3.0)).Should().Be(new Point3D(1.2346, -2.5, 3.0));
        frame.TransformRotationDegrees(Math.PI / 2.0).Should().Be(90.0);
    }

    [Fact]
    public void Project_frame_translates_by_negative_project_base_point_and_preserves_project_north()
    {
        CoordinateFrameTransform frame = CoordinateFrameTransform.ForProjectBasePoint(new Point3D(5.0, -3.0, 10.0));

        frame.Frame.Should().Be(CoordinateFrames.Project);
        frame.Units.Should().Be(GeometryUnits.MetresProjectNorth);

        // Project Base Point itself maps to (0, 0, 0).
        frame.TransformPoint(new Point3D(5.0, -3.0, 10.0)).Should().Be(new Point3D(0, 0, 0));

        // Wall endpoints at internal (0, 0, 0.25) and (6, 0, 3.25) shift by (-5, +3, -10).
        frame.TransformPoint(new Point3D(0.0, 0.0, 0.25)).Should().Be(new Point3D(-5.0, 3.0, -9.75));
        frame.TransformPoint(new Point3D(6.0, 0.0, 3.25)).Should().Be(new Point3D(1.0, 3.0, -6.75));

        // Bounding box shifts uniformly by -projectBasePoint.
        BoundingBox3D box = frame.TransformBoundingBox(new Point3D(0.0, -0.1, 0.25), new Point3D(6.0, 0.1, 3.25));
        box.Min.Should().Be(new Point3D(-5.0, 2.9, -9.75));
        box.Max.Should().Be(new Point3D(1.0, 3.1, -6.75));

        // Pure translation does not change rotations.
        frame.TransformRotationDegrees(Math.PI / 4.0).Should().Be(45.0);
    }

    [Fact]
    public void Shared_frame_applies_offset_and_rotation_to_points_boxes_and_rotations()
    {
        // Shared frame rotated +30 deg CCW around +Z, with internal origin at (100, 200, 5) m.
        double angle = Math.PI / 6.0;
        CoordinateFrameTransform frame = CoordinateFrameTransform.ForShared(new Point3D(100.0, 200.0, 5.0), angle);

        frame.Frame.Should().Be(CoordinateFrames.Shared);
        frame.Units.Should().Be(GeometryUnits.MetresTrueNorth);

        // Internal origin maps to (100, 200, 5).
        frame.TransformPoint(new Point3D(0, 0, 0)).Should().Be(new Point3D(100.0, 200.0, 5.0));

        // Point (10, 0, 2) rotates to (10*cos30, 10*sin30, 2) + (100, 200, 5) = (108.6603, 205, 7).
        frame.TransformPoint(new Point3D(10.0, 0.0, 2.0)).Should().Be(new Point3D(108.6603, 205.0, 7.0));

        // Point (0, 10, 0) rotates to (-10*sin30, 10*cos30, 0) + (100, 200, 5) = (95, 208.6603, 5).
        frame.TransformPoint(new Point3D(0.0, 10.0, 0.0)).Should().Be(new Point3D(95.0, 208.6603, 5.0));

        // Rotation in internal space (15 deg) shifts by +30 deg to 45 deg relative to True North.
        frame.TransformRotationDegrees(Math.PI / 12.0).Should().Be(45.0);

        // Rotation wrapping across 360 deg normalizes into [0, 360).
        frame.TransformRotationDegrees(350.0 * Math.PI / 180.0).Should().Be(20.0);
    }

    [Fact]
    public void Bounding_box_under_90_and_45_degree_rotation_uses_all_8_corners()
    {
        // 90 deg CCW rotation maps [0..2, 0..1, 0..3] -> [-1..0, 0..2, 0..3].
        CoordinateFrameTransform rot90 = CoordinateFrameTransform.ForShared(new Point3D(0, 0, 0), Math.PI / 2.0);
        BoundingBox3D box90 = rot90.TransformBoundingBox(new Point3D(0, 0, 0), new Point3D(2, 1, 3));
        box90.Min.Should().Be(new Point3D(-1.0, 0.0, 0.0));
        box90.Max.Should().Be(new Point3D(0.0, 2.0, 3.0));

        // 45 deg CCW rotation of unit square [0..1, 0..1, 0..1] has x in [-sqrt(2)/2, sqrt(2)/2] and y in [0, sqrt(2)].
        CoordinateFrameTransform rot45 = CoordinateFrameTransform.ForShared(new Point3D(0, 0, 0), Math.PI / 4.0);
        BoundingBox3D box45 = rot45.TransformBoundingBox(new Point3D(0, 0, 0), new Point3D(1, 1, 1));
        double halfDiag = Math.Round(Math.Sqrt(2.0) / 2.0, 4, MidpointRounding.AwayFromZero);
        double diag = Math.Round(Math.Sqrt(2.0), 4, MidpointRounding.AwayFromZero);
        box45.Min.Should().Be(new Point3D(-halfDiag, 0.0, 0.0));
        box45.Max.Should().Be(new Point3D(halfDiag, diag, 1.0));
    }

    [Theory]
    [InlineData(0.0, 0.0)]
    [InlineData(360.0, 0.0)]
    [InlineData(-90.0, 270.0)]
    [InlineData(450.0, 90.0)]
    [InlineData(359.99999, 0.0)]
    public void Normalize_degrees_wraps_into_half_open_0_to_360(double input, double expected)
    {
        CoordinateFrameTransform.NormalizeDegrees(input).Should().Be(expected);
    }

    [Fact]
    public void Normalize_degrees_clears_negative_zero()
    {
        double result = CoordinateFrameTransform.NormalizeDegrees(-0.0);
        result.Should().Be(0.0);
        BitConverter.DoubleToInt64Bits(result).Should().Be(0L);
    }

    [Fact]
    public void Is_finite_rejects_nan_and_infinity()
    {
        CoordinateFrameTransform.IsFinite(new Point3D(1, 2, 3)).Should().BeTrue();
        CoordinateFrameTransform.IsFinite(new Point3D(double.NaN, 0, 0)).Should().BeFalse();
        CoordinateFrameTransform.IsFinite(new Point3D(0, double.PositiveInfinity, 0)).Should().BeFalse();
        CoordinateFrameTransform.IsFinite(new Point3D(0, 0, double.NegativeInfinity)).Should().BeFalse();
    }
}
