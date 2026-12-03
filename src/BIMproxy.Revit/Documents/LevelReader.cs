// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using BIMproxy.Core.Units;
using BIMproxy.Revit.Compatibility;

namespace BIMproxy.Revit.Documents;

/// <summary>
/// Shared reader for <see cref="Level"/> elements and project-frame elevations, used by <c>list_levels</c>
/// and <c>get_model_overview</c>. Main thread only.
/// </summary>
internal static class LevelReader
{
    /// <summary>Collects all levels sorted by elevation ascending, then 64-bit element id ascending.</summary>
    /// <param name="document">The document.</param>
    /// <returns>Sorted list of levels.</returns>
    public static List<Level> ReadSorted(Document document)
    {
        if (document is null)
        {
            throw new ArgumentNullException(nameof(document));
        }

        // OfClass is a quick filter: only Level elements are expanded. Levels are few; ordering needs them all.
        using var collector = new FilteredElementCollector(document);
        return collector
            .OfClass(typeof(Level))
            .Cast<Level>()
            .OrderBy(level => level.ProjectElevation)
            .ThenBy(level => RevitElements.ToInt64(level.Id))
            .ToList();
    }

    /// <summary>
    /// Returns the Z coordinate (internal feet) of the project base point for converting <c>Level.ProjectElevation</c>
    /// into project coordinates, or 0 for family documents (which have no project base point).
    /// </summary>
    /// <param name="document">The document.</param>
    /// <returns>Project base point elevation in internal feet.</returns>
    public static double GetProjectBaseZ(Document document)
    {
        if (document is null)
        {
            throw new ArgumentNullException(nameof(document));
        }

        if (document.IsFamilyDocument)
        {
            return 0.0;
        }

        BasePoint? projectBase = BasePoint.GetProjectBasePoint(document);
        return projectBase?.Position.Z ?? 0.0;
    }

    /// <summary>Converts a level's elevation to metres relative to the project base point.</summary>
    /// <param name="level">The level.</param>
    /// <param name="projectBaseZ">Project base point Z in internal feet from <see cref="GetProjectBaseZ"/>.</param>
    /// <returns>Rounded elevation in metres (<c>project</c> frame).</returns>
    public static double ToProjectElevationMetres(Level level, double projectBaseZ)
    {
        if (level is null)
        {
            throw new ArgumentNullException(nameof(level));
        }

        // Level.ProjectElevation is measured from the internal origin whatever the Elevation Base parameter.
        return Quantities.RoundLength(UnitUtils.ConvertFromInternalUnits(level.ProjectElevation - projectBaseZ, UnitTypeId.Meters));
    }
}
