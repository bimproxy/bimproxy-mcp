// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Core.Content;
using BIMproxy.Core.Naming;
using BIMproxy.Core.Privacy;

namespace BIMproxy.Revit.Naming;

/// <summary>
/// Language-independent catalog of Revit <see cref="BuiltInCategory"/> identifiers.
/// Built lazily on Revit's main thread by combining internal ids, current-session labels from
/// <c>LabelUtils.GetLabelFor(BuiltInCategory)</c>, and embedded EN/FR label tables.
/// </summary>
public sealed class CategoryCatalog
{
    private NameResolver<BuiltInCategory>? _resolver;
    private Dictionary<BuiltInCategory, string>? _currentLabels;

    /// <summary>Resolves a category id or localized label (EN, FR, or running Revit language).</summary>
    /// <param name="input">Internal id (e.g. <c>OST_Walls</c>) or localized label (e.g. <c>Walls</c>, <c>Murs</c>).</param>
    /// <returns>The resolution result.</returns>
    public NameResolution<BuiltInCategory> Resolve(string? input)
    {
        EnsureInitialized();
        return _resolver!.Resolve(input);
    }

    /// <summary>Resolves a category id or localized label, throwing a structured <c>BimproxyException</c> on failure.</summary>
    /// <param name="input">Internal id or localized label.</param>
    /// <returns>The resolved <see cref="BuiltInCategory"/>.</returns>
    public BuiltInCategory ResolveOrThrow(string input)
    {
        NameResolution<BuiltInCategory> resolution = Resolve(input);
        NameEntry<BuiltInCategory> entry = NameResolutionErrors.UnwrapOrThrow(
            resolution,
            input,
            "category",
            preferredLanguage: "current",
            discoveryHint: "Use one of the suggested internal ids in 'details.suggestions' or call 'list_categories' to discover categories.");
        return entry.Key;
    }

    /// <summary>Gets the display label of a built-in category in the running Revit language, falling back to its internal id.</summary>
    /// <param name="category">The built-in category.</param>
    /// <returns>The localized display label or internal id.</returns>
    public string GetCurrentLabel(BuiltInCategory category)
    {
        EnsureInitialized();
        return _currentLabels!.TryGetValue(category, out string? label) ? label : category.ToString();
    }

    /// <summary>Creates a contract <see cref="CategoryRef"/> from a Revit category.</summary>
    /// <param name="category">The Revit category.</param>
    /// <param name="text">Model text factory.</param>
    /// <returns>The category reference with stable built-in id and localized display name.</returns>
    public static CategoryRef ToRef(Category category, ModelTextFactory text)
    {
        if (category is null)
        {
            throw new ArgumentNullException(nameof(category));
        }

        if (text is null)
        {
            throw new ArgumentNullException(nameof(text));
        }

        BuiltInCategory builtIn = category.BuiltInCategory;
        string builtInId = builtIn == BuiltInCategory.INVALID ? string.Empty : builtIn.ToString();
        return new CategoryRef(builtInId, text.Create(
            category.Name,
            builtIn == BuiltInCategory.INVALID ? DataClass.Technical : RevitUiText.Classify(category.Name, TryGetRevitLabel(builtIn))));
    }

    /// <summary>Creates a contract <see cref="CategoryRef"/> from a <see cref="BuiltInCategory"/>.</summary>
    /// <param name="category">The built-in category.</param>
    /// <param name="text">Model text factory.</param>
    /// <returns>The category reference with stable built-in id and localized display name.</returns>
    public CategoryRef ToRef(BuiltInCategory category, ModelTextFactory text)
    {
        if (text is null)
        {
            throw new ArgumentNullException(nameof(text));
        }

        return new CategoryRef(category.ToString(), text.Create(GetCurrentLabel(category), RevitUiText.Classify(GetCurrentLabel(category), TryGetRevitLabel(category))));
    }

    private void EnsureInitialized()
    {
        if (_resolver is not null)
        {
            return;
        }

        IReadOnlyList<LabelDump> embedded = EmbeddedLabels.LoadAll();
        var currentLabels = new Dictionary<BuiltInCategory, string>();
        var entries = new List<NameEntry<BuiltInCategory>>();
        var seen = new HashSet<BuiltInCategory>();

        foreach (BuiltInCategory builtIn in EmbeddedLabels.GetEnumValues<BuiltInCategory>())
        {
            if (builtIn == BuiltInCategory.INVALID || !seen.Add(builtIn))
            {
                continue;
            }

            string id = builtIn.ToString();
            var labels = new Dictionary<string, string>(StringComparer.Ordinal);

            string? current = TryGetRevitLabel(builtIn);
            if (!string.IsNullOrWhiteSpace(current))
            {
                labels["current"] = current!;
                currentLabels[builtIn] = current!;
            }

            foreach (LabelDump dump in embedded)
            {
                if (dump.Categories.TryGetValue(id, out string? localized) && !string.IsNullOrWhiteSpace(localized))
                {
                    labels[dump.Language] = localized;
                }
            }

            entries.Add(new NameEntry<BuiltInCategory>(builtIn, id, labels));
        }

        _currentLabels = currentLabels;
        _resolver = new NameResolver<BuiltInCategory>(entries);
    }

    /// <summary>Counts non-type element instances belonging to <paramref name="builtIn"/> using quick filters only.</summary>
    /// <param name="document">The Revit document.</param>
    /// <param name="builtIn">Built-in category to count.</param>
    /// <returns>The number of non-type element instances.</returns>
    public static int CountInstances(Document document, BuiltInCategory builtIn)
    {
        if (document is null)
        {
            throw new ArgumentNullException(nameof(document));
        }

        // Quick filter pair (ElementCategoryFilter + inverted ElementIsElementTypeFilter) + GetElementCount():
        // counts matching ids without expanding element geometry.
        using var collector = new FilteredElementCollector(document);
        return collector.OfCategory(builtIn).WhereElementIsNotElementType().GetElementCount();
    }

    internal static string? TryGetRevitLabel(BuiltInCategory builtIn)
    {
        try
        {
            return LabelUtils.GetLabelFor(builtIn);
        }
        catch (Autodesk.Revit.Exceptions.InvalidOperationException)
        {
            // Revit throws InvalidOperationException for built-in enum values that have no user-visible label.
            return null;
        }
    }
}
