// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Responses;

namespace BIMproxy.Core.Writes;

/// <summary>The three element lists of a write response after the cut, and the totals of the lists that were cut.</summary>
public sealed record CutLists(
    IReadOnlyList<ElementRef> Created,
    IReadOnlyList<ElementRef> Modified,
    IReadOnlyList<DeletedElement> Deleted,
    int? CreatedTotal,
    int? ModifiedTotal,
    int? DeletedTotal);

/// <summary>Cuts the lists of created, modified and deleted elements of the response sent to the AI.</summary>
public static class WriteResultLimits
{
    /// <summary>Cuts each list at <paramref name="max"/> entries, keeping the order.</summary>
    /// <param name="created">Complete list of created elements.</param>
    /// <param name="modified">Complete list of modified elements.</param>
    /// <param name="deleted">Complete list of deleted elements.</param>
    /// <param name="max">Entries kept in each list (default <see cref="WriteResult.MaxListed"/>).</param>
    /// <returns>The cut lists; a list at or under the limit is returned as it is, with a null total.</returns>
    public static CutLists Cut(
        IReadOnlyList<ElementRef> created,
        IReadOnlyList<ElementRef> modified,
        IReadOnlyList<DeletedElement> deleted,
        int max = WriteResult.MaxListed)
    {
        (IReadOnlyList<ElementRef> c, int? ct) = CutOne(created, max);
        (IReadOnlyList<ElementRef> m, int? mt) = CutOne(modified, max);
        (IReadOnlyList<DeletedElement> d, int? dt) = CutOne(deleted, max);
        return new CutLists(c, m, d, ct, mt, dt);
    }

    /// <summary>
    /// Keeps each change (same field, before and after values) <see cref="WriteResult.MaxRepeatedChanges"/> times at most,
    /// in order: a type set on 80 panels is told by 3 entries and <c>totalChanges</c>.
    /// </summary>
    /// <param name="changes">Changes of the snapshot.</param>
    /// <returns>The changes kept; the list itself when nothing repeats too often.</returns>
    public static IReadOnlyList<ValueChange> CutChanges(IReadOnlyList<ValueChange> changes)
    {
        if (changes is null)
        {
            throw new ArgumentNullException(nameof(changes));
        }

        var seen = new Dictionary<(string Field, ParameterData? Before, ParameterData? After), int>();
        var kept = new List<ValueChange>(changes.Count);
        foreach (ValueChange change in changes)
        {
            var key = (change.Field, change.Before, change.After);
            seen.TryGetValue(key, out int count);
            seen[key] = count + 1;
            if (count < WriteResult.MaxRepeatedChanges)
            {
                kept.Add(change);
            }
        }

        return kept.Count == changes.Count ? changes : kept;
    }

    private static (IReadOnlyList<T> List, int? Total) CutOne<T>(IReadOnlyList<T> list, int max) =>
        list.Count <= max ? (list, null) : (list.Take(max).ToList(), list.Count);
}
