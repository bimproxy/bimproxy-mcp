// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using Autodesk.Revit.DB;

namespace BIMproxy.Revit.Compatibility;

/// <summary>Compatibility helpers for document state inspection across Revit 2024–2027.</summary>
public static class RevitDocumentState
{
    /// <summary>Returns the technical name of the active edit mode of <paramref name="document"/>.</summary>
    public static string? GetActiveEditModeName(Document document)
    {
        if (document is null)
        {
            throw new ArgumentNullException(nameof(document));
        }

#if REVIT2026_OR_GREATER
        // Document.IsInEditMode() appeared in point release 2025.2.
        EditModeType mode = document.GetActiveEditMode();
        return mode == EditModeType.None ? null : mode.ToString();
#else
        return null;
#endif
    }
}
