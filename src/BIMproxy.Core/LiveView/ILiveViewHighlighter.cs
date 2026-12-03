// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace BIMproxy.Core.LiveView;

/// <summary>
/// UI-to-Revit bridge invoked when the user clicks a History entry to re-highlight its elements
/// in the active Revit view without modifying the document (docs/adr/0021-live-view.md).
/// </summary>
public interface ILiveViewHighlighter
{
    /// <summary>
    /// Highlights the given element unique ids in Revit's active view for the configured live-view duration.
    /// Missing elements or closed documents are skipped silently.
    /// </summary>
    /// <param name="documentId">Optional target document id recorded in the audit entry.</param>
    /// <param name="uniqueIds">Revit element unique ids to highlight (capped at 200).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The number of elements resolved and highlighted (0 when disabled, unavailable, or none found).</returns>
    Task<int> HighlightHistoryAsync(string? documentId, IReadOnlyList<string> uniqueIds, CancellationToken cancellationToken);
}
