// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using Autodesk.Revit.DB;
using BIMproxy.Core.Geometry;
using BIMproxy.Revit.Geometry;

namespace BIMproxy.Revit.Commands.Walls;

/// <summary>Reads the location curve of a wall as Revit holds it, in project metres (not rounded).</summary>
internal static class WallCurveReader
{
    /// <summary>Gets the location arc of an arc wall, or null for any other wall.</summary>
    public static Arc2D? ReadArc(Wall wall, ResolvedCoordinateFrame frame)
    {
        if (wall.Location is not LocationCurve { Curve: Arc { IsBound: true } arc })
        {
            return null;
        }

        XYZ center = frame.InternalToFrame.OfPoint(arc.Center);
        XYZ start = frame.InternalToFrame.OfPoint(arc.GetEndPoint(0));
        XYZ mid = frame.InternalToFrame.OfPoint(arc.Evaluate(0.5, true));
        XYZ end = frame.InternalToFrame.OfPoint(arc.GetEndPoint(1));

        double startAngle = Math.Atan2(start.Y - center.Y, start.X - center.X) * 180.0 / Math.PI;
        double sweep = arc.Length / arc.Radius * 180.0 / Math.PI;

        // The direction of travel follows the orientation of start, middle, end (the arc's own normal is not relied on).
        bool counterclockwise = (((mid.X - start.X) * (end.Y - mid.Y)) - ((mid.Y - start.Y) * (end.X - mid.X))) > 0.0;
        return new Arc2D(
            RevitUnits.ToMetres(center.X),
            RevitUnits.ToMetres(center.Y),
            RevitUnits.ToMetres(arc.Radius),
            ArcMath.NormalizeDegrees(startAngle),
            counterclockwise ? sweep : -sweep);
    }

    /// <summary>Gets the direction of travel of the wall at its start or its end in the project plan, or null when it has none.</summary>
    public static (double X, double Y)? ReadTangent(Wall wall, ResolvedCoordinateFrame frame, bool atEnd)
    {
        if (ReadArc(wall, frame) is { } arc)
        {
            return atEnd ? arc.EndTangent : arc.StartTangent;
        }

        if (wall.Location is LocationCurve { Curve: Line { IsBound: true } line })
        {
            XYZ direction = frame.InternalToFrame.OfVector(line.Direction);
            return (direction.X, direction.Y);
        }

        return null;
    }
}
