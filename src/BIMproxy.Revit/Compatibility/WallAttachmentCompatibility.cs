// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
#if REVIT2026_OR_GREATER
using System.Linq;
#endif
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Responses;
using BIMproxy.Core.Errors;

namespace BIMproxy.Revit.Compatibility;

/// <summary>
/// Attachments of a wall to roofs, floors, ceilings and toposolids. The API (<c>Wall.AddAttachment</c>,
/// <c>RemoveAttachment</c>, <c>GetAttachmentIds</c>, <c>IsValidTargetAttachment</c>, <c>AttachmentLocation</c>) exists from
/// Revit 2026; older versions read no attachment and refuse a change with a clear message.
/// </summary>
public static class WallAttachmentCompatibility
{
    /// <summary>Gets a value indicating whether this Revit version can attach and detach walls.</summary>
#if REVIT2026_OR_GREATER
    public static bool IsSupported => true;
#else
    public static bool IsSupported => false;
#endif

    /// <summary>Throws a clear refusal when this Revit version cannot attach or detach walls.</summary>
    public static void EnsureSupported()
    {
        if (!IsSupported)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Attaching and detaching walls needs Revit 2026 or later; the API of this Revit version has no such call.",
                "Attach the walls in Revit (Attach Top/Base), or use 'height' and 'topLevelId' to set their top.");
        }
    }

    /// <summary>Gets the ids of the elements the wall top (or base) is attached to, sorted.</summary>
    public static IReadOnlyList<long> GetIds(Wall wall, bool top)
    {
        if (wall is null)
        {
            throw new ArgumentNullException(nameof(wall));
        }

#if REVIT2026_OR_GREATER
        ICollection<ElementId> ids = wall.GetAttachmentIds(top ? AttachmentLocation.Top : AttachmentLocation.Base);
        return ids.Select(static id => RevitElements.ToInt64(id)).OrderBy(static id => id).ToList();
#else
        return [];
#endif
    }

    /// <summary>Says whether Revit accepts the element as a target of an attachment.</summary>
    public static bool IsValidTarget(Document document, ElementId targetId)
    {
        if (document is null)
        {
            throw new ArgumentNullException(nameof(document));
        }

#if REVIT2026_OR_GREATER
        return Wall.IsValidTargetAttachment(document, targetId);
#else
        return false;
#endif
    }

    /// <summary>Attaches the top (or base) of the wall to the target.</summary>
    public static void Add(Wall wall, ElementId targetId, bool top)
    {
        EnsureSupported();
#if REVIT2026_OR_GREATER
        wall.AddAttachment(targetId, top ? AttachmentLocation.Top : AttachmentLocation.Base);
#endif
    }

    /// <summary>Removes the attachment of the wall to the target, at the top or the base.</summary>
    public static void Remove(Wall wall, ElementId targetId, bool top)
    {
        EnsureSupported();
#if REVIT2026_OR_GREATER
        wall.RemoveAttachment(targetId, top ? AttachmentLocation.Top : AttachmentLocation.Base);
#endif
    }
}
