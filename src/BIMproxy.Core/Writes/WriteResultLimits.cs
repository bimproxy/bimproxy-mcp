// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using System.Linq;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Responses;

namespace BIMproxy.Core.Writes;

/// <summary>The three element lists of a write response after the cut, and the totals of the lists that were cut.</summary>
/// <param name="Created">Created elements, at most <see cref="WriteResult.MaxListed"/>.</param>
/// <param name="Modified">Modified elements, at most <see cref="WriteResult.MaxListed"/>.</param>
/// <param name="Deleted">Deleted elements, at most <see cref="WriteResult.MaxListed"/>.</param>
/// <param name="CreatedTotal">Full count when <paramref name="Created"/> was cut; null otherwise.</param>
/// <param name="ModifiedTotal">Full count when <paramref name="Modified"/> was cut; null otherwise.</param>
/// <param name="DeletedTotal">Full count when <paramref name="Deleted"/> was cut; null otherwise.</param>
public sealed record CutLists(
    IReadOnlyList<ElementRef> Created,
    IReadOnlyList<ElementRef> Modified,
    IReadOnlyList<DeletedElement> Deleted,
    int? CreatedTotal,
    int? ModifiedTotal,
    int? DeletedTotal);

/// <summary>
/// Cuts the lists of created, modified and deleted elements of the response sent to the AI (ADR 0031 section 7).
/// Only the response is cut: the undo record, the live view and the change log read the complete snapshot.
/// </summary>
public static class WriteResultLimits
{
    /// <summary>Cuts each list at <see cref="WriteResult.MaxListed"/> entries, keeping the order.</summary>
    /// <param name="created">Complete list of created elements.</param>
    /// <param name="modified">Complete list of modified elements.</param>
    /// <param name="deleted">Complete list of deleted elements.</param>
    /// <returns>The cut lists; a list at or under the limit is returned as it is, with a null total.</returns>
    public static CutLists Cut(
        IReadOnlyList<ElementRef> created,
        IReadOnlyList<ElementRef> modified,
        IReadOnlyList<DeletedElement> deleted)
    {
        (IReadOnlyList<ElementRef> c, int? ct) = CutOne(created);
        (IReadOnlyList<ElementRef> m, int? mt) = CutOne(modified);
        (IReadOnlyList<DeletedElement> d, int? dt) = CutOne(deleted);
        return new CutLists(c, m, d, ct, mt, dt);
    }

    private static (IReadOnlyList<T> List, int? Total) CutOne<T>(IReadOnlyList<T> list) =>
        list.Count <= WriteResult.MaxListed ? (list, null) : (list.Take(WriteResult.MaxListed).ToList(), list.Count);
}
