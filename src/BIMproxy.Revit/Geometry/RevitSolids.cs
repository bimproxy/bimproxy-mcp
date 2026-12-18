// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using Autodesk.Revit.DB;

namespace BIMproxy.Revit.Geometry;

/// <summary>Enumerates the solids of a geometry, nested instances included, in model coordinates.</summary>
internal static class RevitSolids
{
    /// <summary>Gets the solids that have at least one face.</summary>
    public static IEnumerable<Solid> WithFaces(GeometryElement? geometry) => Where(geometry, static s => s.Faces.Size > 0);

    /// <summary>Gets the solids that have a volume.</summary>
    public static IEnumerable<Solid> WithVolume(GeometryElement? geometry) => Where(geometry, static s => s.Volume > 0.0);

    private static IEnumerable<Solid> Where(GeometryElement? geometry, Func<Solid, bool> keep)
    {
        if (geometry is null)
        {
            yield break;
        }

        foreach (GeometryObject item in geometry)
        {
            if (item is Solid solid && keep(solid))
            {
                yield return solid;
            }
            else if (item is GeometryInstance instance)
            {
                foreach (Solid inner in Where(instance.GetInstanceGeometry(), keep))
                {
                    yield return inner;
                }
            }
        }
    }
}
