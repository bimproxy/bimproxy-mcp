// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace BIMproxy.Revit.Loader;

/// <summary>
/// Ribbon command of the BIMproxy button. It lives in the loader because Revit instantiates ribbon commands
/// in its default context. It toggles the menu flyout at the top-right of the active view: the add-in publishes the action
/// under <see cref="ToggleMenuKey"/> in the application domain data (same process, no dependency on the add-in assembly).
/// When the add-in is not loaded, it shows the docked pane as before.
/// </summary>
[Transaction(TransactionMode.ReadOnly)]
public sealed class ShowPaneCommand : IExternalCommand
{
    /// <summary>Id of the BIMproxy dockable pane. Must equal <c>BIMproxy.Revit.UI.PaneIds.Main</c> (checked by tests).</summary>
    public const string PaneGuid = "6f1c2a7e-3b4d-4e5f-9a8b-1c2d3e4f5a6b";

    /// <summary>Key of the "toggle the menu" action published by the add-in. Must equal <c>BIMproxy.Revit.UI.Overlay.OverlayController.ToggleMenuKey</c> (checked by tests).</summary>
    public const string ToggleMenuKey = "BIMproxy.Overlay.ToggleMenu";

    /// <inheritdoc />
    public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
    {
        if (commandData is null)
        {
            throw new ArgumentNullException(nameof(commandData));
        }

        if (AppDomain.CurrentDomain.GetData(ToggleMenuKey) is Action toggleMenu)
        {
            toggleMenu();
            return Result.Succeeded;
        }

        DockablePane pane = commandData.Application.GetDockablePane(new DockablePaneId(new Guid(PaneGuid)));
        pane.Show();
        return Result.Succeeded;
    }
}
