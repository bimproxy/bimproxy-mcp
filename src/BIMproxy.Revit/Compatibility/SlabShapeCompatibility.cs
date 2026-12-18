// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using Autodesk.Revit.DB;

namespace BIMproxy.Revit.Compatibility;

/// <summary>Slab shape editor members that were renamed in Revit 2025.</summary>
internal static class SlabShapeCompatibility
{
    /// <summary>Adds a point on the surface.</summary>
    public static SlabShapeVertex? AddPoint(SlabShapeEditor editor, XYZ point) =>
#if REVIT2025_OR_GREATER
        editor.AddPoint(point);
#else
        editor.DrawPoint(point);
#endif

    /// <summary>Adds a split line between two points.</summary>
    public static void AddSplitLine(SlabShapeEditor editor, SlabShapeVertex start, SlabShapeVertex end)
    {
#if REVIT2025_OR_GREATER
        _ = editor.AddSplitLine(start, end);
#else
        _ = editor.DrawSplitLine(start, end);
#endif
    }
}
