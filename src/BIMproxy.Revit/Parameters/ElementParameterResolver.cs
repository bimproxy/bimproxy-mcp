// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Responses;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Naming;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Naming;

namespace BIMproxy.Revit.Parameters;

/// <summary>One parameter slot collected from an element or its type.</summary>
/// <param name="Parameter">Revit parameter instance.</param>
/// <param name="IsInstance">True when collected from the element instance; false when collected from the element type.</param>
/// <param name="CanonicalId">Stable unique identifier for resolver indexing (built-in id, shared GUID, or parameter id).</param>
/// <param name="BuiltIn">Built-in parameter enum value, or <see cref="BuiltInParameter.INVALID"/>.</param>
/// <param name="SharedGuid">Shared parameter GUID, or null.</param>
/// <param name="Name">Current display name of the parameter.</param>
internal sealed record ParameterSlot(
    Parameter Parameter,
    bool IsInstance,
    string CanonicalId,
    BuiltInParameter BuiltIn,
    Guid? SharedGuid,
    string Name);

/// <summary>The parameters of one element (and its type), collected once with the name index built over them.</summary>
internal sealed class ParameterScope
{
    /// <summary>Initializes a new instance.</summary>
    /// <param name="element">Element.</param>
    /// <param name="elementType">Optional type.</param>
    /// <param name="slots">Every parameter slot.</param>
    /// <param name="resolver">Name index over the slots.</param>
    public ParameterScope(Element element, ElementType? elementType, List<ParameterSlot> slots, NameResolver<List<ParameterSlot>> resolver)
    {
        Element = element;
        ElementType = elementType;
        Slots = slots;
        Resolver = resolver;
    }

    public Element Element { get; }

    public ElementType? ElementType { get; }

    public List<ParameterSlot> Slots { get; }

    public NameResolver<List<ParameterSlot>> Resolver { get; }
}

/// <summary>
/// Collects and resolves parameters of a specific Revit element (and optionally its type) by built-in id,
/// shared parameter GUID, or display name in English, French, or the running Revit language.
/// </summary>
public sealed class ElementParameterResolver
{
    private readonly ParameterCatalog _catalog;
    private readonly Lazy<IReadOnlyList<LabelDump>> _embeddedLabels;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="catalog">Global language-independent built-in parameter catalog.</param>
    public ElementParameterResolver(ParameterCatalog catalog)
    {
        _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        _embeddedLabels = new Lazy<IReadOnlyList<LabelDump>>(EmbeddedLabels.LoadAll);
    }

    /// <summary>Collects all parameters of <paramref name="element"/> (and <paramref name="elementType"/> when non-null) in deterministic order.</summary>
    /// <param name="element">Target element.</param>
    /// <param name="elementType">Optional element type when <c>includeType</c> is true.</param>
    /// <returns>All collected parameter slots.</returns>
    internal static List<ParameterSlot> CollectAll(Element element, ElementType? elementType)
    {
        var slots = new List<ParameterSlot>();
        AddParameters(element, isInstance: true, slots);
        if (elementType is not null)
        {
            AddParameters(elementType, isInstance: false, slots);
        }

        slots.Sort(static (a, b) =>
        {
            int instanceOrder = b.IsInstance.CompareTo(a.IsInstance);
            if (instanceOrder != 0)
            {
                return instanceOrder;
            }

            int nameOrder = StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name);
            return nameOrder != 0
                ? nameOrder
                : StringComparer.Ordinal.Compare(a.CanonicalId, b.CanonicalId);
        });

        return slots;
    }

    /// <summary>
    /// Resolves a list of requested parameter ids, shared GUIDs, or localized display names against the element's
    /// actual parameters (enriched with EN/FR/current labels). Throws <c>invalid_arguments</c> with suggestions
    /// when a name is unknown, or <c>ambiguous_name</c> with candidates when a name matches multiple parameters.
    /// </summary>
    /// <param name="element">Target element.</param>
    /// <param name="elementType">Optional element type when <c>includeType</c> is true.</param>
    /// <param name="queries">Requested parameter names or identifiers.</param>
    /// <returns>Matching parameter slots in request order (deduplicated).</returns>
    internal List<ParameterSlot> ResolveRequested(Element element, ElementType? elementType, IReadOnlyList<string> queries)
    {
        for (int i = 0; i < queries.Count; i++)
        {
            if (string.IsNullOrWhiteSpace(queries[i]))
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "'parameters' entries must be non-empty parameter identifiers or display names.",
                    "Remove empty entries from 'parameters' or omit 'parameters' to list all parameters.");
            }
        }

        if (queries.Count == 0)
        {
            return new List<ParameterSlot>();
        }

        return ResolveRequested(CreateScope(element, elementType), queries);
    }

    /// <summary>Collects the parameters of an element once, so that many names can be resolved against them without collecting again.</summary>
    /// <param name="element">Target element.</param>
    /// <param name="elementType">Optional element type.</param>
    /// <param name="collected">Slots the caller already collected for this element, or null to collect them.</param>
    /// <returns>The scope.</returns>
    internal ParameterScope CreateScope(Element element, ElementType? elementType, List<ParameterSlot>? collected = null)
    {
        List<ParameterSlot> allSlots = collected ?? CollectAll(element, elementType);
        return new ParameterScope(element, elementType, allSlots, BuildScopedResolver(allSlots));
    }

    /// <summary>Resolves requested names against a scope created by <see cref="CreateScope"/>.</summary>
    /// <param name="scope">The scope.</param>
    /// <param name="queries">Requested names.</param>
    /// <returns>Matching slots in request order (deduplicated).</returns>
    internal List<ParameterSlot> ResolveRequested(ParameterScope scope, IReadOnlyList<string> queries)
    {
        Element element = scope.Element;
        ElementType? elementType = scope.ElementType;
        NameResolver<List<ParameterSlot>> scopedResolver = scope.Resolver;

        var selected = new List<ParameterSlot>();
        var emittedKeys = new HashSet<(string CanonicalId, bool IsInstance)>();

        foreach (string rawQuery in queries)
        {
            string trimmed = rawQuery.Trim();
            IReadOnlyList<ParameterSlot> resolvedSlots = ResolveOne(element, elementType, scopedResolver, trimmed, rawQuery);
            foreach (ParameterSlot slot in resolvedSlots)
            {
                if (emittedKeys.Add((slot.CanonicalId, slot.IsInstance)))
                {
                    selected.Add(slot);
                }
            }
        }

        return selected;
    }

    private IReadOnlyList<ParameterSlot> ResolveOne(
        Element element,
        ElementType? elementType,
        NameResolver<List<ParameterSlot>> scopedResolver,
        string trimmed,
        string rawQuery)
    {
        // 1. Shared parameter GUID in any standard format (hyphens, braces, uppercase).
        if (Guid.TryParse(trimmed, out Guid parsedGuid))
        {
            string normalizedGuid = parsedGuid.ToString("D");
            if (scopedResolver.Resolve(normalizedGuid) is ResolvedName<List<ParameterSlot>> guidMatch)
            {
                return guidMatch.Entry.Key;
            }

            // Also try direct Revit GUID lookup in case the parameter was not enumerated in Parameters.
            List<ParameterSlot> directGuidSlots = TryLookupByGuid(element, elementType, parsedGuid);
            if (directGuidSlots.Count > 0)
            {
                return directGuidSlots;
            }
        }

        // 2. Scoped resolution against parameters present on this element (and type if includeType).
        NameResolution<List<ParameterSlot>> scoped = scopedResolver.Resolve(trimmed);
        if (scoped is ResolvedName<List<ParameterSlot>> resolved)
        {
            return resolved.Entry.Key;
        }

        if (scoped is AmbiguousName<List<ParameterSlot>>)
        {
            _ = NameResolutionErrors.UnwrapOrThrow(
                scoped,
                rawQuery,
                "parameter",
                preferredLanguage: "current");
        }

        // 3. Fallback to global ParameterCatalog for hidden built-in parameters reachable only via get_Parameter(BuiltInParameter).
        NameResolution<BuiltInParameter> global = _catalog.Resolve(trimmed);
        if (global is ResolvedName<BuiltInParameter> globalResolved)
        {
            List<ParameterSlot> directBuiltIn = TryLookupByBuiltIn(element, elementType, globalResolved.Entry.Key);
            if (directBuiltIn.Count > 0)
            {
                return directBuiltIn;
            }
        }
        else if (global is AmbiguousName<BuiltInParameter> globalAmbiguous)
        {
            var matchingEntries = new List<NameEntry<BuiltInParameter>>();
            List<ParameterSlot>? singleSlots = null;
            foreach (NameEntry<BuiltInParameter> candidate in globalAmbiguous.Candidates)
            {
                List<ParameterSlot> found = TryLookupByBuiltIn(element, elementType, candidate.Key);
                if (found.Count > 0)
                {
                    matchingEntries.Add(candidate);
                    singleSlots = found;
                }
            }

            if (matchingEntries.Count == 1 && singleSlots is not null)
            {
                return singleSlots;
            }

            if (matchingEntries.Count > 1)
            {
                _ = NameResolutionErrors.UnwrapOrThrow(
                    new AmbiguousName<BuiltInParameter>(matchingEntries),
                    rawQuery,
                    "parameter",
                    preferredLanguage: "current");
            }
        }

        // 4. Not found on this element: report invalid_arguments with closest suggestions from this element's parameters.
        _ = NameResolutionErrors.UnwrapOrThrow(
            scoped,
            rawQuery,
            "parameter",
            preferredLanguage: "current",
            discoveryHint: "Retry using one of the suggested parameter ids in 'details.suggestions', or call 'get_parameters' without 'parameters' to inspect all parameters on this element.");
        return Array.Empty<ParameterSlot>();
    }

    private NameResolver<List<ParameterSlot>> BuildScopedResolver(List<ParameterSlot> slots)
    {
        IReadOnlyList<LabelDump> embedded = _embeddedLabels.Value;
        var grouped = new Dictionary<string, List<ParameterSlot>>(StringComparer.Ordinal);
        foreach (ParameterSlot slot in slots)
        {
            if (!grouped.TryGetValue(slot.CanonicalId, out List<ParameterSlot>? list))
            {
                list = new List<ParameterSlot>(1);
                grouped.Add(slot.CanonicalId, list);
            }

            list.Add(slot);
        }

        var entries = new List<NameEntry<List<ParameterSlot>>>(grouped.Count);
        foreach (KeyValuePair<string, List<ParameterSlot>> pair in grouped)
        {
            ParameterSlot primary = pair.Value[0];
            var labels = new Dictionary<string, string>(StringComparer.Ordinal);

            if (!string.IsNullOrWhiteSpace(primary.Name))
            {
                labels["current"] = primary.Name;
            }

            if (primary.BuiltIn != BuiltInParameter.INVALID)
            {
                string builtInId = primary.BuiltIn.ToString();
                if (!labels.ContainsKey("current"))
                {
                    labels["current"] = _catalog.GetCurrentLabel(primary.BuiltIn);
                }

                foreach (LabelDump dump in embedded)
                {
                    if (dump.Parameters.TryGetValue(builtInId, out string? localized) && !string.IsNullOrWhiteSpace(localized))
                    {
                        labels[dump.Language] = localized;
                    }
                }
            }

            entries.Add(new NameEntry<List<ParameterSlot>>(pair.Value, pair.Key, labels));
        }

        return new NameResolver<List<ParameterSlot>>(entries);
    }

    /// <summary>
    /// Reads one already-known parameter (by canonical id) straight from its owner, without collecting every parameter.
    /// Returns null when the id cannot be looked up directly (project parameters) or does not resolve to the same slot.
    /// </summary>
    /// <param name="element">Element instance.</param>
    /// <param name="elementType">Element type, or null.</param>
    /// <param name="canonicalId">Canonical id of a parameter found earlier.</param>
    /// <param name="isInstance">True to read from the instance, false from the type.</param>
    /// <returns>The slot, or null.</returns>
    internal static ParameterSlot? TryLookupSlot(Element element, ElementType? elementType, string canonicalId, bool isInstance)
    {
        Element? owner = isInstance ? element : elementType;
        if (owner is null)
        {
            return null;
        }

        Parameter? parameter = null;
        if (Guid.TryParse(canonicalId, out Guid guid))
        {
            parameter = owner.get_Parameter(guid);
        }
        else if (canonicalId.Length > 0 && char.IsLetter(canonicalId[0])
            && Enum.TryParse(canonicalId, ignoreCase: false, out BuiltInParameter builtIn)
            && builtIn != BuiltInParameter.INVALID
            && string.Equals(builtIn.ToString(), canonicalId, StringComparison.Ordinal))
        {
            parameter = owner.get_Parameter(builtIn);
        }

        if (parameter is null)
        {
            return null;
        }

        ParameterSlot? slot = TryCreateSlot(parameter, isInstance);
        return slot is not null && string.Equals(slot.CanonicalId, canonicalId, StringComparison.Ordinal) ? slot : null;
    }

    private static List<ParameterSlot> TryLookupByGuid(Element element, ElementType? elementType, Guid guid)
    {
        var result = new List<ParameterSlot>(2);
        Parameter? instanceParam = element.get_Parameter(guid);
        if (instanceParam is not null && TryCreateSlot(instanceParam, isInstance: true) is { } instanceSlot)
        {
            result.Add(instanceSlot);
        }

        if (elementType is not null)
        {
            Parameter? typeParam = elementType.get_Parameter(guid);
            if (typeParam is not null && TryCreateSlot(typeParam, isInstance: false) is { } typeSlot)
            {
                result.Add(typeSlot);
            }
        }

        return result;
    }

    private static List<ParameterSlot> TryLookupByBuiltIn(Element element, ElementType? elementType, BuiltInParameter builtIn)
    {
        var result = new List<ParameterSlot>(2);
        Parameter? instanceParam = element.get_Parameter(builtIn);
        if (instanceParam is not null && TryCreateSlot(instanceParam, isInstance: true) is { } instanceSlot)
        {
            result.Add(instanceSlot);
        }

        if (elementType is not null)
        {
            Parameter? typeParam = elementType.get_Parameter(builtIn);
            if (typeParam is not null && TryCreateSlot(typeParam, isInstance: false) is { } typeSlot)
            {
                result.Add(typeSlot);
            }
        }

        return result;
    }

    private static void AddParameters(Element owner, bool isInstance, List<ParameterSlot> target)
    {
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (Parameter parameter in owner.Parameters)
        {
            ParameterSlot? slot = TryCreateSlot(parameter, isInstance);
            if (slot is not null && seenIds.Add(slot.CanonicalId))
            {
                target.Add(slot);
            }
        }
    }

    private static ParameterSlot? TryCreateSlot(Parameter parameter, bool isInstance)
    {
        Definition? definition = parameter.Definition;
        if (definition is null)
        {
            return null;
        }

        BuiltInParameter builtIn = definition is InternalDefinition internalDef
            ? internalDef.BuiltInParameter
            : BuiltInParameter.INVALID;

        Guid? sharedGuid = parameter.IsShared ? parameter.GUID : null;
        string name = definition.Name ?? string.Empty;

        string canonicalId;
        if (builtIn != BuiltInParameter.INVALID)
        {
            canonicalId = builtIn.ToString();
        }
        else if (sharedGuid is { } guid)
        {
            canonicalId = guid.ToString("D");
        }
        else
        {
            canonicalId = "param:" + RevitElements.ToInt64(parameter.Id).ToString(CultureInfo.InvariantCulture);
        }

        return new ParameterSlot(parameter, isInstance, canonicalId, builtIn, sharedGuid, name);
    }
}
