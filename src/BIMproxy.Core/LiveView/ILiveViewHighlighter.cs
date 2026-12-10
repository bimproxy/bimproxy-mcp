// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace BIMproxy.Core.LiveView;

/// <summary>
/// UI-to-Revit bridge invoked when the user clicks a History entry to re-highlight its elements in the active Revit
/// view without modifying the document.
/// </summary>
public interface ILiveViewHighlighter
{
    /// <summary>Highlights the given element unique ids in Revit's active view for the configured live-view duration.</summary>
    Task<int> HighlightHistoryAsync(string? documentId, IReadOnlyList<string> uniqueIds, CancellationToken cancellationToken);
}
