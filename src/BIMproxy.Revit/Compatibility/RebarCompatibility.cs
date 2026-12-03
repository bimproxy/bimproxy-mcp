// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;

namespace BIMproxy.Revit.Compatibility;

/// <summary>Compatibility helpers for rebar creation across Revit 2024-2027 (the overloads differ by version).</summary>
public static class RebarCompatibility
{
    /// <summary>Creates a shape-driven rebar from curves, without hooks, cranks or end treatments.</summary>
    /// <param name="document">The document.</param>
    /// <param name="style">Standard bar or stirrup/tie.</param>
    /// <param name="barType">The bar type.</param>
    /// <param name="host">The host element, which must accept rebar.</param>
    /// <param name="normal">Normal of the plane of the curves; bar sets are repeated along it.</param>
    /// <param name="curves">The curves of the bar, in one plane.</param>
    /// <returns>The new rebar, or null when Revit refuses to create it.</returns>
    public static Rebar? CreateFromCurves(
        Document document,
        RebarStyle style,
        RebarBarType barType,
        Element host,
        XYZ normal,
        IList<Curve> curves)
    {
        if (document is null)
        {
            throw new ArgumentNullException(nameof(document));
        }

#if REVIT2026_OR_GREATER
        // Rebar.CreateFromCurves(..., BarTerminationsData, bool, bool) and BarTerminationsData: since Revit 2026; the hook overload
        // below is not available in 2027.
        var terminations = new BarTerminationsData(document);
        return Rebar.CreateFromCurves(document, style, barType, host, normal, curves, terminations, true, true);
#else
        // Rebar.CreateFromCurves(Document, RebarStyle, RebarBarType, RebarHookType, RebarHookType, Element, XYZ, IList<Curve>,
        // RebarHookOrientation, RebarHookOrientation, bool, bool): Revit 2024 and 2025 (null hooks mean no hook).
        return Rebar.CreateFromCurves(
            document,
            style,
            barType,
            null,
            null,
            host,
            normal,
            curves,
            RebarHookOrientation.Left,
            RebarHookOrientation.Left,
            true,
            true);
#endif
    }
}
