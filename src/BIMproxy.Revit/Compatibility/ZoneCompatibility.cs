// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Mechanical;
#if REVIT2026_OR_GREATER
using System.Linq;
using Autodesk.Revit.DB.Analysis;
#endif

namespace BIMproxy.Revit.Compatibility;

/// <summary>
/// HVAC zones. Revit 2024 and 2025 make them with <c>Creation.Document.NewZone</c> and edit their <c>SpaceSet</c>; Revit 2026 deprecates
/// that API (2027 removes it) for space-based system zones (<c>GenericZone</c> with a <c>SystemZoneElementType</c>).
/// </summary>
internal static class ZoneCompatibility
{
    /// <summary>Gets whether zone types are chosen by the caller (Revit 2026 and later).</summary>
    public static bool HasZoneTypes =>
#if REVIT2026_OR_GREATER
        true;
#else
        false;
#endif

    /// <summary>Gets the zone types a zone can be made of, ordered by id (empty before Revit 2026).</summary>
    public static List<ElementType> ZoneTypes(Document document)
    {
#if REVIT2026_OR_GREATER
        using var collector = new FilteredElementCollector(document);
        return collector.OfClass(typeof(SystemZoneElementType)).Cast<SystemZoneElementType>()
            .Where(t => t.GeometricDefinition == ZoneGeometricDefinition.Spaces)
            .OrderBy(t => RevitElements.ToInt64(t.Id))
            .Cast<ElementType>()
            .ToList();
#else
        _ = document;
        return [];
#endif
    }

    /// <summary>
    /// Makes a space-based zone type when the model has none (Revit 2026 and later; earlier zones have no type). Returns whether one was
    /// made.
    /// </summary>
    public static bool EnsureZoneType(Document document, string name)
    {
#if REVIT2026_OR_GREATER
        if (ZoneTypes(document).Count > 0)
        {
            return false;
        }

        _ = SystemZoneElementType.CreateSpaceBased(document, name);
        return true;
#else
        _ = document;
        _ = name;
        return false;
#endif
    }

    /// <summary>Gets whether an element is an HVAC zone whose spaces can be edited.</summary>
    public static bool IsZone(Element element)
    {
#if REVIT2026_OR_GREATER
        return element is GenericZone zone
            && element.Document.GetElement(zone.GetTypeId()) is SystemZoneElementType { GeometricDefinition: ZoneGeometricDefinition.Spaces };
#else
        return element is Zone;
#endif
    }

    /// <summary>Gets the ids of the spaces of a zone.</summary>
    public static HashSet<long> SpaceIds(Element zone)
    {
        var ids = new HashSet<long>();
#if REVIT2026_OR_GREATER
        foreach (ElementId id in ((GenericZone)zone).GetSpaceIds())
        {
            _ = ids.Add(RevitElements.ToInt64(id));
        }
#else
        foreach (Space space in ((Zone)zone).Spaces)
        {
            _ = ids.Add(RevitElements.ToInt64(space.Id));
        }
#endif
        return ids;
    }

    /// <summary>Gets the zone a space belongs to before Revit 2026, or null.</summary>
    public static Element? ZoneOf(Space space)
    {
#if REVIT2026_OR_GREATER
        _ = space;
        return null;
#else
        return space.Zone;
#endif
    }

    /// <summary>Gets whether a zone is the default zone of its level, which holds the spaces of no other zone.</summary>
    public static bool IsDefaultZone(Element zone)
    {
#if REVIT2026_OR_GREATER
        _ = zone;
        return false;
#else
        return zone is Zone { IsDefaultZone: true };
#endif
    }

    /// <summary>Creates a zone on a level, with the given spaces.</summary>
    public static Element Create(Document document, Level level, ElementId phaseId, string? name, ElementType? type, IReadOnlyList<Space> spaces)
    {
#if REVIT2026_OR_GREATER
        _ = phaseId;
        var ids = new HashSet<ElementId>(spaces.Select(s => s.Id));
        return GenericZone.CreateSpaceBased(document, type!.Id, name ?? "Zone", SystemZoneData.Create(), level.Id, ids);
#else
        _ = type;
        Zone zone = document.Create.NewZone(level, (Phase)document.GetElement(phaseId));
        if (name is not null)
        {
            zone.Name = name;
        }

        if (spaces.Count > 0)
        {
            _ = zone.AddSpaces(ToSet(spaces));
        }

        return zone;
#endif
    }

    /// <summary>Adds spaces to a zone.</summary>
    public static void AddSpaces(Element zone, IReadOnlyList<Space> spaces)
    {
#if REVIT2026_OR_GREATER
        ((GenericZone)zone).AddSpaces(new HashSet<ElementId>(spaces.Select(s => s.Id)));
#else
        _ = ((Zone)zone).AddSpaces(ToSet(spaces));
#endif
    }

    /// <summary>Removes spaces from a zone.</summary>
    public static void RemoveSpaces(Element zone, IReadOnlyList<Space> spaces)
    {
#if REVIT2026_OR_GREATER
        ((GenericZone)zone).RemoveSpaces(new HashSet<ElementId>(spaces.Select(s => s.Id)));
#else
        _ = ((Zone)zone).RemoveSpaces(ToSet(spaces));
#endif
    }

#if !REVIT2026_OR_GREATER
    private static SpaceSet ToSet(IReadOnlyList<Space> spaces)
    {
        var set = new SpaceSet();
        foreach (Space space in spaces)
        {
            _ = set.Insert(space);
        }

        return set;
    }
#endif
}
