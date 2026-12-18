// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Tools.Expert;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.Compatibility;

namespace BIMproxy.Revit.Expert;

/// <summary>
/// The category and unique id of the elements of a document, read before a write script runs: a deleted element can no longer be
/// read afterwards (ADR 0037 section 3). An element past the cap is not listed; it counts as <c>unknown</c> and as the user's.
/// </summary>
internal sealed class ElementCatalogue
{
    /// <summary>Largest number of elements listed.</summary>
    public const int MaxElements = 250_000;

    private readonly Dictionary<long, Entry> _entries = [];

    /// <summary>Gets the number of elements listed.</summary>
    public int Count => _entries.Count;

    /// <summary>Reads every element that has a category.</summary>
    /// <param name="document">The document the script works on</param>
    /// <param name="withUniqueIds">Whether to keep the unique ids (needed to tell the session's own elements)</param>
    public static ElementCatalogue Capture(Document document, bool withUniqueIds)
    {
        var catalogue = new ElementCatalogue();
        foreach (bool types in new[] { false, true })
        {
            using var collector = new FilteredElementCollector(document);
            FilteredElementCollector filtered = types ? collector.WhereElementIsElementType() : collector.WhereElementIsNotElementType();
            foreach (Element element in filtered)
            {
                using (element)
                {
                    if (element.Category is not { } category)
                    {
                        continue;
                    }

                    if (catalogue._entries.Count >= MaxElements)
                    {
                        return catalogue;
                    }

                    catalogue._entries[RevitElements.ToInt64(element.Id)] = new Entry(withUniqueIds ? element.UniqueId : null, category.BuiltInCategory);
                }
            }
        }

        return catalogue;
    }

    /// <summary>Gets the category name of an element listed before the run, or <c>unknown</c>.</summary>
    public string CategoryOf(long id) => _entries.TryGetValue(id, out Entry entry) ? NameOf(entry.Category) : ScriptChangeReport.Unknown;

    /// <summary>Gets the pairs of id and unique id of the elements that were listed with a unique id.</summary>
    public IEnumerable<(long Id, string UniqueId)> UniqueIdsOf(IEnumerable<long> ids)
    {
        foreach (long id in ids)
        {
            if (_entries.TryGetValue(id, out Entry entry) && entry.UniqueId is not null)
            {
                yield return (id, entry.UniqueId);
            }
        }
    }

    internal static string NameOf(BuiltInCategory category) =>
        category == BuiltInCategory.INVALID ? ScriptChangeReport.Unknown : category.ToString();

    private readonly record struct Entry(string? UniqueId, BuiltInCategory Category);
}

/// <summary>What a script created, modified and deleted, by built-in category.</summary>
internal static class ScriptChangeReport
{
    /// <summary>Category given to an element that has none, or one that is not built in.</summary>
    public const string Unknown = "unknown";

    /// <summary>Counts the changes of a call by category, largest first.</summary>
    /// <param name="document">The document after the run (created and modified elements are read from it)</param>
    /// <param name="changes">What the call recorded</param>
    /// <param name="before">The catalogue read before the run (deleted elements)</param>
    /// <param name="dropped">Number of categories left out of the list because of its size</param>
    public static IReadOnlyList<ScriptCategoryChange> Build(Document document, WriteChangeSnapshot changes, ElementCatalogue before, out int dropped)
    {
        var counts = new Dictionary<string, int[]>(StringComparer.Ordinal);
        Count(counts, 0, changes.Created, document);
        Count(counts, 1, changes.Modified, document);
        foreach (DeletedElement deleted in changes.Deleted)
        {
            Add(counts, before.CategoryOf(deleted.Id), 2);
        }

        List<ScriptCategoryChange> all = counts
            .Select(static pair => new ScriptCategoryChange(pair.Key, pair.Value[0], pair.Value[1], pair.Value[2]))
            .OrderByDescending(static change => change.Created + change.Modified + change.Deleted)
            .ThenBy(static change => change.Category, StringComparer.Ordinal)
            .ToList();
        dropped = Math.Max(0, all.Count - ExecuteCsharpTool.MaxReportedItems);
        return all.Take(ExecuteCsharpTool.MaxReportedItems).ToArray();
    }

    private static void Count(Dictionary<string, int[]> counts, int column, IReadOnlyList<ElementRef> elements, Document document)
    {
        foreach (ElementRef reference in elements)
        {
            Element? element = document.GetElement(new ElementId(reference.Id));
            string category = element?.Category is { } found ? ElementCatalogue.NameOf(found.BuiltInCategory) : Unknown;
            Add(counts, category, column);
        }
    }

    private static void Add(Dictionary<string, int[]> counts, string category, int column)
    {
        if (!counts.TryGetValue(category, out int[]? row))
        {
            row = new int[3];
            counts[category] = row;
        }

        row[column]++;
    }
}
