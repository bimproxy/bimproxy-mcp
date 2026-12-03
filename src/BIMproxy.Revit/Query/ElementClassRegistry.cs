// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using Autodesk.Revit.DB.Electrical;
using Autodesk.Revit.DB.Mechanical;
using Autodesk.Revit.DB.Plumbing;

namespace BIMproxy.Revit.Query;

/// <summary>Revit API type mapping for one allowed element class name.</summary>
/// <param name="Name">Canonical class name from <c>AllowedElementClasses</c>.</param>
/// <param name="QuickFilterType">Native Revit base type accepted by <see cref="ElementClassFilter"/> / <see cref="ElementMulticlassFilter"/>.</param>
/// <param name="TargetType">Exact Revit API type matched by the filter.</param>
/// <param name="RequiresRuntimeSubtypeCheck">
/// True when <see cref="TargetType"/> is an API-only subclass not supported directly by <see cref="ElementClassFilter"/>
/// (e.g. <see cref="Room"/>, <see cref="Space"/>, <see cref="Area"/>, <see cref="ModelCurve"/>, <see cref="DetailCurve"/>,
/// <see cref="Mullion"/>, <see cref="Panel"/>).
/// </param>
internal sealed record RevitElementClassMapping(
    string Name,
    Type QuickFilterType,
    Type TargetType,
    bool RequiresRuntimeSubtypeCheck);

/// <summary>
/// Maps pure allow-list class names from <c>BIMproxy.Core.Query.AllowedElementClasses</c> to Revit
/// <see cref="ElementClassFilter"/> types and optional runtime subtype checks.
/// </summary>
internal static class ElementClassRegistry
{
    private static readonly Dictionary<string, RevitElementClassMapping> ByName = BuildMap();

    /// <summary>Gets the Revit type mapping for a validated canonical class name.</summary>
    /// <param name="canonicalName">Canonical class name from <c>AllowedElementClasses</c>.</param>
    /// <returns>The Revit type mapping.</returns>
    public static RevitElementClassMapping Get(string canonicalName)
    {
        if (ByName.TryGetValue(canonicalName, out RevitElementClassMapping? mapping))
        {
            return mapping;
        }

        throw new InvalidOperationException($"Allowed element class '{canonicalName}' has no Revit type mapping.");
    }

    private static Dictionary<string, RevitElementClassMapping> BuildMap()
    {
        RevitElementClassMapping[] entries =
        [
            // Building / architectural instances
            Direct("Wall", typeof(Wall)),
            Direct("Floor", typeof(Floor)),
            Direct("RoofBase", typeof(RoofBase)),
            Direct("Ceiling", typeof(Ceiling)),
            Direct("FamilyInstance", typeof(FamilyInstance)),
            Direct("Stairs", typeof(Stairs)),
            Direct("Railing", typeof(Railing)),
            Subtype("Mullion", typeof(FamilyInstance), typeof(Mullion)),
            Subtype("Panel", typeof(FamilyInstance), typeof(Panel)),

            // Spatial elements (API-only subclasses of SpatialElement: ElementClassFilter rejects them directly)
            Subtype("Room", typeof(SpatialElement), typeof(Room)),
            Subtype("Space", typeof(SpatialElement), typeof(Space)),
            Subtype("Area", typeof(SpatialElement), typeof(Area)),

            // Datums and views
            Direct("Level", typeof(Level)),
            Direct("Grid", typeof(Grid)),
            Direct("View", typeof(View)),
            Direct("ViewSheet", typeof(ViewSheet)),

            // MEP elements
            Direct("MEPCurve", typeof(MEPCurve)),
            Direct("Duct", typeof(Duct)),
            Direct("Pipe", typeof(Pipe)),
            Direct("CableTray", typeof(CableTray)),
            Direct("Conduit", typeof(Conduit)),

            // Annotations, curves, links, groups
            Direct("Group", typeof(Group)),
            Direct("TextNote", typeof(TextNote)),
            Direct("IndependentTag", typeof(IndependentTag)),
            Direct("Dimension", typeof(Dimension)),
            Direct("CurveElement", typeof(CurveElement)),
            Subtype("ModelCurve", typeof(CurveElement), typeof(ModelCurve)),
            Subtype("DetailCurve", typeof(CurveElement), typeof(DetailCurve)),
            Direct("RevitLinkInstance", typeof(RevitLinkInstance)),
            Direct("ImportInstance", typeof(ImportInstance)),

            // Element types
            Direct("ElementType", typeof(ElementType)),
            Direct("FamilySymbol", typeof(FamilySymbol)),
            Direct("WallType", typeof(WallType)),
            Direct("FloorType", typeof(FloorType)),
        ];

        var map = new Dictionary<string, RevitElementClassMapping>(entries.Length, StringComparer.Ordinal);
        foreach (RevitElementClassMapping entry in entries)
        {
            map.Add(entry.Name, entry);
        }

        return map;
    }

    private static RevitElementClassMapping Direct(string name, Type type) =>
        new(name, type, type, RequiresRuntimeSubtypeCheck: false);

    private static RevitElementClassMapping Subtype(string name, Type quickFilterType, Type targetType) =>
        new(name, quickFilterType, targetType, RequiresRuntimeSubtypeCheck: true);
}
