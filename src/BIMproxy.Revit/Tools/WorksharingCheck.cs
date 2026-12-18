// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Threading;
using Autodesk.Revit.DB;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.Compatibility;

namespace BIMproxy.Revit.Tools;

/// <summary>Reads the worksharing status of elements (Revit side of <see cref="ElementOwnership"/>).</summary>
internal static class WorksharingCheck
{
    private static long _statusReads;

#if DEBUG
    /// <summary>Set only by the Debug dev method (never by product code)</summary>
    internal static volatile bool Disabled;

    /// <summary>Gets a value indicating whether the pre-check is switched off (Debug builds only).</summary>
    internal static bool IsDisabled => Disabled;
#else
    /// <summary>Gets a value indicating whether the pre-check is switched off: never in a Release build.</summary>
    internal static bool IsDisabled => false;
#endif

    /// <summary>Revit failure definitions meaning "borrowed by another user".</summary>
    internal static readonly IReadOnlyCollection<Guid> OwnedByOtherFailureIds = [BuiltInFailures.EditingFailures.OwnedByOther.Guid];

    /// <summary>Revit failure definitions meaning "reload latest first".</summary>
    internal static readonly IReadOnlyCollection<Guid> OutOfDateFailureIds =
    [
        BuiltInFailures.EditingFailures.OwnElementsOutOfDate.Guid,
        BuiltInFailures.EditingFailures.OutOfDateElements.Guid,
    ];

    /// <summary>Gets how many element statuses were read since the add-in started.</summary>
    internal static long StatusReads => Interlocked.Read(ref _statusReads);

    internal static ElementEditStatus Read(Document doc, ElementId id)
    {
        _ = Interlocked.Increment(ref _statusReads);

        // Both read a locally cached value (see their remarks), so they cost no round trip to central.
        CheckoutStatus checkout = WorksharingUtils.GetCheckoutStatus(doc, id, out string owner);
        ModelUpdatesStatus updates = WorksharingUtils.GetModelUpdatesStatus(doc, id);

        OwnershipKind kind = checkout switch
        {
            CheckoutStatus.OwnedByOtherUser => OwnershipKind.OwnedByOtherUser,
            CheckoutStatus.OwnedByCurrentUser => OwnershipKind.OwnedByCurrentUser,
            _ => OwnershipKind.NotOwned,
        };
        CentralUpdateKind update = updates switch
        {
            ModelUpdatesStatus.UpdatedInCentral => CentralUpdateKind.UpdatedInCentral,
            ModelUpdatesStatus.DeletedInCentral => CentralUpdateKind.DeletedInCentral,
            _ => CentralUpdateKind.Current,
        };
        return new ElementEditStatus(RevitElements.ToInt64(id), kind, string.IsNullOrWhiteSpace(owner) ? null : owner, update);
    }
}
