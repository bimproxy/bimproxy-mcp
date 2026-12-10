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
        // Revit 2027+
        var terminations = new BarTerminationsData(document);
        return Rebar.CreateFromCurves(document, style, barType, host, normal, curves, terminations, true, true);
#else
        // Revit 2024-2025 overload: null hooks mean no hook.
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
