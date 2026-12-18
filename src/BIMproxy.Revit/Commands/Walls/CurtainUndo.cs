// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Responses;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.Compatibility;

namespace BIMproxy.Revit.Commands.Walls;

/// <summary>Draws grid lines of a curtain wall by direction and position.</summary>
internal static class CurtainLineWriter
{
    /// <summary>
    /// Adds a line. Revit's U and V do not say which lines are vertical: <paramref name="uIsVertical"/> is an assumption, and the
    /// first line shows it; a wrong one is deleted and drawn again.
    /// </summary>
    public static CurtainGridLine Add(Document document, CurtainWall wall, bool vertical, double positionMetres, ref bool uIsVertical)
    {
        // One point gives both coordinates: the one along the wall for a vertical line, the height for a horizontal one. The other
        // coordinate is taken as far as possible from the lines of the other direction: Revit adds no line where one crosses it already.
        List<CurtainLine> existing = wall.ReadLines();
        XYZ point;
        if (vertical)
        {
            double height = FarthestFraction(existing.Where(static l => !l.IsVertical).Select(static l => l.PositionMetres), wall.HeightMetres);
            point = wall.PointAt(positionMetres, height);
        }
        else
        {
            double along = FarthestFraction(existing.Where(static l => l.IsVertical).Select(static l => l.PositionMetres), wall.LengthMetres);
            point = wall.PointAt(along, positionMetres);
        }

        for (int attempt = 0; attempt < 2; attempt++)
        {
            CurtainGridLine? line = wall.Grid.AddGridLine(vertical == uIsVertical, point, false);
            if (line is null)
            {
                // Revit says nothing: it may be the other kind of line that is drawn along this point.
                uIsVertical = !uIsVertical;
                continue;
            }

            XYZ start = line.FullCurve.GetEndPoint(0);
            XYZ end = line.FullCurve.GetEndPoint(1);
            bool drawnVertical = Math.Abs(end.Z - start.Z) > Math.Sqrt(Math.Pow(end.X - start.X, 2) + Math.Pow(end.Y - start.Y, 2));
            if (drawnVertical == vertical)
            {
                return line;
            }

            _ = document.Delete(line.Id);
            uIsVertical = !uIsVertical;
        }

        throw new BimproxyException(ErrorCodes.RevitFailure, "Revit did not add the grid line.", "Check the position with get_curtain_grid. Nothing was changed.");
    }

    // The point of the span (metres) farthest from the given positions, among a few tries.
    private static double FarthestFraction(IEnumerable<double> positions, double extent)
    {
        List<double> others = [.. positions];
        double best = extent / 2.0;
        double bestDistance = -1.0;
        foreach (double fraction in new[] { 0.5, 0.37, 0.63, 0.25, 0.75, 0.13, 0.87 })
        {
            double candidate = extent * fraction;
            double distance = others.Count == 0 ? double.MaxValue : others.Min(o => Math.Abs(o - candidate));
            if (distance > bestDistance)
            {
                best = candidate;
                bestDistance = distance;
            }
        }

        return best;
    }
}


/// <summary>Takes the snapshot of what a removal takes out, and puts it back on undo.</summary>
internal static class CurtainUndo
{
    private const double LinePositionToleranceMetres = 0.002;
    private const double PointToleranceFeet = 0.05;
    private const double PanelToleranceFeet = 0.3;

    /// <summary>The largest number of panels a snapshot keeps; beyond, a removal is not undone by undo_action.</summary>
    public const int MaxPanels = 2000;

    /// <summary>
    /// Describes the mullions of <paramref name="lines"/> (and, when lines go too, every panel type) before a removal; null when
    /// Revit could not give them back exactly, with the reason in <paramref name="refusal"/>.
    /// </summary>
    public static CurtainRemovalSnapshot? Capture(
        Document document,
        CurtainWall wall,
        IReadOnlyList<CurtainLine> lines,
        bool removesLines,
        out string? refusal)
    {
        refusal = null;
        (Dictionary<long, List<Mullion>> byLine, _) = wall.MapMullions(wall.ReadLines());
        var mullions = new List<CurtainSnapshotMullion>();
        foreach (CurtainLine line in lines)
        {
            if (removesLines && (line.Line.SkippedSegmentCurves is { IsEmpty: false } || line.Line.Lock))
            {
                refusal = "a grid line with removed segments or locked cannot be put back exactly: use Ctrl+Z in Revit";
                return null;
            }

            foreach (Mullion mullion in byLine.TryGetValue(line.Id, out List<Mullion>? found) ? found : [])
            {
                if (mullion.Lockable && mullion.Lock)
                {
                    refusal = "a locked mullion cannot be put back exactly: use Ctrl+Z in Revit";
                    return null;
                }

                XYZ middle = mullion.LocationCurve.Evaluate(0.5, true);
                mullions.Add(new CurtainSnapshotMullion(line.IsVertical, line.PositionMetres, middle.X, middle.Y, middle.Z, RevitElements.ToInt64(mullion.GetTypeId()), mullion.Pinned));
            }
        }

        var panels = new List<CurtainSnapshotPanel>();
        if (removesLines)
        {
            List<Element> all = [.. wall.Grid.GetPanelIds().Select(document.GetElement).OfType<Element>()];
            if (all.Count > MaxPanels || all.Any(static p => p.Pinned))
            {
                refusal = all.Count > MaxPanels
                    ? "more than 2000 panels cannot be put back by undo_action: use Ctrl+Z in Revit"
                    : "pinned panels cannot be put back exactly: use Ctrl+Z in Revit";
                return null;
            }

            foreach (Element panel in all)
            {
                if (panel.get_BoundingBox(null) is { } box)
                {
                    XYZ centre = box.Transform.OfPoint((box.Min + box.Max) / 2.0);
                    panels.Add(new CurtainSnapshotPanel(centre.X, centre.Y, centre.Z, RevitElements.ToInt64(panel.GetTypeId())));
                }
            }
        }

        return new CurtainRemovalSnapshot(
            removesLines ? [.. lines.Select(static l => new CurtainSnapshotLine(l.IsVertical, l.PositionMetres))] : [],
            mullions,
            panels);
    }

    /// <summary>Applies one recorded <see cref="UndoOperationKind.RestoreCurtainGrid"/> operation to the curtain wall.</summary>
    public static void Apply(Document document, Element element, UndoOperation op)
    {
        if (element is not Wall target || CurtainWall.TryOpen(target) is not { } wall)
        {
            throw new BimproxyException(ErrorCodes.RevitFailure, "The curtain wall is not in the model any more.", "Use Ctrl+Z in Revit.");
        }

        CurtainRemovalSnapshot snapshot = CurtainRemovalSnapshot.Decode(op.StringValue ?? string.Empty);
        bool uIsVertical = true;
        foreach (CurtainSnapshotLine line in snapshot.Lines)
        {
            _ = CurtainLineWriter.Add(document, wall, line.Vertical, line.Position, ref uIsVertical);
        }

        if (snapshot.Lines.Count > 0)
        {
            document.Regenerate();
            wall = CurtainWall.TryOpen(target)!;
        }

        RestoreMullions(document, wall, snapshot.Mullions);
        if (snapshot.Panels.Count > 0)
        {
            document.Regenerate();
            RestorePanels(document, CurtainWall.TryOpen(target)!, snapshot.Panels);
        }
    }

    private static void RestoreMullions(Document document, CurtainWall wall, IReadOnlyList<CurtainSnapshotMullion> mullions)
    {
        if (mullions.Count == 0)
        {
            return;
        }

        List<CurtainLine> lines = wall.ReadLines();
        (Dictionary<long, List<Mullion>> byLine, _) = wall.MapMullions(lines);
        foreach (CurtainSnapshotMullion saved in mullions)
        {
            CurtainLine line = lines.FirstOrDefault(l => l.IsVertical == saved.Vertical && Math.Abs(l.PositionMetres - saved.LinePosition) <= LinePositionToleranceMetres)
                ?? throw new BimproxyException(ErrorCodes.RevitFailure, "A grid line of the removed mullions is not on the wall.", "Use Ctrl+Z in Revit.");
            var type = document.GetElement(new ElementId(saved.TypeId)) as MullionType
                ?? throw new BimproxyException(ErrorCodes.RevitFailure, "A mullion type of the removed mullions is not in the model.", "Use Ctrl+Z in Revit.");
            var middle = new XYZ(saved.X, saved.Y, saved.Z);

            // A mullion Revit already put on that segment changes type; a missing one is added on that segment alone.
            Mullion? existing = byLine[line.Id].FirstOrDefault(m => m.LocationCurve.Distance(middle) <= PointToleranceFeet);
            Mullion? restored = existing;
            if (existing is not null)
            {
                if (existing.GetTypeId() != type.Id)
                {
                    existing.MullionType = type;
                }
            }
            else
            {
                Curve segment = SegmentNear(line.Line, middle)
                    ?? throw new BimproxyException(ErrorCodes.RevitFailure, "A segment of the removed mullions is not on the grid line.", "Use Ctrl+Z in Revit.");
                ElementId? id = CurtainWall.IdsOf(line.Line.AddMullions(segment, type, true)).FirstOrDefault();
                restored = id is null ? null : document.GetElement(id) as Mullion;
            }

            if (saved.Pinned && restored is not null)
            {
                restored.Pinned = true;
            }
        }
    }

    private static void RestorePanels(Document document, CurtainWall wall, IReadOnlyList<CurtainSnapshotPanel> saved)
    {
        foreach (ElementId id in wall.Grid.GetPanelIds().ToList())
        {
            if (document.GetElement(id) is not { } panel || panel.get_BoundingBox(null) is not { } box)
            {
                continue;
            }

            XYZ centre = box.Transform.OfPoint((box.Min + box.Max) / 2.0);
            CurtainSnapshotPanel? match = saved
                .Select(s => (Panel: s, Distance: new XYZ(s.X, s.Y, s.Z).DistanceTo(centre)))
                .Where(static m => m.Distance <= PanelToleranceFeet)
                .OrderBy(static m => m.Distance)
                .Select(static m => m.Panel)
                .FirstOrDefault();
            if (match is not null && match.TypeId != RevitElements.ToInt64(panel.GetTypeId())
                && document.GetElement(new ElementId(match.TypeId)) is ElementType type)
            {
                _ = wall.Grid.ChangePanelType(panel, type);
            }
        }
    }

    private static Curve? SegmentNear(CurtainGridLine line, XYZ point)
    {
        Curve? best = null;
        double distance = PointToleranceFeet;
        foreach (Curve segment in line.ExistingSegmentCurves)
        {
            double d = segment.Distance(point);
            if (d <= distance)
            {
                best = segment;
                distance = d;
            }
        }

        return best;
    }
}
