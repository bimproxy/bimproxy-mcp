// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Autodesk.Revit.DB;
using BIMproxy.Revit.Compatibility;

namespace BIMproxy.Revit.Vision;

/// <summary>
/// Finds the family instances, among those visible in the views of a capture, whose family draws text (model text elements
/// live inside families, never directly in a project). Such text is geometry, not an annotation: only hiding the instances
/// keeps it out of a capture. Every model category is checked, one check per family; families nested in a family are
/// checked too (a family with a nested family that cannot be verified counts as carrying text). A family that cannot be
/// checked (generic model that is in-place or not editable, open failure, time budget spent) is treated as carrying text
/// for this capture: fail-closed. Families of linked models are not opened (the OCR is the barrier there).
/// Must run on the Revit main thread with no open transaction (<c>EditFamily</c>).
/// </summary>
public static class FamilyTextScanner
{
    private const int MaxNestingDepth = 2;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(10);

    /// <summary>Finds the instances to hide in a capture.</summary>
    /// <param name="document">The document (must not be modifiable).</param>
    /// <param name="views">The views that are exported (the view of the capture and the views placed on a sheet).</param>
    /// <returns>Ids of the visible instances whose family carries, or may carry, text.</returns>
    public static IReadOnlyCollection<ElementId> FindInstancesCarryingText(Document document, IEnumerable<View> views)
    {
        if (document is null)
        {
            throw new ArgumentNullException(nameof(document));
        }

        var instances = new Dictionary<long, FamilyInstance>();
        foreach (View view in views)
        {
            foreach (FamilyInstance instance in new FilteredElementCollector(document, view.Id).OfClass(typeof(FamilyInstance)).Cast<FamilyInstance>())
            {
                instances[RevitElements.ToInt64(instance.Id)] = instance;
            }
        }

        var carriers = new List<ElementId>();
        var spent = Stopwatch.StartNew();
        var verdicts = new Dictionary<long, bool>();
        foreach (FamilyInstance instance in instances.Values)
        {
            Family? family = instance.Symbol?.Family;
            if (family is null)
            {
                continue;
            }

            long key = RevitElements.ToInt64(family.Id);
            if (!verdicts.TryGetValue(key, out bool hasText))
            {
                hasText = Check(document, family, instance, spent);
                verdicts[key] = hasText;
            }

            if (hasText)
            {
                carriers.Add(instance.Id);
            }
        }

        return carriers;
    }

    private static bool Check(Document document, Family family, FamilyInstance instance, Stopwatch spent)
    {
        // Cheap checks first: an in-place or non-editable family cannot be opened. Only generic models are hidden then.
        if (!family.IsEditable || family.IsInPlace)
        {
            return instance.Category is { } category && category.BuiltInCategory == BuiltInCategory.OST_GenericModel;
        }

        long key = RevitElements.ToInt64(family.Id);
        if (FamilyTextCache.TryGet(document.CreationGUID, key, out bool known))
        {
            return known;
        }

        // The budget is checked before each EditFamily call. An answer given because the budget is spent is not kept.
        if (document.IsModifiable || document.IsReadOnly || spent.Elapsed > Budget)
        {
            return true;
        }

        bool hasText = Scan(document, family, spent, depth: 0, out bool reliable);
        if (reliable)
        {
            FamilyTextCache.Set(document.CreationGUID, key, hasText);
        }

        return hasText;
    }

    // True when the family (or a family nested in it) holds model text or cannot be verified. reliable is false when the
    // answer comes from the budget or a failure that may not repeat.
    private static bool Scan(Document owner, Family family, Stopwatch spent, int depth, out bool reliable)
    {
        reliable = true;
        if (spent.Elapsed > Budget)
        {
            reliable = false;
            return true;
        }

        Document? familyDocument = null;
        try
        {
            familyDocument = owner.EditFamily(family);
            if (familyDocument is null)
            {
                return true;
            }

            if (new FilteredElementCollector(familyDocument).OfClass(typeof(ModelText)).GetElementCount() > 0)
            {
                return true;
            }

            return NestedFamilyCarriesText(familyDocument, spent, depth, ref reliable);
        }
        catch (Exception ex) when (ex is Autodesk.Revit.Exceptions.ArgumentException
            or Autodesk.Revit.Exceptions.InvalidOperationException
            or Autodesk.Revit.Exceptions.ApplicationException)
        {
            // A family that cannot be opened cannot be proven free of text.
            return true;
        }
        finally
        {
            _ = familyDocument?.Close(false);
        }
    }

    private static bool NestedFamilyCarriesText(Document familyDocument, Stopwatch spent, int depth, ref bool reliable)
    {
        var nested = new Dictionary<long, Family>();
        foreach (FamilyInstance inner in new FilteredElementCollector(familyDocument).OfClass(typeof(FamilyInstance)).Cast<FamilyInstance>())
        {
            if (inner.Symbol?.Family is { } innerFamily)
            {
                nested[RevitElements.ToInt64(innerFamily.Id)] = innerFamily;
            }
        }

        foreach (Family innerFamily in nested.Values)
        {
            if (depth + 1 >= MaxNestingDepth || !innerFamily.IsEditable || innerFamily.IsInPlace)
            {
                // Not verified: counts as text.
                return true;
            }

            if (Scan(familyDocument, innerFamily, spent, depth + 1, out bool innerReliable))
            {
                reliable &= innerReliable;
                return true;
            }

            reliable &= innerReliable;
        }

        return false;
    }
}

/// <summary>
/// Answers of <see cref="FamilyTextScanner"/> kept per project. An entry is dropped when its family or one of its types
/// changes (see <see cref="Invalidate"/>), and all the entries of a project when its document closes
/// (see <see cref="Evict"/>): the cache is bounded by the open documents.
/// </summary>
public static class FamilyTextCache
{
    private static readonly object Gate = new();
    private static readonly Dictionary<Guid, Dictionary<long, bool>> Entries = [];

    /// <summary>Gets a cached answer.</summary>
    /// <param name="project">Project key (creation GUID).</param>
    /// <param name="family">Family element id.</param>
    /// <param name="hasText">The cached answer.</param>
    /// <returns>True when an answer is cached.</returns>
    public static bool TryGet(Guid project, long family, out bool hasText)
    {
        lock (Gate)
        {
            hasText = false;
            return Entries.TryGetValue(project, out Dictionary<long, bool>? families) && families.TryGetValue(family, out hasText);
        }
    }

    /// <summary>Stores an answer.</summary>
    /// <param name="project">Project key.</param>
    /// <param name="family">Family element id.</param>
    /// <param name="hasText">The answer.</param>
    public static void Set(Guid project, long family, bool hasText)
    {
        lock (Gate)
        {
            if (!Entries.TryGetValue(project, out Dictionary<long, bool>? families))
            {
                families = [];
                Entries[project] = families;
            }

            families[family] = hasText;
        }
    }

    /// <summary>Drops the answer of a family (it or one of its types changed).</summary>
    /// <param name="project">Project key.</param>
    /// <param name="family">Family element id.</param>
    public static void Invalidate(Guid project, long family)
    {
        lock (Gate)
        {
            if (Entries.TryGetValue(project, out Dictionary<long, bool>? families))
            {
                _ = families.Remove(family);
            }
        }
    }

    /// <summary>Drops every answer of a project (its document closed).</summary>
    /// <param name="project">Project key.</param>
    public static void Evict(Guid project)
    {
        lock (Gate)
        {
            _ = Entries.Remove(project);
        }
    }
}
