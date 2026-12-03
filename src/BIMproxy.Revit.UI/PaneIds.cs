// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using Autodesk.Revit.UI;

namespace BIMproxy.Revit.UI;

/// <summary>Identifiers of the BIMproxy dockable panes.</summary>
public static class PaneIds
{
    /// <summary>Guid of the main pane. Must equal <c>BIMproxy.Revit.Loader.ShowPaneCommand.PaneGuid</c>.</summary>
    public const string MainGuid = "6f1c2a7e-3b4d-4e5f-9a8b-1c2d3e4f5a6b";

    /// <summary>Gets the id of the main pane.</summary>
    public static DockablePaneId Main { get; } = new(new Guid(MainGuid));
}
