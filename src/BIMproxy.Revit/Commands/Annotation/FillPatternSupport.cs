// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Tools.Annotation;
using BIMproxy.Core.Content;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Styles;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Geometry;

namespace BIMproxy.Revit.Commands.Annotation;

/// <summary>Reading, building and restoring of fill patterns.</summary>
internal static class FillPatternSupport
{
    /// <summary>Key: the name of a pattern (StringValue).</summary>
    public const string KeyName = "name";

    /// <summary>Key: target, orientation and grids of a pattern (StringValue).</summary>
    public const string KeyDefinition = "definition";

    private const int Digits = 6;

    /// <summary>Reads every fill pattern, drafting before model, then by name.</summary>
    public static List<(FillPatternElement Element, FillPattern Pattern)> ReadAll(Document document)
    {
        using var collector = new FilteredElementCollector(document);
        return [.. collector.OfClass(typeof(FillPatternElement)).Cast<FillPatternElement>()
            .Select(e => (Element: e, Pattern: e.GetFillPattern()))
            .OrderBy(p => p.Pattern.Target == FillPatternTarget.Drafting ? 0 : 1)
            .ThenBy(p => p.Pattern.Name, StringComparer.Ordinal)
            .ThenBy(p => RevitElements.ToInt64(p.Element.Id))];
    }

    /// <summary>Gets the contract name of a target.</summary>
    public static string TargetName(FillPatternTarget target) =>
        target == FillPatternTarget.Model ? FillPatternTargets.Model : FillPatternTargets.Drafting;

    /// <summary>Gets the Revit target of a contract name.</summary>
    public static FillPatternTarget ParseTarget(string target) =>
        target == FillPatternTargets.Model ? FillPatternTarget.Model : FillPatternTarget.Drafting;

    /// <summary>Gets the contract name of an orientation.</summary>
    public static string OrientationName(FillPatternHostOrientation orientation) => orientation switch
    {
        FillPatternHostOrientation.AsText => FillPatternOrientations.AsText,
        FillPatternHostOrientation.ToHost => FillPatternOrientations.ToHost,
        _ => FillPatternOrientations.ToView,
    };

    /// <summary>Gets the Revit orientation of a contract name.</summary>
    public static FillPatternHostOrientation ParseOrientation(string? orientation) => orientation switch
    {
        FillPatternOrientations.AsText => FillPatternHostOrientation.AsText,
        FillPatternOrientations.ToHost => FillPatternHostOrientation.ToHost,
        _ => FillPatternHostOrientation.ToView,
    };

    /// <summary>Reads the grids of a pattern as contract values (degrees, metres).</summary>
    public static List<FillGridSpec> ReadGrids(FillPattern pattern) =>
        [.. pattern.GetFillGrids().Select(grid => new FillGridSpec
        {
            Angle = Math.Round(grid.Angle * 180 / Math.PI, Digits),
            Origin = [Metres(grid.Origin.U), Metres(grid.Origin.V)],
            Offset = Metres(grid.Offset),
            Shift = Metres(grid.Shift),
            Segments = [.. grid.GetSegments().Select(Metres)],
        })];

    /// <summary>Builds a Revit pattern.</summary>
    public static FillPattern Build(string name, FillPatternTarget target, FillPatternHostOrientation orientation, IReadOnlyList<FillGridSpec> grids)
    {
        var pattern = new FillPattern(name, target, orientation);
        pattern.SetFillGrids([.. grids.Select(ToGrid)]);
        return pattern;
    }

    /// <summary>Projects a pattern to its contract shape.</summary>
    public static FillPatternInfo ToInfo(FillPatternElement element, FillPattern pattern, bool includeGrids, FillPatternUsage? usage, ModelTextFactory text)
    {
        List<FillGridSpec> grids = pattern.IsSolidFill ? [] : ReadGrids(pattern);
        return new FillPatternInfo(
            RevitElements.ToRef(element),
            text.Create(pattern.Name, DataClass.Technical),
            TargetName(pattern.Target),
            pattern.IsSolidFill,
            OrientationName(pattern.HostOrientation),
            pattern.IsSolidFill ? 0 : pattern.GridCount,
            pattern.IsSolidFill ? "solid" : FillPatternRules.Kind(grids),
            includeGrids ? grids : null,
            usage);
    }

    /// <summary>Counts, by pattern id, the materials and the filled region types that use each pattern.</summary>
    public static Dictionary<long, FillPatternUsage> CountUsage(Document document)
    {
        var materials = new Dictionary<long, int>();
        var regions = new Dictionary<long, int>();
        using (var collector = new FilteredElementCollector(document))
        {
            foreach (Material material in collector.OfClass(typeof(Material)).Cast<Material>())
            {
                foreach (long id in MaterialPatterns(material).Distinct())
                {
                    materials[id] = materials.TryGetValue(id, out int n) ? n + 1 : 1;
                }
            }
        }

        using (var collector = new FilteredElementCollector(document))
        {
            foreach (FilledRegionType type in collector.OfClass(typeof(FilledRegionType)).Cast<FilledRegionType>())
            {
                foreach (long id in new[] { RevitElements.ToInt64(type.ForegroundPatternId), RevitElements.ToInt64(type.BackgroundPatternId) }.Distinct())
                {
                    regions[id] = regions.TryGetValue(id, out int n) ? n + 1 : 1;
                }
            }
        }

        return materials.Keys.Concat(regions.Keys).Distinct().ToDictionary(
            id => id,
            id => new FillPatternUsage(materials.TryGetValue(id, out int m) ? m : 0, regions.TryGetValue(id, out int r) ? r : 0));
    }

    /// <summary>Moves the materials and filled region types that use a pattern to another one; returns how many.</summary>
    public static int MoveUsers(Document document, ElementId from, ElementId to)
    {
        int moved = 0;
        using (var collector = new FilteredElementCollector(document))
        {
            foreach (Material material in collector.OfClass(typeof(Material)).Cast<Material>())
            {
                bool changed = false;
                if (material.SurfaceForegroundPatternId == from)
                {
                    material.SurfaceForegroundPatternId = to;
                    changed = true;
                }

                if (material.SurfaceBackgroundPatternId == from)
                {
                    material.SurfaceBackgroundPatternId = to;
                    changed = true;
                }

                if (material.CutForegroundPatternId == from)
                {
                    material.CutForegroundPatternId = to;
                    changed = true;
                }

                if (material.CutBackgroundPatternId == from)
                {
                    material.CutBackgroundPatternId = to;
                    changed = true;
                }

                moved += changed ? 1 : 0;
            }
        }

        using (var collector = new FilteredElementCollector(document))
        {
            foreach (FilledRegionType type in collector.OfClass(typeof(FilledRegionType)).Cast<FilledRegionType>())
            {
                bool changed = false;
                if (type.ForegroundPatternId == from)
                {
                    type.ForegroundPatternId = to;
                    changed = true;
                }

                if (type.BackgroundPatternId == from)
                {
                    type.BackgroundPatternId = to;
                    changed = true;
                }

                moved += changed ? 1 : 0;
            }
        }

        return moved;
    }

    /// <summary>Encodes the definition of a pattern for the undo record.</summary>
    public static string Encode(FillPattern pattern)
    {
        string grids = string.Join(";", pattern.GetFillGrids().Select(grid => string.Join(
            ",",
            new[] { grid.Angle, grid.Origin.U, grid.Origin.V, grid.Shift, grid.Offset }.Concat(grid.GetSegments()).Select(v => v.ToString("R", CultureInfo.InvariantCulture)))));
        return TargetName(pattern.Target) + "|" + OrientationName(pattern.HostOrientation) + "|" + grids;
    }

    /// <summary>Applies one recorded inverse operation of kind <see cref="UndoOperationKind.RestoreFillPattern"/>.</summary>
    public static void Undo(Element element, UndoOperation op)
    {
        if (element is not FillPatternElement pattern)
        {
            return;
        }

        try
        {
            switch (op.ParameterKey)
            {
                case KeyName when op.StringValue is { } name:
                    pattern.Name = name;
                    break;
                case KeyDefinition when op.StringValue is { } encoded:
                    pattern.SetFillPattern(Decode(pattern.GetFillPattern().Name, encoded));
                    break;
                default:
                    throw new BimproxyException(ErrorCodes.UndoConflict, "The undo record has no previous value for the fill pattern.", UndoConflictEvaluator.CtrlZHint);
            }
        }
        catch (Autodesk.Revit.Exceptions.ArgumentException ex)
        {
            throw new BimproxyException(ErrorCodes.UndoConflict, "Revit refused to restore the previous fill pattern.", UndoConflictEvaluator.CtrlZHint, ex);
        }
        catch (Autodesk.Revit.Exceptions.InvalidOperationException ex)
        {
            throw new BimproxyException(ErrorCodes.UndoConflict, "Revit refused to restore the previous fill pattern.", UndoConflictEvaluator.CtrlZHint, ex);
        }
    }

    /// <summary>Copies a pattern under another name, without losing precision.</summary>
    public static FillPattern Copy(FillPattern pattern, string name, FillPatternHostOrientation? orientation = null) =>
        Decode(name, Encode(pattern), orientation);

    private static FillPattern Decode(string name, string encoded, FillPatternHostOrientation? orientation = null)
    {
        string[] parts = encoded.Split(['|'], 3);
        var grids = new List<FillGrid>();
        foreach (string text in parts[2].Split([';'], StringSplitOptions.RemoveEmptyEntries))
        {
            double[] values = [.. text.Split(',').Select(v => double.Parse(v, NumberStyles.Float, CultureInfo.InvariantCulture))];
            var grid = new FillGrid { Angle = values[0], Origin = new UV(values[1], values[2]), Shift = values[3], Offset = values[4] };
            if (values.Length > 5)
            {
                grid.SetSegments(values.Skip(5).ToList());
            }

            grids.Add(grid);
        }

        var pattern = new FillPattern(name, ParseTarget(parts[0]), orientation ?? ParseOrientation(parts[1]));
        pattern.SetFillGrids(grids);
        return pattern;
    }

    private static FillGrid ToGrid(FillGridSpec spec)
    {
        var grid = new FillGrid
        {
            Angle = spec.Angle * Math.PI / 180,
            Origin = new UV(Feet(spec.Origin?[0] ?? 0), Feet(spec.Origin?[1] ?? 0)),
            Offset = Feet(spec.Offset),
            Shift = Feet(spec.Shift ?? 0),
        };
        if (spec.Segments is { Count: > 0 } segments)
        {
            grid.SetSegments([.. segments.Select(Feet)]);
        }

        return grid;
    }

    private static IEnumerable<long> MaterialPatterns(Material material)
    {
        yield return RevitElements.ToInt64(material.SurfaceForegroundPatternId);
        yield return RevitElements.ToInt64(material.SurfaceBackgroundPatternId);
        yield return RevitElements.ToInt64(material.CutForegroundPatternId);
        yield return RevitElements.ToInt64(material.CutBackgroundPatternId);
    }

    private static double Feet(double metres) => RevitUnits.ToFeet(metres);

    private static double Metres(double feet) => Math.Round(RevitUnits.ToMetres(feet), Digits);
}
