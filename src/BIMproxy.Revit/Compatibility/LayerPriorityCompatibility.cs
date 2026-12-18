// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using Autodesk.Revit.DB;

namespace BIMproxy.Revit.Compatibility;

/// <summary>
/// Layer priorities of a compound structure (<c>GetLayerPriority</c>, <c>SetLayerPriority</c>), from Revit 2026. Older
/// versions derive the priority from the function: there is nothing to read or restore.
/// </summary>
internal static class LayerPriorityCompatibility
{
    /// <summary>Gets the priority of a layer, or null when this Revit version has none.</summary>
    public static int? Get(CompoundStructure structure, int index) =>
#if REVIT2026_OR_GREATER
        structure.GetLayerPriority(index);
#else
        null;
#endif

    /// <summary>Sets the priority of a layer; does nothing before Revit 2026.</summary>
    public static void Set(CompoundStructure structure, int index, int priority)
    {
#if REVIT2026_OR_GREATER
        structure.SetLayerPriority(index, priority);
#endif
    }
}
