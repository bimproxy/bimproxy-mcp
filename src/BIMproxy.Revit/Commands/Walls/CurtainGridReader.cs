// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Tools.Walls;
using BIMproxy.Core.Content;
using BIMproxy.Core.Geometry;
using BIMproxy.Core.Units;
using BIMproxy.Revit.Compatibility;
using ModelText = BIMproxy.Contracts.Model.ModelText;

namespace BIMproxy.Revit.Commands.Walls;

/// <summary>Reads the grid of a curtain wall as Revit holds it.</summary>
internal static class CurtainGridReader
{
    /// <summary>Counts the panels of a wall without reading them.</summary>
    public static int PanelCount(CurtainWall wall) => wall.Grid.GetPanelIds().Count;

    /// <summary>
    /// Reads the grid. The panels of <paramref name="panelWindow"/> (skip, take) are listed in
    /// row and column order; with no window only the counts are given. Mullions are listed when asked and not above the cap.
    /// </summary>
    public static CurtainGridInfo Read(Document document, CurtainWall wall, ModelTextFactory text, (int Skip, int Take)? panelWindow, bool listMullions)
    {
        List<CurtainLine> lines = wall.ReadLines();
        var verticals = lines.Where(static l => l.IsVertical).Select(static l => l.PositionMetres).ToList();
        var horizontals = lines.Where(static l => !l.IsVertical).Select(static l => l.PositionMetres).ToList();

        List<Element> panels = Elements(document, wall.Grid.GetPanelIds());
        List<Element> mullions = Elements(document, wall.Grid.GetMullionIds());

        var typeNames = new Dictionary<long, ModelText>();
        ModelText NameOf(Element element)
        {
            long typeId = RevitElements.ToInt64(element.GetTypeId());
            if (!typeNames.TryGetValue(typeId, out ModelText name))
            {
                name = text.Create(document.GetElement(element.GetTypeId())?.Name ?? string.Empty, DataClass.Technical);
                typeNames[typeId] = name;
            }

            return name;
        }

        IReadOnlyList<CurtainPanelInfo>? panelPage = null;
        if (panelWindow is { } window)
        {
            panelPage = [.. panels
                .Select(panel =>
                {
                    (int row, int column) = Cell(wall, panel, verticals, horizontals);
                    return (Panel: panel, Row: row, Column: column);
                })
                .OrderBy(static p => p.Row)
                .ThenBy(static p => p.Column)
                .ThenBy(static p => RevitElements.ToInt64(p.Panel.Id))
                .Skip(window.Skip)
                .Take(window.Take)
                .Select(p => new CurtainPanelInfo(
                    RevitElements.ToInt64(p.Panel.Id),
                    RevitElements.ToInt64(p.Panel.GetTypeId()),
                    NameOf(p.Panel),
                    p.Row,
                    p.Column,
                    CurtainWall.IsPinned(p.Panel)))];
        }

        IReadOnlyList<CurtainMullionInfo>? mullionList = null;
        if (listMullions && mullions.Count <= CurtainWallTools.MaxListedMullions)
        {
            (Dictionary<long, List<Mullion>> byLine, _) = wall.MapMullions(lines);
            var lineOf = new Dictionary<long, long>();
            foreach (KeyValuePair<long, List<Mullion>> pair in byLine)
            {
                foreach (Mullion mullion in pair.Value)
                {
                    lineOf[RevitElements.ToInt64(mullion.Id)] = pair.Key;
                }
            }

            mullionList = [.. mullions
                .OrderBy(e => lineOf.TryGetValue(RevitElements.ToInt64(e.Id), out long l) ? l : long.MaxValue)
                .ThenBy(static e => RevitElements.ToInt64(e.Id))
                .Select(e => new CurtainMullionInfo(
                    RevitElements.ToInt64(e.Id),
                    RevitElements.ToInt64(e.GetTypeId()),
                    NameOf(e),
                    lineOf.TryGetValue(RevitElements.ToInt64(e.Id), out long line) ? line : null,
                    CurtainWall.IsPinned(e)))];
        }

        WallType wallType = wall.Wall.WallType;
        return new CurtainGridInfo(
            RevitElements.ToRef(wall.Wall),
            RevitElements.ToInt64(wallType.Id),
            text.Create(wallType.Name, DataClass.Technical),
            Quantities.RoundLength(wall.LengthMetres),
            Quantities.RoundLength(wall.HeightMetres),
            Layout(wall.Wall, vertical: true),
            Layout(wall.Wall, vertical: false),
            [.. lines.Select(static l => new CurtainGridLineInfo(l.Id, l.IsVertical ? CurtainDirections.Vertical : CurtainDirections.Horizontal, Quantities.RoundLength(l.PositionMetres)))],
            panels.Count,
            mullions.Count,
            TypeCounts(panels, NameOf),
            TypeCounts(mullions, NameOf),
            panelPage,
            mullionList);
    }

    private static List<Element> Elements(Document document, IEnumerable<ElementId> ids) =>
        [.. ids.Select(document.GetElement).OfType<Element>()];

    private static CurtainLayoutInfo Layout(Wall wall, bool vertical)
    {
        CurtainLayoutSpec spec = CurtainLayoutSupport.ReadOn(wall, vertical) ?? CurtainLayoutSpec.NoLines;
        return spec.Kind == CurtainLayoutKind.None
            ? new CurtainLayoutInfo(CurtainLayouts.None)
            : new CurtainLayoutInfo(CurtainGridMath.LayoutName(spec.Kind), Quantities.RoundLength(spec.Value));
    }

    private static IReadOnlyList<CurtainTypeCount> TypeCounts(List<Element> elements, System.Func<Element, ModelText> nameOf) =>
        [.. elements
            .GroupBy(static e => RevitElements.ToInt64(e.GetTypeId()))
            .OrderBy(static g => g.Key)
            .Select(g => new CurtainTypeCount(g.Key, nameOf(g.First()), g.Count()))];

    // Row and column of a panel: the lines before the centre of its box, along the wall curve and up from the base.
    private static (int Row, int Column) Cell(CurtainWall wall, Element panel, IReadOnlyList<double> verticals, IReadOnlyList<double> horizontals)
    {
        BoundingBoxXYZ? box = panel.get_BoundingBox(null);
        if (box is null)
        {
            return (0, 0);
        }

        XYZ centre = box.Transform.OfPoint((box.Min + box.Max) / 2.0);
        return (CurtainGridMath.CellIndex(horizontals, wall.AboveBaseMetres(centre)), CurtainGridMath.CellIndex(verticals, wall.AlongMetres(centre)));
    }
}
