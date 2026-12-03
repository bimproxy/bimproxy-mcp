// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using Autodesk.Revit.DB;

namespace BIMproxy.Revit.Compatibility;

/// <summary>
/// Compatibility helpers for document state inspection across Revit 2024–2027.
/// Version-conditional compilation (<c>#if REVIT20xx</c>) lives exclusively in this folder.
/// </summary>
public static class RevitDocumentState
{
    /// <summary>
    /// Returns the technical name of the active edit mode of <paramref name="document"/>, or null when no edit mode
    /// is active or when the Revit version does not expose a reliable edit-mode query API.
    /// </summary>
    /// <param name="document">The Revit document.</param>
    /// <returns>The <c>EditModeType</c> name (e.g. <c>Sketch</c>, <c>Group</c>, <c>InPlaceFamily</c>), or null.</returns>
    public static string? GetActiveEditModeName(Document document)
    {
        if (document is null)
        {
            throw new ArgumentNullException(nameof(document));
        }

#if REVIT2026_OR_GREATER
        // Document.GetActiveEditMode() and EditModeType were introduced in Revit 2026.
        // Document.IsInEditMode() appeared in point release 2025.2, so calling it unconditionally on Revit 2025
        // would risk MissingMethodException on 2025.0/2025.1; 2024 and 2025 fall back to the queue wait timeout.
        EditModeType mode = document.GetActiveEditMode();
        return mode == EditModeType.None ? null : mode.ToString();
#else
        return null;
#endif
    }
}
