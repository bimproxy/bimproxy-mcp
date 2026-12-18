// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Tools.Elements;
using BIMproxy.Core.Errors;

namespace BIMproxy.Core.Writes;

/// <summary>Who holds an element in a workshared model, as seen by the current user.</summary>
public enum OwnershipKind
{
    /// <summary>Nobody has borrowed the element.</summary>
    NotOwned,

    /// <summary>The current user has borrowed the element.</summary>
    OwnedByCurrentUser,

    /// <summary>Another user has borrowed the element.</summary>
    OwnedByOtherUser,
}

/// <summary>Whether the local copy of an element is up to date with the central model.</summary>
public enum CentralUpdateKind
{
    /// <summary>The element has no newer change in central (or is new in this local copy).</summary>
    Current,

    /// <summary>Someone saved a newer change of the element to central: a reload latest is needed first.</summary>
    UpdatedInCentral,

    /// <summary>The element was deleted in central.</summary>
    DeletedInCentral,
}

/// <summary>Ownership and update status of one element.</summary>
/// <param name="ElementId">64-bit element id.</param>
/// <param name="Ownership">Who has borrowed the element.</param>
/// <param name="Owner">
/// User name of the owner when <paramref name="Ownership"/> is <see cref="OwnershipKind.OwnedByOtherUser"/> and Revit
/// gave it; otherwise null.
/// </param>
/// <param name="Update">Update status against central.</param>
public sealed record ElementEditStatus(long ElementId, OwnershipKind Ownership, string? Owner, CentralUpdateKind Update);

/// <summary>Why a write on workshared elements is refused.</summary>
public enum OwnershipRefusalReason
{
    /// <summary>At least one element is borrowed by another user.</summary>
    OwnedByOther,

    /// <summary>At least one element has a newer change in central (or was deleted there).</summary>
    OutOfDate,
}

/// <summary>A refusal: the reason, every affected element id (ascending) and the owner details.</summary>
/// <param name="Reason">Why the write is refused</param>
/// <param name="ElementIds">All affected ids, sorted ascending and deduplicated</param>
/// <param name="Owner">Name of the first owner (by element id)</param>
/// <param name="OtherOwnerCount">Number of owners other than <paramref name="Owner"/></param>
public sealed record OwnershipRefusal(OwnershipRefusalReason Reason, IReadOnlyList<long> ElementIds, string? Owner, int OtherOwnerCount);

/// <summary>
/// Pure decision of the worksharing check: may these elements be changed by the current user, or does BIMproxy refuse
/// with <c>element_owned_by_other</c>.
/// </summary>
public static class ElementOwnership
{
    /// <summary>Maximum number of element ids listed in the error detail.</summary>
    public const int MaxListedIds = 20;

    /// <summary>The hint returned with every refusal.</summary>
    public const string Hint = "Ask the owner to synchronize and relinquish (or reload latest in Revit), then retry. BIMproxy never synchronizes by itself.";

    /// <summary>Decides whether the elements can be edited.</summary>
    /// <param name="statuses">One status per element about to change.</param>
    /// <returns>Null when every element is editable; otherwise the refusal.</returns>
    public static OwnershipRefusal? Decide(IEnumerable<ElementEditStatus> statuses)
    {
        if (statuses is null)
        {
            throw new ArgumentNullException(nameof(statuses));
        }

        List<ElementEditStatus> all = statuses.ToList();
        List<ElementEditStatus> owned = all.Where(static s => s.Ownership == OwnershipKind.OwnedByOtherUser).OrderBy(static s => s.ElementId).ToList();
        if (owned.Count > 0)
        {
            string? first = owned.Select(static s => s.Owner).FirstOrDefault(static o => !string.IsNullOrWhiteSpace(o));
            int others = first is null
                ? 0
                : owned.Select(static s => s.Owner).Where(static o => !string.IsNullOrWhiteSpace(o)).Distinct(StringComparer.Ordinal).Count() - 1;
            return new OwnershipRefusal(OwnershipRefusalReason.OwnedByOther, Ids(owned), first, others);
        }

        List<ElementEditStatus> stale = all.Where(static s => s.Update is CentralUpdateKind.UpdatedInCentral or CentralUpdateKind.DeletedInCentral).OrderBy(static s => s.ElementId).ToList();
        return stale.Count > 0
            ? new OwnershipRefusal(OwnershipRefusalReason.OutOfDate, Ids(stale), null, 0)
            : null;
    }

    /// <summary>Builds the <c>element_owned_by_other</c> exception for a refusal.</summary>
    /// <param name="refusal">The refusal returned by <see cref="Decide"/>.</param>
    /// <returns>The structured exception; the owner is <see cref="DataClass.Person"/> model text.</returns>
    public static BimproxyException CreateException(OwnershipRefusal refusal)
    {
        if (refusal is null)
        {
            throw new ArgumentNullException(nameof(refusal));
        }

        bool byOther = refusal.Reason == OwnershipRefusalReason.OwnedByOther;
        var details = new Dictionary<string, ModelText>(StringComparer.Ordinal)
        {
            ["reason"] = new(byOther ? "owned_by_other" : "out_of_date", false, DataClass.Technical),
            ["elementIds"] = new(string.Join(", ", refusal.ElementIds.Take(MaxListedIds).Select(static id => id.ToString(CultureInfo.InvariantCulture))), false, DataClass.Technical),
            ["elementCount"] = new(refusal.ElementIds.Count.ToString(CultureInfo.InvariantCulture), false, DataClass.Technical),
        };

        if (!string.IsNullOrWhiteSpace(refusal.Owner))
        {
            details["owner"] = new(refusal.Owner!, false, DataClass.Person);
            if (refusal.OtherOwnerCount > 0)
            {
                details["otherOwnerCount"] = new(refusal.OtherOwnerCount.ToString(CultureInfo.InvariantCulture), false, DataClass.Technical);
            }
        }

        return new BimproxyException(
            ErrorCodes.ElementOwnedByOther,
            byOther
                ? "An element is borrowed by another user in this workshared model; nothing was changed."
                : "An element has a newer change in the central model; nothing was changed.",
            Hint,
            details);
    }

    /// <summary>Builds the same exception from a Revit failure (the net when the local status was out of date).</summary>
    /// <param name="failures">The blocking failures whose definition is an ownership failure.</param>
    /// <param name="isOutOfDate">True when the failure says the local copy is out of date rather than owned by someone else.</param>
    /// <returns>The structured exception, without an owner name (Revit gives none in a stable field).</returns>
    public static BimproxyException CreateException(IReadOnlyList<RevitFailureRecord> failures, bool isOutOfDate)
    {
        if (failures is null)
        {
            throw new ArgumentNullException(nameof(failures));
        }

        long[] ids = failures.SelectMany(static f => f.ElementIds).Distinct().OrderBy(static id => id).ToArray();
        return CreateException(new OwnershipRefusal(isOutOfDate ? OwnershipRefusalReason.OutOfDate : OwnershipRefusalReason.OwnedByOther, ids, null, 0));
    }

    /// <summary>Gets the <c>checkout</c> value of <c>get_element</c> for an ownership.</summary>
    public static string CheckoutName(OwnershipKind ownership) => ownership switch
    {
        OwnershipKind.OwnedByCurrentUser => CheckoutStates.OwnedByCurrentUser,
        OwnershipKind.OwnedByOtherUser => CheckoutStates.OwnedByOtherUser,
        _ => CheckoutStates.NotOwned,
    };

    /// <summary>Gets the <c>central</c> value of <c>get_element</c> for an update status.</summary>
    public static string CentralName(CentralUpdateKind update) => update switch
    {
        CentralUpdateKind.UpdatedInCentral => CentralStates.UpdatedInCentral,
        CentralUpdateKind.DeletedInCentral => CentralStates.DeletedInCentral,
        _ => CentralStates.Current,
    };

    private static long[] Ids(List<ElementEditStatus> list) => list.Select(static s => s.ElementId).Distinct().OrderBy(static id => id).ToArray();
}
