// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using BIMproxy.Core.Naming;

namespace BIMproxy.Core.Query;

/// <summary>One allowed Revit element class exposed by <c>query_elements</c>.</summary>
public sealed record ElementClassDefinition(string Name, bool IsElementTypeClass);

/// <summary>Pure allow-list of Revit element class names accepted by <c>query_elements.classes</c>.</summary>
public static class AllowedElementClasses
{
    private static readonly IReadOnlyDictionary<string, string> EmptyLabels =
        new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>Gets every allowed element class definition in canonical order.</summary>
    public static IReadOnlyList<ElementClassDefinition> All { get; } =
    [
        // Building / architectural instances
        new("Wall", IsElementTypeClass: false),
        new("Floor", IsElementTypeClass: false),
        new("RoofBase", IsElementTypeClass: false),
        new("Ceiling", IsElementTypeClass: false),
        new("FamilyInstance", IsElementTypeClass: false),
        new("Stairs", IsElementTypeClass: false),
        new("Railing", IsElementTypeClass: false),
        new("Mullion", IsElementTypeClass: false),
        new("Panel", IsElementTypeClass: false),

        // Spatial elements
        new("Room", IsElementTypeClass: false),
        new("Space", IsElementTypeClass: false),
        new("Area", IsElementTypeClass: false),

        // Datums and views
        new("Level", IsElementTypeClass: false),
        new("Grid", IsElementTypeClass: false),
        new("View", IsElementTypeClass: false),
        new("ViewSheet", IsElementTypeClass: false),

        // MEP elements
        new("MEPCurve", IsElementTypeClass: false),
        new("Duct", IsElementTypeClass: false),
        new("Pipe", IsElementTypeClass: false),
        new("CableTray", IsElementTypeClass: false),
        new("Conduit", IsElementTypeClass: false),

        // Annotations, curves, links, groups
        new("Group", IsElementTypeClass: false),
        new("TextNote", IsElementTypeClass: false),
        new("IndependentTag", IsElementTypeClass: false),
        new("Dimension", IsElementTypeClass: false),
        new("CurveElement", IsElementTypeClass: false),
        new("ModelCurve", IsElementTypeClass: false),
        new("DetailCurve", IsElementTypeClass: false),
        new("RevitLinkInstance", IsElementTypeClass: false),
        new("ImportInstance", IsElementTypeClass: false),
        new("DirectShape", IsElementTypeClass: false),

        // Element types (require includeTypes: true)
        new("ElementType", IsElementTypeClass: true),
        new("FamilySymbol", IsElementTypeClass: true),
        new("WallType", IsElementTypeClass: true),
        new("FloorType", IsElementTypeClass: true),
    ];

    private static readonly NameResolver<ElementClassDefinition> Resolver = new(
        All.Select(def => new NameEntry<ElementClassDefinition>(def, def.Name, EmptyLabels)));

    /// <summary>Resolves a class name against the allow-list.</summary>
    public static NameResolution<ElementClassDefinition> Resolve(string? input) => Resolver.Resolve(input);

    /// <summary>Resolves a class name or throws a structured <c>invalid_arguments</c> error with closest suggestions.</summary>
    public static ElementClassDefinition ResolveOrThrow(string input)
    {
        NameEntry<ElementClassDefinition> entry = NameResolutionErrors.UnwrapOrThrow(
            Resolver.Resolve(input),
            input,
            "element class",
            discoveryHint: "Use one of the allowed class names listed in 'details.suggestions' or in the 'query_elements' input schema.");
        return entry.Key;
    }
}
