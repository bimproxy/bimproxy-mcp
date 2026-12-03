// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using System.ComponentModel;

namespace BIMproxy.Contracts.Model;

/// <summary>Stable coordinate frame identifiers exposed by geometry tools (see docs/adr/0018-coordinate-frames.md).</summary>
public static class CoordinateFrames
{
    /// <summary>Project coordinate frame: origin at the Project Base Point, axes aligned with Project North. The BIMproxy default.</summary>
    public const string Project = "project";

    /// <summary>Internal coordinate frame: origin at Revit's Internal Origin, axes aligned with Project North.</summary>
    public const string Internal = "internal";

    /// <summary>Shared coordinate frame: origin at the active ProjectLocation / Survey coordinate origin, axes aligned with True North.</summary>
    public const string Shared = "shared";
}

/// <summary>Stable angular reference identifiers for rotations returned by geometry tools.</summary>
public static class AngleReferences
{
    /// <summary>Angles measured counterclockwise around +Z relative to the project +X axis (Project North along +Y).</summary>
    public const string ProjectNorth = "project_north";

    /// <summary>Angles measured counterclockwise around +Z relative to True East (+X), with True North along +Y.</summary>
    public const string TrueNorth = "true_north";
}

/// <summary>Stable curve kind identifiers for simplified curves.</summary>
public static class CurveKinds
{
    /// <summary>Straight line segment represented by 2 points.</summary>
    public const string Line = "line";

    /// <summary>Circular arc represented by center, radius, start, and end points.</summary>
    public const string Arc = "arc";

    /// <summary>Tessellated polyline representation (2 to 32 points) for non-line/non-arc curves.</summary>
    public const string Polyline = "polyline";
}

/// <summary>Stable element location kind identifiers.</summary>
public static class GeometryLocationKinds
{
    /// <summary>Point-based element placement (<c>LocationPoint</c>).</summary>
    public const string Point = "point";

    /// <summary>Curve-based element placement (<c>LocationCurve</c> or datum curve such as a grid line).</summary>
    public const string Curve = "curve";
}

/// <summary>Explicit units and angular reference for geometric values in a response.</summary>
/// <param name="Length">Length unit symbol (<c>m</c>).</param>
/// <param name="Angle">Angle unit symbol (<c>deg</c>).</param>
/// <param name="AngleReference">Reference direction for angles: <c>project_north</c> or <c>true_north</c>.</param>
[Description("Explicit length, angle, and angular reference units for geometric values.")]
public sealed record GeometryUnits(string Length, string Angle, string AngleReference)
{
    /// <summary>Metres and degrees referenced to Project North (used for <c>project</c> and <c>internal</c> frames).</summary>
    public static GeometryUnits MetresProjectNorth { get; } = new("m", "deg", AngleReferences.ProjectNorth);

    /// <summary>Metres and degrees referenced to True North (used for the <c>shared</c> frame).</summary>
    public static GeometryUnits MetresTrueNorth { get; } = new("m", "deg", AngleReferences.TrueNorth);
}

/// <summary>A 3D point in metres in the response coordinate frame.</summary>
/// <param name="X">X coordinate in metres.</param>
/// <param name="Y">Y coordinate in metres.</param>
/// <param name="Z">Z elevation in metres.</param>
[Description("3D point in metres in the response coordinate frame.")]
public sealed record Point3D(double X, double Y, double Z);

/// <summary>Axis-aligned 3D bounding box in metres in the response coordinate frame.</summary>
/// <param name="Min">Minimum corner (minimum X, Y, Z in the target coordinate frame).</param>
/// <param name="Max">Maximum corner (maximum X, Y, Z in the target coordinate frame).</param>
[Description("Axis-aligned 3D bounding box in metres in the response coordinate frame.")]
public sealed record BoundingBox3D(Point3D Min, Point3D Max);

/// <summary>Simplified geometric curve: line (2 points), circular arc (center/radius/start/end), or polyline (up to 32 points).</summary>
/// <param name="Kind">Curve kind: <c>line</c>, <c>arc</c>, or <c>polyline</c>.</param>
/// <param name="Points">Control/tessellated points in metres (2 points for <c>line</c>, 2 to 32 points for <c>polyline</c>; omitted for <c>arc</c>).</param>
/// <param name="Center">Center point in metres (<c>arc</c> only).</param>
/// <param name="Radius">Radius in metres (<c>arc</c> only).</param>
/// <param name="Start">Start point in metres (<c>arc</c> only).</param>
/// <param name="End">End point in metres (<c>arc</c> only; equals <paramref name="Start"/> for a full circle).</param>
[Description("Simplified curve: line (2 points), arc (center, radius, start, end), or polyline (up to 32 points).")]
public sealed record CurveSummary(
    string Kind,
    IReadOnlyList<Point3D>? Points = null,
    Point3D? Center = null,
    double? Radius = null,
    Point3D? Start = null,
    Point3D? End = null);

/// <summary>Placement location of an element: either a point (with optional rotation in degrees) or a simplified curve.</summary>
/// <param name="Kind">Location kind: <c>point</c> or <c>curve</c>.</param>
/// <param name="Point">Insertion point in metres (<c>point</c> only).</param>
/// <param name="Rotation">Rotation angle in degrees in [0, 360), counterclockwise around +Z, referenced to <c>project_north</c> or <c>true_north</c> (<c>point</c> only, omitted when Revit does not expose a rotation).</param>
/// <param name="Curve">Simplified location curve (<c>curve</c> only).</param>
[Description("Placement location of an element: point (with optional rotation in degrees) or curve.")]
public sealed record LocationSummary(
    string Kind,
    Point3D? Point = null,
    double? Rotation = null,
    CurveSummary? Curve = null);
