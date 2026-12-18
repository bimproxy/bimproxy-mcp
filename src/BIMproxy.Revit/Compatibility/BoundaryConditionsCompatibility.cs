// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using Autodesk.Revit.DB;
#if REVIT2027_OR_GREATER
using Autodesk.Revit.DB.Structure;
#endif

namespace BIMproxy.Revit.Compatibility;

/// <summary>Boundary conditions: the API creates them from Revit 2027 only.</summary>
internal static class BoundaryConditionsCompatibility
{
    /// <summary>Gets whether this Revit version creates boundary conditions.</summary>
    public static bool IsAvailable =>
#if REVIT2027_OR_GREATER
        true;
#else
        false;
#endif

    /// <summary>Creates line boundary conditions: three translations and the rotation about the line.</summary>
    public static Element? CreateLine(Document document, ElementId host, Curve curve, bool fixedX, bool fixedY, bool fixedZ, bool fixedRotation)
    {
#if REVIT2027_OR_GREATER
        return BoundaryConditions.CreateLineBoundaryConditions(document, host, curve, Value(fixedX), 0, Value(fixedY), 0, Value(fixedZ), 0, Value(fixedRotation), 0);
#else
        _ = (document, host, curve, fixedX, fixedY, fixedZ, fixedRotation);
        return null;
#endif
    }

    /// <summary>Creates area boundary conditions: the three translations.</summary>
    public static Element? CreateArea(Document document, ElementId host, IList<CurveLoop> loops, bool fixedX, bool fixedY, bool fixedZ)
    {
#if REVIT2027_OR_GREATER
        return BoundaryConditions.CreateAreaBoundaryConditions(document, host, loops, Value(fixedX), 0, Value(fixedY), 0, Value(fixedZ), 0);
#else
        _ = (document, host, loops, fixedX, fixedY, fixedZ);
        return null;
#endif
    }

    /// <summary>Gets whether the analytical element can host boundary conditions of the geometry: 'point', 'line' or 'area'.</summary>
    public static bool CanHost(Document document, ElementId host, string geometry)
    {
#if REVIT2027_OR_GREATER
        BoundaryConditionsType type = geometry switch
        {
            "line" => BoundaryConditionsType.Line,
            "area" => BoundaryConditionsType.Area,
            _ => BoundaryConditionsType.Point,
        };
        return BoundaryConditions.IsValidHostId(document, host, type);
#else
        _ = (document, host, geometry);
        return false;
#endif
    }

    /// <summary>Gets whether the closed loops can bound area boundary conditions.</summary>
    public static bool AreLoopsValid(IList<CurveLoop> loops)
    {
#if REVIT2027_OR_GREATER
        return BoundaryConditions.AreCurveLoopsValid(loops);
#else
        _ = loops;
        return false;
#endif
    }

#if REVIT2027_OR_GREATER
    private static TranslationRotationValue Value(bool isFixed) => isFixed ? TranslationRotationValue.Fixed : TranslationRotationValue.Release;
#endif

    /// <summary>Creates point boundary conditions. 'fixed': all fixed; 'pinned': rotations released; 'roller': only Z fixed.</summary>
    public static Element? CreatePoint(Document document, ElementId host, XYZ point, bool fixedX, bool fixedY, bool fixedZ, bool fixedRotation)
    {
#if REVIT2027_OR_GREATER
        return BoundaryConditions.CreatePointBoundaryConditions(
            document,
            host,
            point,
            Value(fixedX),
            0,
            Value(fixedY),
            0,
            Value(fixedZ),
            0,
            Value(fixedRotation),
            0,
            Value(fixedRotation),
            0,
            Value(fixedRotation),
            0);
#else
        _ = (document, host, point, fixedX, fixedY, fixedZ, fixedRotation);
        return null;
#endif
    }
}
