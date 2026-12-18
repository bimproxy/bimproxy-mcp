// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using System.Linq;
using Autodesk.Revit.DB;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.Compatibility;

namespace BIMproxy.Revit.Commands.Grids;

/// <summary>Captures and restores the extents and bubbles of a grid.</summary>
internal static class GridUndo
{
    /// <summary>Captures the bottom and the top of the 3D extents of a straight grid.</summary>
    internal static UndoOperation CaptureExtents(Grid grid)
    {
        Outline extents = grid.GetExtents();
        return new UndoOperation(
            RevitElements.ToInt64(grid.Id),
            grid.UniqueId,
            UndoOperationKind.RestoreGrid,
            ParameterKey: "extents",
            PointA: [extents.MinimumPoint.Z, extents.MaximumPoint.Z]);
    }

    /// <summary>Captures what the view shows of the grid: extent type and 2D curve of each end, and the bubbles.</summary>
    internal static UndoOperation CaptureView(Grid grid, View view)
    {
        DatumExtentType first = grid.GetDatumExtentTypeInView(DatumEnds.End0, view);
        DatumExtentType second = grid.GetDatumExtentTypeInView(DatumEnds.End1, view);
        string curve = "-";
        if (first == DatumExtentType.ViewSpecific || second == DatumExtentType.ViewSpecific)
        {
            Curve? line = grid.GetCurvesInView(DatumExtentType.ViewSpecific, view).FirstOrDefault();
            if (line is not null)
            {
                curve = string.Join(",", new[] { line.GetEndPoint(0), line.GetEndPoint(1) }.SelectMany(p => new[] { p.X, p.Y, p.Z }).Select(v => v.ToString("R", CultureInfo.InvariantCulture)));
            }
        }

        string state = string.Join(
            "|",
            RevitElements.ToInt64(view.Id).ToString(CultureInfo.InvariantCulture),
            (int)first,
            (int)second,
            curve,
            Bubble(grid, DatumEnds.End0, view),
            Bubble(grid, DatumEnds.End1, view));
        return new UndoOperation(RevitElements.ToInt64(grid.Id), grid.UniqueId, UndoOperationKind.RestoreGrid, ParameterKey: "view", StringValue: state);
    }

    /// <summary>Puts a captured state back.</summary>
    internal static void Apply(Document document, Element element, UndoOperation operation)
    {
        if (element is not Grid grid)
        {
            return;
        }

        if (operation.ParameterKey == "extents" && operation.PointA is { Length: 2 } z)
        {
            grid.SetVerticalExtents(z[0], z[1]);
            return;
        }

        string[] p = (operation.StringValue ?? string.Empty).Split('|');
        if (operation.ParameterKey != "view" || p.Length != 6 || document.GetElement(new ElementId(long.Parse(p[0], CultureInfo.InvariantCulture))) is not View view)
        {
            return;
        }

        var first = (DatumExtentType)int.Parse(p[1], CultureInfo.InvariantCulture);
        var second = (DatumExtentType)int.Parse(p[2], CultureInfo.InvariantCulture);
        grid.SetDatumExtentType(DatumEnds.End0, view, first);
        grid.SetDatumExtentType(DatumEnds.End1, view, second);
        if (p[3] != "-")
        {
            double[] v = [.. p[3].Split(',').Select(n => double.Parse(n, CultureInfo.InvariantCulture))];
            grid.SetCurveInView(DatumExtentType.ViewSpecific, view, Line.CreateBound(new XYZ(v[0], v[1], v[2]), new XYZ(v[3], v[4], v[5])));
        }

        SetBubble(grid, DatumEnds.End0, view, p[4] == "1");
        SetBubble(grid, DatumEnds.End1, view, p[5] == "1");
    }

    private static string Bubble(Grid grid, DatumEnds end, View view) => grid.IsBubbleVisibleInView(end, view) ? "1" : "0";

    private static void SetBubble(Grid grid, DatumEnds end, View view, bool visible)
    {
        if (grid.IsBubbleVisibleInView(end, view) == visible)
        {
            return;
        }

        if (visible)
        {
            grid.ShowBubbleInView(end, view);
        }
        else
        {
            grid.HideBubbleInView(end, view);
        }
    }
}
