// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Analysis;

namespace BIMproxy.Revit.Compatibility;

/// <summary>The energy settings element: its accessor changed in Revit 2026.</summary>
internal static class EnergySettingsCompatibility
{
    /// <summary>Gets the energy settings element of a project document, or null for a family.</summary>
    public static EnergyDataSettings? Of(Document document) =>
#if REVIT2026_OR_GREATER
        EnergyDataSettings.GetEnergyDataSettings(document);
#else
        EnergyDataSettings.GetFromDocument(document);
#endif
}
