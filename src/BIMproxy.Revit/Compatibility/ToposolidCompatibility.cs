// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using Autodesk.Revit.DB;

namespace BIMproxy.Revit.Compatibility;

/// <summary>Toposolid members that differ between Revit years.</summary>
internal static class ToposolidCompatibility
{
    /// <summary>Gets the instance parameter that holds the height offset of a sub-division (misspelled in Revit 2024).</summary>
    public static BuiltInParameter SubDivideHeightParameter =>
#if REVIT2025_OR_GREATER
        BuiltInParameter.TOPOSOLID_SUBDIVIDE_HEIGHT;
#else
        BuiltInParameter.TOPOSOLID_SUBDIVIDE_HEIGNT;
#endif

    /// <summary>
    /// Creates a sub-division of <paramref name="host"/> of the given type. Revit 2026 takes the type; 2024 and 2025 create it
    /// with the default type, which is then changed.
    /// </summary>
    public static Toposolid CreateSubDivision(Toposolid host, Document document, ElementId typeId, IList<CurveLoop> profiles)
    {
#if REVIT2026_OR_GREATER
        return host.CreateSubDivision(document, typeId, profiles);
#else
        Toposolid created = host.CreateSubDivision(document, profiles);
        if (created.GetTypeId() != typeId)
        {
            _ = created.ChangeTypeId(typeId);
        }

        return (Toposolid)document.GetElement(created.Id);
#endif
    }

    /// <summary>Gets whether a toposolid can be excavated by an element (a floor, a foundation). Revit 2024 has no excavation.</summary>
    public static bool CanBeExcavatedBy(Toposolid toposolid, ElementId cutter) =>
#if REVIT2025_OR_GREATER
        toposolid.CanBeExcavatedBy(cutter);
#else
        false;
#endif

    /// <summary>Excavates a toposolid by an element.</summary>
    public static void ExcavateBy(Toposolid toposolid, ElementId cutter)
    {
#if REVIT2025_OR_GREATER
        toposolid.ExcavateBy(cutter);
#else
        throw new System.NotSupportedException("Toposolid excavation needs Revit 2025 or later.");
#endif
    }

    /// <summary>Removes the excavation of a toposolid by an element.</summary>
    public static void RemoveExcavationBy(Toposolid toposolid, ElementId cutter)
    {
#if REVIT2025_OR_GREATER
        toposolid.RemoveExcavationBy(cutter);
#else
        throw new System.NotSupportedException("Toposolid excavation needs Revit 2025 or later.");
#endif
    }
}
