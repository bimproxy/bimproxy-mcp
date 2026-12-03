// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using BIMproxy.Contracts.Model;
using BIMproxy.Core.Units;

namespace BIMproxy.Core.Geometry;

/// <summary>
/// Pure 3D rigid/affine coordinate transform mapping points and directions from Revit's internal origin frame
/// (already scaled to metres) into a target coordinate frame (<c>internal</c>, <c>project</c>, or <c>shared</c>).
/// See docs/adr/0018-coordinate-frames.md.
/// </summary>
public sealed class CoordinateFrameTransform
{
    /// <summary>Number of decimal places for angles in degrees (0.0001°).</summary>
    public const int DegreeDecimals = 4;

    private const double RadiansToDegrees = 180.0 / Math.PI;

    /// <summary>Identity transform (Revit internal origin frame, metres, Project North).</summary>
    public static CoordinateFrameTransform Identity { get; } = new(
        CoordinateFrames.Internal,
        GeometryUnits.MetresProjectNorth,
        new Point3D(0, 0, 0),
        new Point3D(1, 0, 0),
        new Point3D(0, 1, 0),
        new Point3D(0, 0, 1));

    /// <summary>Initializes a new transform from its target frame, units, origin, and column basis vectors.</summary>
    /// <param name="frame">Target frame name (<c>internal</c>, <c>project</c>, or <c>shared</c>).</param>
    /// <param name="units">Units and angular reference of the target frame.</param>
    /// <param name="origin">Image of the internal origin (0, 0, 0) in the target frame, in metres.</param>
    /// <param name="basisX">Image of internal unit +X in the target frame.</param>
    /// <param name="basisY">Image of internal unit +Y in the target frame.</param>
    /// <param name="basisZ">Image of internal unit +Z in the target frame.</param>
    public CoordinateFrameTransform(
        string frame,
        GeometryUnits units,
        Point3D origin,
        Point3D basisX,
        Point3D basisY,
        Point3D basisZ)
    {
        Frame = frame ?? throw new ArgumentNullException(nameof(frame));
        Units = units ?? throw new ArgumentNullException(nameof(units));
        Origin = origin ?? throw new ArgumentNullException(nameof(origin));
        BasisX = basisX ?? throw new ArgumentNullException(nameof(basisX));
        BasisY = basisY ?? throw new ArgumentNullException(nameof(basisY));
        BasisZ = basisZ ?? throw new ArgumentNullException(nameof(basisZ));
    }

    /// <summary>Gets the target frame identifier.</summary>
    public string Frame { get; }

    /// <summary>Gets the explicit length, angle, and angular reference units for this frame.</summary>
    public GeometryUnits Units { get; }

    /// <summary>Gets the translation component (image of internal origin) in metres.</summary>
    public Point3D Origin { get; }

    /// <summary>Gets the X column basis vector.</summary>
    public Point3D BasisX { get; }

    /// <summary>Gets the Y column basis vector.</summary>
    public Point3D BasisY { get; }

    /// <summary>Gets the Z column basis vector.</summary>
    public Point3D BasisZ { get; }

    /// <summary>
    /// Creates the <c>project</c> frame transform from the Project Base Point's internal position (in metres).
    /// Project coordinates are translated by <c>-projectBasePoint</c> with Project North unchanged.
    /// </summary>
    /// <param name="projectBasePointMetres">Internal position of the Project Base Point, in metres.</param>
    /// <returns>Transform from internal metres to project metres.</returns>
    public static CoordinateFrameTransform ForProjectBasePoint(Point3D projectBasePointMetres)
    {
        if (projectBasePointMetres is null)
        {
            throw new ArgumentNullException(nameof(projectBasePointMetres));
        }

        return new CoordinateFrameTransform(
            CoordinateFrames.Project,
            GeometryUnits.MetresProjectNorth,
            new Point3D(-projectBasePointMetres.X, -projectBasePointMetres.Y, -projectBasePointMetres.Z),
            new Point3D(1, 0, 0),
            new Point3D(0, 1, 0),
            new Point3D(0, 0, 1));
    }

    /// <summary>
    /// Creates a <c>shared</c> frame transform from the shared coordinates of the internal origin (in metres)
    /// and a counterclockwise rotation around +Z (in radians) mapping internal axes onto shared True North axes.
    /// </summary>
    /// <param name="internalOriginInSharedMetres">Position of the internal origin in shared coordinates (EastWest, NorthSouth, Elevation) in metres.</param>
    /// <param name="ccwZRotationRadians">Counterclockwise rotation angle around +Z from shared +X to internal +X, in radians.</param>
    /// <returns>Transform from internal metres to shared metres.</returns>
    internal static CoordinateFrameTransform ForShared(Point3D internalOriginInSharedMetres, double ccwZRotationRadians)
    {
        if (internalOriginInSharedMetres is null)
        {
            throw new ArgumentNullException(nameof(internalOriginInSharedMetres));
        }

        double cos = Math.Cos(ccwZRotationRadians);
        double sin = Math.Sin(ccwZRotationRadians);
        return new CoordinateFrameTransform(
            CoordinateFrames.Shared,
            GeometryUnits.MetresTrueNorth,
            internalOriginInSharedMetres,
            new Point3D(cos, sin, 0),
            new Point3D(-sin, cos, 0),
            new Point3D(0, 0, 1));
    }

    /// <summary>Applies this transform to an internal-frame point (in metres), without rounding.</summary>
    /// <param name="point">Point in internal metres.</param>
    /// <returns>Transformed point in target frame metres.</returns>
    public Point3D TransformPointUnrounded(Point3D point)
    {
        if (point is null)
        {
            throw new ArgumentNullException(nameof(point));
        }

        double x = Origin.X + (point.X * BasisX.X) + (point.Y * BasisY.X) + (point.Z * BasisZ.X);
        double y = Origin.Y + (point.X * BasisX.Y) + (point.Y * BasisY.Y) + (point.Z * BasisZ.Y);
        double z = Origin.Z + (point.X * BasisX.Z) + (point.Y * BasisY.Z) + (point.Z * BasisZ.Z);
        return new Point3D(x, y, z);
    }

    /// <summary>Applies this transform to an internal-frame point (in metres) and rounds to <see cref="Quantities.LengthDecimals"/>.</summary>
    /// <param name="point">Point in internal metres.</param>
    /// <returns>Rounded point in target frame metres.</returns>
    public Point3D TransformPoint(Point3D point)
    {
        Point3D raw = TransformPointUnrounded(point);
        return RoundPoint(raw);
    }

    /// <summary>Applies the linear (rotation) part of this transform to a 3D direction vector.</summary>
    /// <param name="vector">Direction vector in internal space.</param>
    /// <returns>Transformed direction vector in the target frame.</returns>
    public Point3D TransformVector(Point3D vector)
    {
        if (vector is null)
        {
            throw new ArgumentNullException(nameof(vector));
        }

        double x = (vector.X * BasisX.X) + (vector.Y * BasisY.X) + (vector.Z * BasisZ.X);
        double y = (vector.X * BasisX.Y) + (vector.Y * BasisY.Y) + (vector.Z * BasisZ.Y);
        double z = (vector.X * BasisX.Z) + (vector.Y * BasisY.Z) + (vector.Z * BasisZ.Z);
        return new Point3D(x, y, z);
    }

    /// <summary>
    /// Computes the axis-aligned bounding box in the target frame by transforming all 8 corners of
    /// the axis-aligned box [<paramref name="min"/>, <paramref name="max"/>] (in internal metres).
    /// </summary>
    /// <param name="min">Minimum corner in internal metres.</param>
    /// <param name="max">Maximum corner in internal metres.</param>
    /// <returns>Axis-aligned bounding box in the target frame, rounded with <see cref="Quantities.RoundLength"/>.</returns>
    public BoundingBox3D TransformBoundingBox(Point3D min, Point3D max)
    {
        if (min is null)
        {
            throw new ArgumentNullException(nameof(min));
        }

        if (max is null)
        {
            throw new ArgumentNullException(nameof(max));
        }

        double minX = double.PositiveInfinity;
        double minY = double.PositiveInfinity;
        double minZ = double.PositiveInfinity;
        double maxX = double.NegativeInfinity;
        double maxY = double.NegativeInfinity;
        double maxZ = double.NegativeInfinity;

        double[] xs = [min.X, max.X];
        double[] ys = [min.Y, max.Y];
        double[] zs = [min.Z, max.Z];

        for (int ix = 0; ix < 2; ix++)
        {
            for (int iy = 0; iy < 2; iy++)
            {
                for (int iz = 0; iz < 2; iz++)
                {
                    Point3D corner = TransformPointUnrounded(new Point3D(xs[ix], ys[iy], zs[iz]));
                    if (corner.X < minX)
                    {
                        minX = corner.X;
                    }

                    if (corner.Y < minY)
                    {
                        minY = corner.Y;
                    }

                    if (corner.Z < minZ)
                    {
                        minZ = corner.Z;
                    }

                    if (corner.X > maxX)
                    {
                        maxX = corner.X;
                    }

                    if (corner.Y > maxY)
                    {
                        maxY = corner.Y;
                    }

                    if (corner.Z > maxZ)
                    {
                        maxZ = corner.Z;
                    }
                }
            }
        }

        return new BoundingBox3D(
            new Point3D(Quantities.RoundLength(minX), Quantities.RoundLength(minY), Quantities.RoundLength(minZ)),
            new Point3D(Quantities.RoundLength(maxX), Quantities.RoundLength(maxY), Quantities.RoundLength(maxZ)));
    }

    /// <summary>
    /// Converts a counterclockwise rotation around +Z in the internal frame (radians, e.g. <c>LocationPoint.Rotation</c>)
    /// into degrees in <c>[0, 360)</c> in the target frame.
    /// </summary>
    /// <param name="internalRotationRadians">Rotation angle in radians in the internal frame.</param>
    /// <returns>Normalized angle in degrees in <c>[0, 360)</c>, rounded to <see cref="DegreeDecimals"/> decimals.</returns>
    public double TransformRotationDegrees(double internalRotationRadians)
    {
        Point3D dirInternal = new(Math.Cos(internalRotationRadians), Math.Sin(internalRotationRadians), 0);
        Point3D dirFrame = TransformVector(dirInternal);
        double radians = Math.Atan2(dirFrame.Y, dirFrame.X);
        return NormalizeDegrees(radians * RadiansToDegrees);
    }

    /// <summary>Normalizes an angle in degrees into <c>[0, 360)</c> and rounds to <see cref="DegreeDecimals"/>.</summary>
    /// <param name="degrees">Angle in degrees.</param>
    /// <returns>Normalized rounded angle in <c>[0, 360)</c>.</returns>
    public static double NormalizeDegrees(double degrees)
    {
        double wrapped = degrees % 360.0;
        if (wrapped < 0)
        {
            wrapped += 360.0;
        }

        double rounded = Math.Round(wrapped, DegreeDecimals, MidpointRounding.AwayFromZero);
        if (rounded >= 360.0 || rounded == 0.0)
        {
            return 0.0;
        }

        return rounded;
    }

    /// <summary>Rounds all three coordinates of a point using <see cref="Quantities.RoundLength"/>.</summary>
    /// <param name="point">Point in metres.</param>
    /// <returns>Rounded point.</returns>
    public static Point3D RoundPoint(Point3D point)
    {
        if (point is null)
        {
            throw new ArgumentNullException(nameof(point));
        }

        return new Point3D(
            Quantities.RoundLength(point.X),
            Quantities.RoundLength(point.Y),
            Quantities.RoundLength(point.Z));
    }

    /// <summary>Returns true when all three coordinates are finite numbers (neither NaN nor Infinity).</summary>
    /// <param name="point">Point to test.</param>
    /// <returns>True when finite.</returns>
    public static bool IsFinite(Point3D point)
    {
        if (point is null)
        {
            return false;
        }

        return IsFinite(point.X) && IsFinite(point.Y) && IsFinite(point.Z);
    }

    /// <summary>Returns true when <paramref name="value"/> is neither NaN nor Infinity.</summary>
    /// <param name="value">Number to test.</param>
    /// <returns>True when finite.</returns>
    public static bool IsFinite(double value) => !double.IsNaN(value) && !double.IsInfinity(value);
}
