// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Responses;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Geometry;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Geometry;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Walls;

/// <summary>One grid line of a curtain wall with its direction and its position, as Revit holds it.</summary>
/// <param name="Line">The grid line element</param>
/// <param name="IsVertical">True when the line runs up the wall</param>
/// <param name="PositionMetres">Metres from the start of the wall along its curve (vertical) or from its base (horizontal)</param>
internal sealed record CurtainLine(CurtainGridLine Line, bool IsVertical, double PositionMetres)
{
    /// <summary>Gets the id of the grid line.</summary>
    public long Id => RevitElements.ToInt64(Line.Id);
}

/// <summary>A curtain wall opened for reading or editing: its grid, and the frame its lines are measured in.</summary>
internal sealed class CurtainWall
{
    private CurtainWall(Wall wall, CurtainGrid grid, Curve axis, double baseZ, double heightFeet)
    {
        Wall = wall;
        Grid = grid;
        Axis = axis;
        BaseZ = baseZ;
        HeightFeet = heightFeet;
    }

    /// <summary>Gets the wall.</summary>
    public Wall Wall { get; }

    /// <summary>Gets the grid of the wall.</summary>
    public CurtainGrid Grid { get; }

    /// <summary>Gets the location curve of the wall.</summary>
    public Curve Axis { get; }

    /// <summary>Gets the elevation of the base of the wall, in internal feet.</summary>
    public double BaseZ { get; }

    /// <summary>Gets the height of the wall, in internal feet.</summary>
    public double HeightFeet { get; }

    /// <summary>Gets the length of the wall curve, in metres.</summary>
    public double LengthMetres => RevitUnits.ToMetres(Axis.Length);

    /// <summary>Gets the height of the wall, in metres.</summary>
    public double HeightMetres => RevitUnits.ToMetres(HeightFeet);

    /// <summary>Opens a wall, or returns null when it is not a curtain wall with a grid and a bound location curve.</summary>
    public static CurtainWall? TryOpen(Wall wall)
    {
        if (wall.WallType.Kind != WallKind.Curtain || wall.Location is not LocationCurve { Curve: { IsBound: true } axis })
        {
            return null;
        }

        CurtainGrid? grid = wall.CurtainGrid;
        if (grid is null)
        {
            return null;
        }

        Document document = wall.Document;
        ElementId levelId = wall.get_Parameter(BuiltInParameter.WALL_BASE_CONSTRAINT)?.AsElementId() ?? wall.LevelId;
        double offset = wall.get_Parameter(BuiltInParameter.WALL_BASE_OFFSET)?.AsDouble() ?? 0.0;
        double baseZ = document.GetElement(levelId) is Level level ? level.Elevation + offset : axis.GetEndPoint(0).Z;

        double height = wall.get_Parameter(BuiltInParameter.WALL_USER_HEIGHT_PARAM)?.AsDouble() ?? 0.0;
        if (height <= 0.0 && wall.get_BoundingBox(null) is { } box)
        {
            height = box.Max.Z - baseZ;
        }

        return new CurtainWall(wall, grid, axis, baseZ, height);
    }

    /// <summary>Gets how far along the wall curve a point lies, in metres.</summary>
    public double AlongMetres(XYZ point)
    {
        IntersectionResult? projection = Axis.Project(point);
        return projection is null ? 0.0 : RevitUnits.ToMetres(Axis.ComputeNormalizedParameter(projection.Parameter) * Axis.Length);
    }

    /// <summary>Gets how high a point lies above the base of the wall, in metres.</summary>
    public double AboveBaseMetres(XYZ point) => RevitUnits.ToMetres(point.Z - BaseZ);

    /// <summary>Gets the point of the wall surface at a distance along the curve and a height above the base, in metres.</summary>
    public XYZ PointAt(double alongMetres, double aboveBaseMetres)
    {
        XYZ onCurve = Axis.Evaluate(Math.Min(1.0, Math.Max(0.0, RevitUnits.ToFeet(alongMetres) / Axis.Length)), true);
        return new XYZ(onCurve.X, onCurve.Y, BaseZ + RevitUnits.ToFeet(aboveBaseMetres));
    }

    /// <summary>Reads the grid lines, vertical first, each direction by position.</summary>
    public List<CurtainLine> ReadLines()
    {
        var lines = new List<CurtainLine>();
        foreach (ElementId id in Grid.GetUGridLineIds().Concat(Grid.GetVGridLineIds()))
        {
            if (Wall.Document.GetElement(id) is not CurtainGridLine line || line.FullCurve is not { } curve)
            {
                continue;
            }

            XYZ start = curve.GetEndPoint(0);
            XYZ end = curve.GetEndPoint(1);
            bool vertical = Math.Abs(end.Z - start.Z) > Math.Sqrt(Math.Pow(end.X - start.X, 2) + Math.Pow(end.Y - start.Y, 2));
            XYZ middle = curve.Evaluate(0.5, true);
            lines.Add(new CurtainLine(line, vertical, vertical ? AlongMetres(middle) : AboveBaseMetres(middle)));
        }

        return [.. lines.OrderByDescending(static l => l.IsVertical).ThenBy(static l => l.PositionMetres).ThenBy(static l => l.Id)];
    }

    /// <summary>Gets the mullions on each grid line, and those on no line (the borders of the wall).</summary>
    public (Dictionary<long, List<Mullion>> ByLine, List<Mullion> OnNoLine) MapMullions(IReadOnlyList<CurtainLine> lines)
    {
        const double toleranceFeet = 0.005;
        var byLine = lines.ToDictionary(static l => l.Id, static _ => new List<Mullion>());
        var onNoLine = new List<Mullion>();
        foreach (ElementId id in Grid.GetMullionIds())
        {
            if (Wall.Document.GetElement(id) is not Mullion mullion)
            {
                continue;
            }

            XYZ? middle = mullion.LocationCurve?.Evaluate(0.5, true);
            CurtainLine? best = null;
            double bestDistance = toleranceFeet;
            if (middle is not null)
            {
                foreach (CurtainLine line in lines)
                {
                    double distance = line.Line.FullCurve.Distance(middle);
                    if (distance <= bestDistance)
                    {
                        best = line;
                        bestDistance = distance;
                    }
                }
            }

            if (best is null)
            {
                onNoLine.Add(mullion);
            }
            else
            {
                byLine[best.Id].Add(mullion);
            }
        }

        return (byLine, onNoLine);
    }

    /// <summary>Gets the ids of what Revit returns for new elements: ids in recent versions, a set of elements in older ones.</summary>
    public static IEnumerable<ElementId> IdsOf(System.Collections.IEnumerable created)
    {
        foreach (object item in created)
        {
            yield return item as ElementId ?? ((Element)item).Id;
        }
    }

    /// <summary>Tells whether a panel or a mullion is pinned or locked.</summary>
    public static bool IsPinned(Element element) =>
        element.Pinned || (element is Mullion { Lockable: true } mullion && mullion.Lock);
}

/// <summary>Reads and writes the layout of the grid on a curtain wall type.</summary>
internal static class CurtainLayoutSupport
{
    private static readonly BuiltInParameter[] CarriedParameters =
    [
        BuiltInParameter.AUTO_MULLION_INTERIOR_VERT,
        BuiltInParameter.AUTO_MULLION_INTERIOR_HORIZ,
        BuiltInParameter.AUTO_MULLION_BORDER1_VERT,
        BuiltInParameter.AUTO_MULLION_BORDER2_VERT,
        BuiltInParameter.AUTO_MULLION_BORDER1_HORIZ,
        BuiltInParameter.AUTO_MULLION_BORDER2_HORIZ,
        BuiltInParameter.AUTO_PANEL,
        BuiltInParameter.AUTO_PANEL_WALL,
    ];

    /// <summary>Reads the layout of one direction; null when the type has no such parameter.</summary>
    public static CurtainLayoutSpec? Read(WallType type, bool vertical)
    {
        (BuiltInParameter layout, BuiltInParameter length, BuiltInParameter count) = Parameters(vertical);
        if (type.get_Parameter(layout) is not { } kind)
        {
            return null;
        }

        var raw = (CurtainLayoutKind)kind.AsInteger();
        switch (raw)
        {
            case CurtainLayoutKind.None:
                return CurtainLayoutSpec.NoLines;
            case CurtainLayoutKind.FixedNumber:
                return new CurtainLayoutSpec(raw, type.get_Parameter(count)?.AsInteger() ?? 0);
            default:
                return new CurtainLayoutSpec(raw, RevitUnits.ToMetres(type.get_Parameter(length)?.AsDouble() ?? 0.0));
        }
    }

    /// <summary>
    /// Reads the layout of one direction of a wall: its type's, except that a fixed number of divisions is an instance parameter of the
    /// wall in Revit (the type only holds that the layout is a fixed number).
    /// </summary>
    public static CurtainLayoutSpec? ReadOn(Wall wall, bool vertical)
    {
        CurtainLayoutSpec? spec = Read(wall.WallType, vertical);
        if (spec is { Kind: CurtainLayoutKind.FixedNumber } && wall.get_Parameter(Parameters(vertical).Count) is { } number)
        {
            // Revit holds the number of lines of the layout: one less than the number of divisions.
            return new CurtainLayoutSpec(CurtainLayoutKind.FixedNumber, number.AsInteger() + 1);
        }

        return spec;
    }

    /// <summary>Sets the number of divisions of the wall, for each direction whose layout is a fixed number; false when Revit refuses.</summary>
    public static bool ApplyCounts<TRequest>(WriteContext<TRequest> context, Wall wall, CurtainLayoutSpec vertical, CurtainLayoutSpec horizontal)
        where TRequest : BIMproxy.Contracts.Requests.WriteRequest
    {
        bool done = true;
        foreach ((bool isVertical, CurtainLayoutSpec spec) in new[] { (true, vertical), (false, horizontal) })
        {
            if (spec.Kind != CurtainLayoutKind.FixedNumber)
            {
                continue;
            }

            Parameter? count = wall.get_Parameter(Parameters(isVertical).Count);
            int wanted = (int)Math.Round(spec.Value) - 1;
            if (count is null || count.IsReadOnly)
            {
                done = false;
            }
            else if (count.AsInteger() != wanted)
            {
                context.RecordUndoParameter(wall, count, Parameters(isVertical).Count.ToString(), isTypeParameter: false);
                done &= count.Set(wanted);
            }
        }

        return done;
    }

    /// <summary>Finds a copy of <paramref name="source"/> that carries the layouts, or makes it; never edits another type.</summary>
    public static WallType EnsureType<TRequest>(WriteContext<TRequest> context, WallType source, CurtainLayoutSpec vertical, CurtainLayoutSpec horizontal)
        where TRequest : BIMproxy.Contracts.Requests.WriteRequest
    {
        Document document = context.Document.Document;
        string baseName = CurtainGridMath.LayoutTypeName(source.Name, vertical, horizontal);
        using var collector = new FilteredElementCollector(document);
        Dictionary<string, WallType> byName = collector
            .OfClass(typeof(WallType))
            .Cast<WallType>()
            .GroupBy(static t => t.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(static g => g.Key, static g => g.First(), StringComparer.OrdinalIgnoreCase);

        string name = baseName;
        for (int n = 2; byName.TryGetValue(name, out WallType? candidate); n++)
        {
            if (Carries(candidate, source, vertical, horizontal))
            {
                return candidate;
            }

            if (n > 999)
            {
                throw new BimproxyException(ErrorCodes.RevitFailure, "Too many copies of this curtain wall type exist.", "Purge unused wall types, then retry.");
            }

            name = baseName + " " + n.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        WallType copy;
        try
        {
            copy = (WallType)source.Duplicate(name);
        }
        catch (Autodesk.Revit.Exceptions.ArgumentException ex)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Revit refused the name of the curtain wall type copy.",
                "Rename the source wall type without the characters \\ : { } [ ] | ; < > ? ` ~, or edit the layout in Revit.",
                ex);
        }

        context.RecordCreated(copy);
        Write(copy, true, vertical);
        Write(copy, false, horizontal);
        return copy;
    }

    // A fixed number is held by the wall, not by its type: the type only carries the kind.
    private static bool SameLayout(CurtainLayoutSpec held, CurtainLayoutSpec wanted) =>
        held.Kind == wanted.Kind && (held.Kind == CurtainLayoutKind.FixedNumber || held.SameAs(wanted));

    private static bool Carries(WallType candidate, WallType source, CurtainLayoutSpec vertical, CurtainLayoutSpec horizontal)
    {
        if (candidate.Kind != WallKind.Curtain
            || Read(candidate, true) is not { } v || !SameLayout(v, vertical)
            || Read(candidate, false) is not { } h || !SameLayout(h, horizontal))
        {
            return false;
        }

        // The copy must differ from the source by the layout only.
        foreach (BuiltInParameter parameter in CarriedParameters)
        {
            if (source.get_Parameter(parameter) is { } sourceValue
                && candidate.get_Parameter(parameter) is { } candidateValue
                && sourceValue.AsElementId() != candidateValue.AsElementId())
            {
                return false;
            }
        }

        return true;
    }

    private static void Write(WallType type, bool vertical, CurtainLayoutSpec spec)
    {
        (BuiltInParameter layout, BuiltInParameter length, BuiltInParameter count) = Parameters(vertical);
        bool done = type.get_Parameter(layout) is { IsReadOnly: false } kind && kind.Set((int)spec.Kind);
        if (done && spec.Kind == CurtainLayoutKind.FixedNumber)
        {
            // The number of divisions is an instance parameter of the wall: ApplyCounts sets it.
            _ = count;
        }
        else if (done && spec.IsDistance)
        {
            done = type.get_Parameter(length) is { IsReadOnly: false } distance && distance.Set(RevitUnits.ToFeet(spec.Value));
        }

        if (!done)
        {
            throw new BimproxyException(
                ErrorCodes.RevitFailure,
                "Revit refused to set the " + (vertical ? "vertical" : "horizontal") + " layout of this curtain wall type.",
                "Edit the layout in Revit, or pick a curtain wall type that exposes its grid layout.");
        }
    }

    private static (BuiltInParameter Layout, BuiltInParameter Length, BuiltInParameter Count) Parameters(bool vertical) =>
        vertical
            ? (BuiltInParameter.SPACING_LAYOUT_VERT, BuiltInParameter.SPACING_LENGTH_VERT, BuiltInParameter.SPACING_NUM_DIVISIONS_VERT)
            : (BuiltInParameter.SPACING_LAYOUT_HORIZ, BuiltInParameter.SPACING_LENGTH_HORIZ, BuiltInParameter.SPACING_NUM_DIVISIONS_HORIZ);
}
