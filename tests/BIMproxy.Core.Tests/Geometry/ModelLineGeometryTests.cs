// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using BIMproxy.Contracts.Model;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Geometry;

namespace BIMproxy.Core.Tests.Geometry;

/// <summary>Model lines: the points and the one plane they share.</summary>
public sealed class ModelLineGeometryTests
{
    private const double Min = 0.001;

    [Fact]
    public void Points_without_z_lie_in_the_horizontal_plane()
    {
        ModelLinePlan plan = ModelLineGeometry.Plan([[0, 0], [4, 0], [4, 3]], closed: false, Min);

        plan.Points.Should().HaveCount(3);
        plan.Points[2].Should().Be(new Point3D(4, 3, 0));
        Math.Abs(plan.Normal.Z).Should().BeApproximately(1, 1e-9);
    }

    [Fact]
    public void A_tilted_polygon_gets_the_normal_of_its_plane_and_stays_on_it()
    {
        ModelLinePlan plan = ModelLineGeometry.Plan([[0, 0, 0], [4, 0, 0], [4, 0, 3], [0, 0, 3]], closed: true, Min);

        Math.Abs(plan.Normal.Y).Should().BeApproximately(1, 1e-9);
        plan.Points.Should().HaveCount(4);
    }

    [Fact]
    public void A_straight_horizontal_line_gets_a_horizontal_plane()
    {
        ModelLinePlan plan = ModelLineGeometry.Plan([[0, 0, 2], [4, 0, 2]], closed: false, Min);

        Math.Abs(plan.Normal.Z).Should().BeApproximately(1, 1e-9);
    }

    [Fact]
    public void A_sloped_line_gets_a_vertical_plane_that_holds_it()
    {
        ModelLinePlan plan = ModelLineGeometry.Plan([[0, 0, 0], [4, 0, 3]], closed: false, Min);

        plan.Normal.Z.Should().BeApproximately(0, 1e-9);
        Dot(plan.Normal, Sub(plan.Points[1], plan.Points[0])).Should().BeApproximately(0, 1e-9);
    }

    [Fact]
    public void A_vertical_line_gets_a_plane_that_holds_it()
    {
        ModelLinePlan plan = ModelLineGeometry.Plan([[1, 1, 0], [1, 1, 3]], closed: false, Min);

        Dot(plan.Normal, Sub(plan.Points[1], plan.Points[0])).Should().BeApproximately(0, 1e-9);
    }

    [Fact]
    public void Points_within_a_millimetre_of_the_plane_are_moved_onto_it()
    {
        ModelLinePlan plan = ModelLineGeometry.Plan([[0, 0, 0], [4, 0, 0], [4, 3, 0.0004], [0, 3, 0]], closed: true, Min);

        foreach (Point3D point in plan.Points)
        {
            Dot(Sub(point, plan.Origin), plan.Normal).Should().BeApproximately(0, 1e-12);
        }
    }

    [Fact]
    public void Points_that_are_not_coplanar_are_refused_with_the_index()
    {
        BimproxyException error = Refusal(() => ModelLineGeometry.Plan([[0, 0, 0], [4, 0, 0], [4, 3, 0], [0, 3, 1]], closed: true, Min));

        error.Message.Should().Contain("not in one plane");
    }

    [Fact]
    public void Bad_points_are_refused()
    {
        Refusal(() => ModelLineGeometry.Plan(null, closed: false, Min)).Message.Should().Contain("at least 2");
        Refusal(() => ModelLineGeometry.Plan([[0, 0], [1, 0]], closed: true, Min)).Message.Should().Contain("at least 3");
        Refusal(() => ModelLineGeometry.Plan([[0, 0], [1]], closed: false, Min)).Message.Should().Contain("[x, y] or [x, y, z]");
        Refusal(() => ModelLineGeometry.Plan([[0, 0], [1, 0, 0, 0]], closed: false, Min)).Message.Should().Contain("[x, y] or [x, y, z]");
        Refusal(() => ModelLineGeometry.Plan([[0, 0], [double.NaN, 0]], closed: false, Min)).Message.Should().Contain("finite");
        Refusal(() => ModelLineGeometry.Plan([[0, 0], [0.0001, 0]], closed: false, Min)).Message.Should().Contain("too close");
        Refusal(() => ModelLineGeometry.Plan([[0, 0], [1, 0], [1, 1], [0, 0]], closed: true, Min)).Message.Should().Contain("first point");
    }

    [Fact]
    public void Distance_to_a_line_is_perpendicular()
    {
        ModelLineGeometry.DistanceToLine(new Point3D(5, 2, 0), new Point3D(0, 0, 0), new Point3D(1, 0, 0)).Should().BeApproximately(2, 1e-12);
        ModelLineGeometry.DistanceToLine(new Point3D(5, 0, 0), new Point3D(0, 0, 0), new Point3D(1, 0, 0)).Should().BeApproximately(0, 1e-12);
        ModelLineGeometry.DistanceToLine(new Point3D(3, 4, 0), new Point3D(0, 0, 0), new Point3D(0, 0, 0)).Should().BeApproximately(5, 1e-12);
    }

    private static Point3D Sub(Point3D a, Point3D b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);

    private static double Dot(Point3D a, Point3D b) => (a.X * b.X) + (a.Y * b.Y) + (a.Z * b.Z);

    private static BimproxyException Refusal(Action action)
    {
        BimproxyException error = Assert.Throws<BimproxyException>(action);
        error.Code.Should().Be("invalid_arguments");
        error.Hint.Should().NotBeNullOrWhiteSpace();
        return error;
    }
}
