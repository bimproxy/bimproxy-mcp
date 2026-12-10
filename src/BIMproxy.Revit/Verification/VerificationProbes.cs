// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Core.Analysis;
using BIMproxy.Core.Content;
using BIMproxy.Core.Rules;
using BIMproxy.Core.Verification;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.Commands.Analysis;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Geometry;

namespace BIMproxy.Revit.Verification;

/// <summary>
/// Reads, in Revit, the facts of the elements one write touched and of their close neighbours, and of nothing else (ADR 0031
/// section 6). Reads only: never opens a transaction, never changes the model, never throws.
/// </summary>
internal sealed class VerificationProbes
{
    // The categories qa_check (without_level) treats as level-based.
    private static readonly HashSet<BuiltInCategory> LevelBasedCategories =
    [
        BuiltInCategory.OST_Walls, BuiltInCategory.OST_Doors, BuiltInCategory.OST_Windows, BuiltInCategory.OST_Floors,
        BuiltInCategory.OST_Ceilings, BuiltInCategory.OST_Roofs, BuiltInCategory.OST_Rooms, BuiltInCategory.OST_Furniture,
        BuiltInCategory.OST_StructuralColumns, BuiltInCategory.OST_Columns, BuiltInCategory.OST_Stairs, BuiltInCategory.OST_GenericModel,
    ];

    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    public VerificationProbes(ModelTextFactory text) => _text = text ?? throw new ArgumentNullException(nameof(text));

    /// <summary>Gets the exceptions of the last <see cref="Read"/> (type and Revit message, never model text)</summary>
    internal IReadOnlyList<string> LastProblems { get; private set; } = [];

    /// <summary>Gets the time at the end of each phase of the last <see cref="Read"/>, from its start.</summary>
    internal IReadOnlyList<string> LastPhases { get; private set; } = [];

    /// <summary>
    /// Reads the facts of one write. Never throws: what could not be read is skipped, and a failure is a <c>probe_failed</c>
    /// fact.
    /// </summary>
    public VerificationFacts Read(
        Document document,
        WriteChangeSnapshot snapshot,
        IReadOnlyList<LastWriteFailure> failures,
        ProbeDeadline deadline,
        int sampleSize = ProbeLimits.SampleSize,
        PracticeCharter? charter = null)
    {
        var facts = new FactsBuilder { Charter = charter };
#pragma warning disable CA1031 // Revit boundary: the verification informs and never fails the write (ADR 0031 section 2)
        try
        {
            ReadWarnings(failures, facts);
        }
        catch (Exception exception)
        {
            facts.Problems.Add(Describe(exception));
            facts.Samples.Add(new SampleFact(WriteCheckSkipReasons.ProbeFailed, WriteCheckCodes.RevitWarning, 0, 0));
        }

        try
        {
            if (document is null || snapshot is null || deadline is null)
            {
                throw new ArgumentNullException(document is null ? nameof(document) : snapshot is null ? nameof(snapshot) : nameof(deadline));
            }

            ReadElements(document, snapshot, deadline, Math.Max(1, sampleSize), facts, charter);
        }
        catch (Exception exception)
        {
            facts.Problems.Add(Describe(exception));
            facts.Samples.Add(new SampleFact(WriteCheckSkipReasons.ProbeFailed, null, 0, 0));
        }
#pragma warning restore CA1031

        LastProblems = [.. facts.Problems];
        LastPhases = [.. facts.Phases];
        return facts.Build();
    }

    private static void ReadElements(Document document, WriteChangeSnapshot snapshot, ProbeDeadline deadline, int sampleSize, FactsBuilder facts, PracticeCharter? charter)
    {
        TouchedSample sample = TouchedSample.Create(snapshot.Created.Select(r => r.Id), snapshot.Modified.Select(r => r.Id), sampleSize);
        if (sample.Total == 0)
        {
            return;
        }

        if (sample.IsSampled)
        {
            facts.Samples.Add(new SampleFact(WriteCheckSkipReasons.Sampled, null, sample.Ids.Count, sample.Total));
        }

        // Every touched element, sampled or not, is excluded from the neighbours.
        var touched = new HashSet<long>(snapshot.Created.Select(r => r.Id).Concat(snapshot.Modified.Select(r => r.Id)));
        Transform toProject = AnalysisSupport.InternalToProject(document);

        // The charter looks at the elements the write created and at those whose type it changed (ADR 0034).
        HashSet<long>? typeChecked = charter is null
            ? null
            : new HashSet<long>(snapshot.Created.Select(r => r.Id).Concat(snapshot.Changes.Where(c => c.Field == "type").Select(c => c.ElementId)));
        var probes = new List<(Element Element, Category Category, ProbeBox Box)>();
        foreach (long id in sample.Ids)
        {
            if (deadline.IsPassed)
            {
                facts.Samples.Add(new SampleFact(WriteCheckSkipReasons.TimeBudget, null, facts.ExaminedCount, sample.Ids.Count));
                return;
            }

            Element? element = document.GetElement(new ElementId(id));
            if (element is null || !element.IsValidObject || element is ElementType)
            {
                continue;
            }

            facts.ExaminedCount++;
            ReadTouched(element, toProject, facts);
            if (typeChecked is not null && typeChecked.Contains(id))
            {
                ReadType(document, element, facts);
            }

            if (element.Category is { CategoryType: CategoryType.Model } category && BoxOf(element) is { } box)
            {
                probes.Add((element, category, box));
            }
        }

        facts.Phases.Add("touched " + Milliseconds(deadline));
        if (facts.TouchedWalls.Count > 0)
        {
            ReadGrids(document, toProject, facts);
        }

        facts.Phases.Add("grids " + Milliseconds(deadline));
        ReadNeighbours(document, probes, touched, toProject, deadline, facts);
        facts.Phases.Add("neighbours " + Milliseconds(deadline));
    }

    private static void ReadType(Document document, Element element, FactsBuilder facts)
    {
        if (element.Category is { } category && document.GetElement(element.GetTypeId()) is ElementType type)
        {
            facts.TouchedTypes.Add(new TypedElementFact(RevitElements.ToInt64(element.Id), category.BuiltInCategory.ToString(), category.Name, type.Name));
        }
    }

    private static void ReadTouched(Element element, Transform toProject, FactsBuilder facts)
    {
        long id = RevitElements.ToInt64(element.Id);
        Category? category = element.Category;
        if (element is Wall wall && ReadWall(wall, toProject) is { } wallFact)
        {
            facts.TouchedWalls.Add(wallFact);
        }

        // Room: SpatialElement.Location and SpatialElement.Area.
        if (element is Room room)
        {
            bool placed = room.Location is not null;
            facts.TouchedRooms.Add(new RoomFact(id, placed, placed ? SquareMetres(room.Area) : 0));
        }

        BuiltInCategory builtIn = category?.BuiltInCategory ?? BuiltInCategory.INVALID;
        if (element is FamilyInstance instance && (builtIn == BuiltInCategory.OST_Doors || builtIn == BuiltInCategory.OST_Windows))
        {
            // FamilyInstance.Host: null when the instance has no host.
            facts.TouchedHosted.Add(new HostedFact(id, instance.Host is not null));
        }

        // Same test as qa_check without_level: a hosted instance takes its level from its host.
        if (LevelBasedCategories.Contains(builtIn) && !element.ViewSpecific)
        {
            bool hasLevel = element.LevelId != ElementId.InvalidElementId || element is FamilyInstance { Host: not null };
            facts.TouchedLevelBased.Add(new LevelBasedFact(id, hasLevel));
        }

        if (category is { CategoryType: CategoryType.Model } && Candidate(element, category, toProject, facts) is { } candidate)
        {
            facts.TouchedDuplicateCandidates.Add(candidate);
        }
    }

    /// <summary>Neighbours: one collector per category of the touched elements.</summary>
    private static void ReadNeighbours(
        Document document,
        List<(Element Element, Category Category, ProbeBox Box)> probes,
        HashSet<long> touched,
        Transform toProject,
        ProbeDeadline deadline,
        FactsBuilder facts)
    {
        double margin = AnalysisSupport.Feet(ProbeLimits.NeighbourMarginMetres);
        var straightWalls = new HashSet<long>(facts.TouchedWalls.Where(w => w.IsStraight).Select(w => w.Id));
        var seen = new HashSet<long>();
        foreach (IGrouping<long, (Element Element, Category Category, ProbeBox Box)> group in probes.GroupBy(p => RevitElements.ToInt64(p.Category.Id)))
        {
            List<(ProbeBox Box, bool AroundStraightWall)> boxes = group
                .Select(p => (Box: p.Box.EnlargedInPlan(margin), AroundStraightWall: straightWalls.Contains(RevitElements.ToInt64(p.Element.Id))))
                .Where(b => b.Box.IsValid)
                .ToList();
            if (boxes.Count == 0 || ProbeBox.Union(boxes.Select(b => b.Box)) is not { } union)
            {
                continue;
            }

            if (deadline.IsPassed)
            {
                facts.Samples.Add(new SampleFact(WriteCheckSkipReasons.TimeBudget, null, 0, 0));
                return;
            }

            // Outline(XYZ, XYZ), BoundingBoxIntersectsFilter(Outline), ElementCategoryFilter(ElementId)
            Category category = group.First().Category;
            using var outline = new Outline(new XYZ(union.MinX, union.MinY, union.MinZ), new XYZ(union.MaxX, union.MaxY, union.MaxZ));
            using var boxFilter = new BoundingBoxIntersectsFilter(outline);
            using var categoryFilter = new ElementCategoryFilter(category.Id);
            using var collector = new FilteredElementCollector(document);
            foreach (Element other in collector.WherePasses(categoryFilter).WherePasses(boxFilter).WhereElementIsNotElementType())
            {
                long otherId = RevitElements.ToInt64(other.Id);
                if (touched.Contains(otherId) || !seen.Add(otherId) || BoxOf(other) is not { } otherBox)
                {
                    continue;
                }

                if (deadline.IsPassed)
                {
                    facts.Samples.Add(new SampleFact(WriteCheckSkipReasons.TimeBudget, null, 0, 0));
                    return;
                }

                bool near = false;
                bool nearStraightWall = false;
                foreach ((ProbeBox box, bool aroundStraightWall) in boxes)
                {
                    if (box.Intersects(otherBox))
                    {
                        near = true;
                        nearStraightWall |= aroundStraightWall;
                        if (nearStraightWall)
                        {
                            break;
                        }
                    }
                }

                if (!near)
                {
                    continue;
                }

                // Neighbour walls: only around a touched straight wall (the wall rules ignore curved ones).
                if (nearStraightWall && other is Wall otherWall && ReadWall(otherWall, toProject) is { } wallFact)
                {
                    facts.NeighbourWalls.Add(wallFact);
                }

                if (Candidate(other, category, toProject, facts) is { } candidate)
                {
                    facts.NeighbourDuplicateCandidates.Add(candidate);
                }
            }
        }
    }

    private static void ReadGrids(Document document, Transform toProject, FactsBuilder facts)
    {
        using var collector = new FilteredElementCollector(document);
        foreach (Grid grid in collector.OfClass(typeof(Grid)).Cast<Grid>())
        {
            if (grid.IsCurved || grid.Curve is not Line line)
            {
                continue;
            }

            XYZ direction = toProject.OfVector(line.Direction);
            double length = Math.Sqrt((direction.X * direction.X) + (direction.Y * direction.Y));
            if (length > 1e-9)
            {
                facts.Grids.Add(new GridFact(RevitElements.ToInt64(grid.Id), direction.X / length, direction.Y / length));
            }
        }
    }

    /// <summary>Reads one wall; null when it has no bound location curve.</summary>
    private static WallFact? ReadWall(Wall wall, Transform toProject)
    {
        // Element.Location as LocationCurve, LocationCurve.Curve, Curve.IsBound.
        if (wall.Location is not LocationCurve location || location.Curve is not { IsBound: true } curve)
        {
            return null;
        }

        long id = RevitElements.ToInt64(wall.Id);
        ElementId typeElementId = wall.GetTypeId();
        long typeId = typeElementId == ElementId.InvalidElementId ? 0 : RevitElements.ToInt64(typeElementId);
        long levelId = wall.LevelId == ElementId.InvalidElementId ? 0 : RevitElements.ToInt64(wall.LevelId);
        double thickness = Metres(wall.Width);
        if (curve is not Line)
        {
            return new WallFact(id, typeId, levelId, 0, 0, 0, 0, 0, 0, thickness, false, false, false);
        }

        XYZ start = toProject.OfPoint(curve.GetEndPoint(0));
        XYZ end = toProject.OfPoint(curve.GetEndPoint(1));
        (double baseZ, double topZ) = Heights(wall, start, toProject);
        return new WallFact(
            id,
            typeId,
            levelId,
            Metres(start.X),
            Metres(start.Y),
            Metres(end.X),
            Metres(end.Y),
            baseZ,
            topZ,
            thickness,
            true,
            IsJoined(location, 0, wall.Id),
            IsJoined(location, 1, wall.Id));
    }

    private static (double Base, double Top) Heights(Wall wall, XYZ startInProject, Transform toProject)
    {
        if (BoxOf(wall) is { IsValid: true } box)
        {
            return (Metres(toProject.OfPoint(new XYZ(box.MinX, box.MinY, box.MinZ)).Z), Metres(toProject.OfPoint(new XYZ(box.MaxX, box.MaxY, box.MaxZ)).Z));
        }

        double height = wall.get_Parameter(BuiltInParameter.WALL_USER_HEIGHT_PARAM)?.AsDouble() ?? 0;
        return (Metres(startInProject.Z), Metres(startInProject.Z + height));
    }

    private static bool IsJoined(LocationCurve location, int end, ElementId self)
    {
        // LocationCurve.ElementsAtJoin(int) (get_ElementsAtJoin): the elements joined at this end.
        using ElementArray joined = location.get_ElementsAtJoin(end);
        foreach (Element other in joined)
        {
            if (other is not null && other.Id != self)
            {
                return true;
            }
        }

        return false;
    }

    private static ProbeBox? BoxOf(Element element) =>
        AnalysisSupport.GetBox(element) is { } box ? new ProbeBox(box.MinX, box.MinY, box.MinZ, box.MaxX, box.MaxY, box.MaxZ) : null;

    /// <summary>The duplicate candidate exactly as find_duplicates builds it.</summary>
    private static DuplicateCandidate? Candidate(Element element, Category category, Transform toProject, FactsBuilder facts)
    {
        // Rooms, areas and spaces: LocationPoint.Rotation throws for them ("not supported for the Element")
        if (element is SpatialElement)
        {
            return null;
        }

        DuplicateCandidate? built;
        try
        {
            built = FindDuplicatesHandler.Candidate(element, category);
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException exception)
        {
            // An element Revit cannot describe (for example a property that does not apply to it) is skipped.
            facts.Problems.Add(Describe(exception));
            return null;
        }

        if (built is not { } c)
        {
            return null;
        }

        XYZ p1 = toProject.OfPoint(new XYZ(c.X1, c.Y1, c.Z1));
        if (!c.IsCurve)
        {
            // The project frame is a translation: a rotation around Z is unchanged.
            return c with { X1 = Metres(p1.X), Y1 = Metres(p1.Y), Z1 = Metres(p1.Z) };
        }

        XYZ p2 = toProject.OfPoint(new XYZ(c.X2, c.Y2, c.Z2));
        return c with { X1 = Metres(p1.X), Y1 = Metres(p1.Y), Z1 = Metres(p1.Z), X2 = Metres(p2.X), Y2 = Metres(p2.Y), Z2 = Metres(p2.Z) };
    }

    private static string Milliseconds(ProbeDeadline deadline) =>
        deadline.Elapsed.TotalMilliseconds.ToString("F1", System.Globalization.CultureInfo.InvariantCulture) + " ms";

    private static string Describe(Exception exception) => exception.GetType().FullName + ": " + exception.Message;

    private void ReadWarnings(IReadOnlyList<LastWriteFailure>? failures, FactsBuilder facts)
    {
        foreach (LastWriteFailure failure in failures ?? Array.Empty<LastWriteFailure>())
        {
            // Same data class as qa_check last_write: the text is Revit's, and may embed element or family names.
            facts.Warnings.Add(new RevitWarningFact(failure.Severity, [.. failure.ElementIds], _text.Create(failure.Description, DataClass.FreeText)));
        }
    }

    // Not rounded: the rules compare angles of 0.01 degree.
    private static double Metres(double feet) => RevitUnits.ToMetres(feet);

    private static double SquareMetres(double squareFeet)
    {
        double metresPerFoot = RevitUnits.ToMetres(1.0);
        return squareFeet * metresPerFoot * metresPerFoot;
    }

    private sealed class FactsBuilder
    {
        public List<WallFact> TouchedWalls { get; } = [];

        public List<WallFact> NeighbourWalls { get; } = [];

        public List<GridFact> Grids { get; } = [];

        public List<RoomFact> TouchedRooms { get; } = [];

        public List<HostedFact> TouchedHosted { get; } = [];

        public List<LevelBasedFact> TouchedLevelBased { get; } = [];

        public List<DuplicateCandidate> TouchedDuplicateCandidates { get; } = [];

        public List<DuplicateCandidate> NeighbourDuplicateCandidates { get; } = [];

        public List<RevitWarningFact> Warnings { get; } = [];

        public List<SampleFact> Samples { get; } = [];

        public List<TypedElementFact> TouchedTypes { get; } = [];

        public PracticeCharter? Charter { get; init; }

        public int ExaminedCount { get; set; }

        public List<string> Problems { get; } = [];

        public List<string> Phases { get; } = [];

        public VerificationFacts Build() => new(
            [.. TouchedWalls],
            [.. NeighbourWalls.OrderBy(w => w.Id)],
            [.. Grids],
            [.. TouchedRooms],
            [.. TouchedHosted],
            [.. TouchedLevelBased],
            [.. TouchedDuplicateCandidates],
            [.. NeighbourDuplicateCandidates.OrderBy(c => c.Id)],
            [.. Warnings],
            [.. Samples],
            ExaminedCount)
        {
            TouchedTypes = [.. TouchedTypes],
            Charter = Charter,
        };
    }
}
