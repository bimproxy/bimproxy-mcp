// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Architecture;
using BIMproxy.Contracts.Tools.Elements;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Geometry;
using BIMproxy.Core.Privacy;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.Commands.Elements;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Geometry;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Architecture;

/// <summary>
/// Handler for <c>edit_sketch</c> (architecture, Write): replaces the loops of the sketch of a floor, a ceiling, a footprint roof
/// or a profile wall in place, and says what stayed attached.
/// </summary>
public sealed class EditSketchHandler : RevitWriteHandler<EditSketchRequest, EditSketchResult>
{
    private const string NotApplied = "value_not_applied";

    // Two ends closer than this are the same end: an edge that did not change keeps its slope (1 mm).
    private static readonly double SameEndFeet = RevitUnits.ToFeet(0.001);

    /// <summary>Initializes a new instance.</summary>
    public EditSketchHandler(ToolHandlerServices services)
        : base(services)
    {
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => EditSketchTool.Descriptor;

    /// <inheritdoc />
    protected override JsonTypeInfo<EditSketchRequest> RequestTypeInfo => ContractsJsonContext.Default.EditSketchRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<WriteResult<EditSketchResult>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseWriteResultEditSketchResult;

    /// <inheritdoc />
    protected override UnitsInfo? Units => UnitsInfo.MetresProject;

    // A dry run does the edit and rolls it back: the call fails rather than say the sketch is untouched when it is not.
    /// <inheritdoc />
    protected override bool RequiresVerifiedRollback(WriteContext<EditSketchRequest> context) => context.IsDryRun;

    /// <inheritdoc />
    protected override WritePlan Plan(WriteContext<EditSketchRequest> context)
    {
        if (context.IsInBatch)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "edit_sketch cannot run as a step of execute_batch: Revit starts a sketch edit outside any transaction.",
                "Call edit_sketch on its own.");
        }

        Document document = context.Document.Document;
        Prepared prepared = Prepare(document, context.Request);
        string summary = string.Format(CultureInfo.InvariantCulture, "Replace the sketch of 1 {0} with {1} loop(s), {2} edges in the outer loop.", prepared.Noun, prepared.Loops.Count, prepared.Loops[0].Count);
        long id = RevitElements.ToInt64(prepared.Element.Id);

        // A roof Revit cannot edit in place is made again and the old one deleted, with everything it hosts.
        if (prepared.Element is FootPrintRoof && !RoofReplacer.CanEditInPlace(document, prepared.Element))
        {
            int dependents = HostedDependents(prepared.Element).Count;
            return new WritePlan(
                CreateCount: 1,
                ModifyCount: 0,
                DeleteCount: 1 + dependents,
                DeletedKinds: DeletedElementKinds.None,
                Summary: summary + " Revit cannot edit this roof in place: it is made again and the old roof is deleted with the " + dependents.ToString(CultureInfo.InvariantCulture) + " element(s) it carries.",
                AlwaysConfirm: true,
                OwnDeleteCount: context.CountOwn([id]));
        }

        return new WritePlan(
            CreateCount: 0,
            ModifyCount: 1,
            DeleteCount: 0,
            DeletedKinds: DeletedElementKinds.None,
            Summary: summary,
            OwnModifyCount: context.CountOwn([id]));
    }

    /// <inheritdoc />
    protected override EditSketchResult Apply(WriteContext<EditSketchRequest> context)
    {
        Document document = context.Document.Document;
        Prepared prepared = Prepare(document, context.Request);
        Element element = prepared.Element;
        context.EnsureEditable(element);

        double? areaBefore = Area(element);
        HashSet<long> before = ReadAttached(document, element);

        if (element is FootPrintRoof footprint && !RoofReplacer.CanEditInPlace(document, element))
        {
            return Replace(context, prepared, footprint, areaBefore, before);
        }

        // Undo puts these loops back, with the slope of every roof edge.
        context.RecordUndoOperation(new UndoOperation(
            RevitElements.ToInt64(element.Id),
            element.UniqueId,
            UndoOperationKind.RestoreSketch,
            StringValue: SketchWriter.Store(prepared.Old)));

        SketchWriter.Replace(context, "BIMproxy: edit sketch", element, prepared.Loops, prepared.States);

        Element edited = document.GetElement(element.Id) ?? throw new BimproxyException(ErrorCodes.RevitFailure, "Revit deleted the element while its sketch was edited.", "Check the new outline, or edit the sketch in Revit.");
        context.RecordModified(edited);
        WarnSlopes(context, edited, prepared);

        HashSet<long> after = ReadAttached(document, edited);
        var kept = before.Where(after.Contains).OrderBy(static id => id).ToList();
        WarnLost(context, before.Where(id => !after.Contains(id)).OrderBy(static id => id).ToList());

        SketchItem sketch = GetSketchHandler.ToItem(
            edited,
            SketchReader.Read(document, edited),
            CoordinateFrameResolver.Resolve(document, CoordinateFrames.Project, context.Egress.Level));
        return new EditSketchResult(sketch, areaBefore, Area(edited), kept.Take(EditSketchLimits.MaxKept).ToList());
    }

    // Revit does not let the sketch of this roof be edited: a roof with the new outline, the same type, level, offset, slopes and
    // writable parameters is made, the walls attached to the old one are attached to it, and the old one is deleted.
    private static EditSketchResult Replace(WriteContext<EditSketchRequest> context, Prepared prepared, FootPrintRoof old, double? areaBefore, HashSet<long> before)
    {
        Document document = context.Document.Document;
        long oldId = RevitElements.ToInt64(old.Id);
        string snapshot = RoofReplacer.Capture(document, old, prepared.Old);
        HashSet<long> hostedBefore = before;
        HashSet<long> dependents = HostedDependents(old);

        FootPrintRoof replacement = context.Transaction("BIMproxy: replace roof", () =>
        {
            FootPrintRoof created = RoofReplacer.CreateLike(document, old, snapshot, prepared.Loops, prepared.States!);
            _ = document.Delete(old.Id);
            return created;
        });
        context.RecordCreated(replacement);

        // Undo makes the old roof again from this snapshot and deletes the new one with the created elements.
        context.RecordUndoOperation(new UndoOperation(
            RevitElements.ToInt64(replacement.Id),
            replacement.UniqueId,
            UndoOperationKind.RecreateRoof,
            StringValue: snapshot));
        context.Warn(
            EditSketchTool.ElementReplacedWarningCode,
            string.Format(
                CultureInfo.InvariantCulture,
                "Revit does not let this roof's sketch be edited in place: roof {0} was made again as roof {1} with the same type, level, parameters and slopes, and deleted.",
                oldId,
                RevitElements.ToInt64(replacement.Id)));
        WarnSlopes(context, replacement, prepared);

        HashSet<long> after = ReadAttached(document, replacement);
        var kept = hostedBefore.Where(after.Contains).OrderBy(static id => id).ToList();
        var lost = new HashSet<long>(hostedBefore.Where(id => !after.Contains(id)));
        lost.UnionWith(dependents.Where(id => document.GetElement(new ElementId(id)) is null));
        WarnLost(context, lost.OrderBy(static id => id).ToList());

        SketchItem sketch = GetSketchHandler.ToItem(
            replacement,
            SketchReader.Read(document, replacement),
            CoordinateFrameResolver.Resolve(document, CoordinateFrames.Project, context.Egress.Level));
        return new EditSketchResult(sketch, areaBefore, Area(replacement), kept.Take(EditSketchLimits.MaxKept).ToList(), new ElementReplacement(oldId, RevitElements.ToInt64(replacement.Id)));
    }

    private static Prepared Prepare(Document document, EditSketchRequest request)
    {
        if (request.Id <= 0 || document.GetElement(new ElementId(request.Id)) is not { } element)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'id' is not an element of this document.",
                "Use query_elements to find the floor, ceiling, roof or wall.",
                ErrorDetails.Technical(("id", request.Id.ToString(CultureInfo.InvariantCulture))));
        }

        (SketchEditTarget target, string noun) = element switch
        {
            FootPrintRoof => (SketchEditTarget.FootprintRoof, "roof"),
            Floor => (SketchEditTarget.Outline, "floor"),
            Ceiling => (SketchEditTarget.Outline, "ceiling"),
            Wall => (SketchEditTarget.WallProfile, "wall"),
            _ => throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "edit_sketch redraws floors, ceilings, footprint roofs and walls with an edited profile; this element is none of them.",
                "Delete and recreate it with its own create tool, or edit it in Revit."),
        };

        SketchEditRules.CheckArguments(request, target);

        SketchContent old = SketchReader.Read(document, element).Content
            ?? throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                target == SketchEditTarget.WallProfile
                    ? "This wall has no edited profile: only a wall made with a 'profile' can be redrawn."
                    : "This element has no sketch to edit.",
                target == SketchEditTarget.WallProfile
                    ? "Create the wall again with create_wall and a 'profile'."
                    : "Use get_sketch to see whether the element has a sketch.");
        if (SketchWriter.FindUnsupportedCurve(old) is not null)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "The sketch has a curve that is neither a line nor an arc (a spline or an ellipse): BIMproxy could not put it back on undo.",
                "Edit this sketch in Revit.");
        }

        return target == SketchEditTarget.WallProfile
            ? PrepareWall(document, request, (Wall)element, old)
            : PrepareOutline(document, request, element, target, noun, old);
    }

    private static Prepared PrepareOutline(Document document, EditSketchRequest request, Element element, SketchEditTarget target, string noun, SketchContent old)
    {
        if (request.Holes is { Count: > OutlineValidator.MaxHoles })
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'holes' accepts at most " + OutlineValidator.MaxHoles.ToString(CultureInfo.InvariantCulture) + " holes.",
                "Merge or drop holes, or split the element.");
        }

        double minSegmentMetres = UnitUtils.ConvertFromInternalUnits(document.Application.ShortCurveTolerance, UnitTypeId.Meters);
        Transform projectToInternal = CoordinateFrameResolver.Resolve(document, CoordinateFrames.Project).InternalToFrame.Inverse;

        // The new loops lie in the plane of the sketch Revit holds.
        double elevation = old.Plane?.Origin.Z ?? (old.LevelId is { } levelId && document.GetElement(levelId) is Level level ? level.Elevation : 0);
        OutlineSupport.Loop outer = OutlineSupport.FromPoints(request.Outline!, request.Arcs, minSegmentMetres, projectToInternal, elevation, "outline");
        (IReadOnlyList<IReadOnlyList<Curve>> loops, bool outerReversed) = OutlineSupport.WithHoles(outer, request.Holes, minSegmentMetres, projectToInternal, elevation);

        IReadOnlyList<RoofEdgePlan> plan = target == SketchEditTarget.FootprintRoof ? SketchEditRules.PlanSlopes(request.Edges, loops[0].Count) : [];
        IReadOnlyList<IReadOnlyList<RoofEdgeState?>>? states = target == SketchEditTarget.FootprintRoof ? RoofStates(old, loops, outerReversed, plan) : null;
        return new Prepared(element, noun, old, loops, states, plan, outerReversed);
    }

    private static Prepared PrepareWall(Document document, EditSketchRequest request, Wall wall, SketchContent old)
    {
        if (wall.Location is not LocationCurve { Curve: Line line })
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Only a straight wall can be redrawn with a 'profile'.",
                "Edit the profile of a curved wall in Revit.");
        }

        double toleranceMetres = UnitUtils.ConvertFromInternalUnits(document.Application.ShortCurveTolerance, UnitTypeId.Meters);
        IReadOnlyList<Point2D> profile = SketchEditRules.ReadWallProfile(request.Profile, RevitUnits.ToMetres(line.Length), toleranceMetres);

        // [along, up]: along the location line from its start, up from the base level plus the base offset.
        XYZ start = line.GetEndPoint(0);
        XYZ direction = new XYZ(line.Direction.X, line.Direction.Y, 0).Normalize();
        ElementId baseLevelId = wall.get_Parameter(BuiltInParameter.WALL_BASE_CONSTRAINT)?.AsElementId() ?? ElementId.InvalidElementId;
        double baseElevation = document.GetElement(baseLevelId) is Level baseLevel ? baseLevel.Elevation : start.Z;
        double baseZ = baseElevation + (wall.get_Parameter(BuiltInParameter.WALL_BASE_OFFSET)?.AsDouble() ?? 0);

        List<XYZ> corners =
        [
            .. profile.Select(p => new XYZ(
                start.X + (direction.X * RevitUnits.ToFeet(p.X)),
                start.Y + (direction.Y * RevitUnits.ToFeet(p.X)),
                baseZ + RevitUnits.ToFeet(p.Y))),
        ];
        var curves = new List<Curve>(corners.Count);
        for (int i = 0; i < corners.Count; i++)
        {
            curves.Add(Line.CreateBound(corners[i], corners[(i + 1) % corners.Count]));
        }

        return new Prepared(wall, "wall", old, [curves], null, [], false);
    }

    // The slope state of each edge of the new outer loop; a hole has none.
    private static List<IReadOnlyList<RoofEdgeState?>> RoofStates(
        SketchContent old,
        IReadOnlyList<IReadOnlyList<Curve>> loops,
        bool outerReversed,
        IReadOnlyList<RoofEdgePlan> plan)
    {
        IReadOnlyList<SketchEdge> oldOuter = old.Loops[0];
        IReadOnlyList<EdgeMatch> matches = SketchEditRules.MatchEdges([.. oldOuter.Select(e => Shape(e.Curve))], [.. loops[0].Select(Shape)], SameEndFeet);
        Dictionary<int, RoofEdgePlan> named = plan.ToDictionary(p => CurveIndex(p.Segment, loops[0].Count, outerReversed));

        var outer = new List<RoofEdgeState?>(loops[0].Count);
        for (int i = 0; i < loops[0].Count; i++)
        {
            if (named.TryGetValue(i, out RoofEdgePlan? edge))
            {
                outer.Add(new RoofEdgeState(edge.SlopeDegrees > 0, RoofRules.ToRatio(edge.SlopeDegrees), null));
            }
            else if (matches[i].OldIndex is { } j)
            {
                SketchEdge from = oldOuter[j];
                outer.Add(new RoofEdgeState(from.DefinesSlope == true, from.SlopeRatio ?? 0, matches[i].Unchanged ? from.OverhangFeet : null));
            }
            else
            {
                outer.Add(null);
            }
        }

        var states = new List<IReadOnlyList<RoofEdgeState?>>(loops.Count) { outer };
        states.AddRange(loops.Skip(1).Select(static hole => (IReadOnlyList<RoofEdgeState?>)new RoofEdgeState?[hole.Count]));
        return states;
    }

    private static EdgeShape Shape(Curve curve)
    {
        XYZ a = curve.GetEndPoint(0);
        XYZ b = curve.GetEndPoint(1);
        XYZ m = curve.Evaluate(0.5, true);
        return new EdgeShape(new Point2D(a.X, a.Y), new Point2D(b.X, b.Y), new Point2D(m.X, m.Y), curve is Arc);
    }

    // The outer loop may run the other way from the request: the curve index follows the segment number.
    private static int CurveIndex(int segment, int count, bool reversed) => reversed ? count - segment : segment - 1;

    // What was asked of the edges, and the edges that lost the slope they had because they replace no edge.
    private static void WarnSlopes(WriteContext<EditSketchRequest> context, Element edited, Prepared prepared)
    {
        if (edited is not FootPrintRoof roof || prepared.States is null)
        {
            return;
        }

        var held = new List<(XYZ Middle, bool Defines, double Ratio)>();
        foreach (ModelCurveArray profile in roof.GetProfiles())
        {
            foreach (ModelCurve edge in profile)
            {
                bool defines = roof.get_DefinesSlope(edge);
                held.Add((edge.GeometryCurve.Evaluate(0.5, true), defines, defines ? roof.get_SlopeAngle(edge) : 0));
            }
        }

        int count = prepared.Loops[0].Count;
        foreach (RoofEdgePlan asked in prepared.Slopes)
        {
            XYZ middle = prepared.Loops[0][CurveIndex(asked.Segment, count, prepared.OuterReversed)].Evaluate(0.5, true);
            (XYZ _, bool defines, double ratio) = held.OrderBy(h => PlanDistance(h.Middle, middle)).First();
            double got = defines ? RoofRules.FromRatio(ratio) : 0;
            if (Math.Abs(got - asked.SlopeDegrees) > RoofRules.SlopeToleranceDegrees)
            {
                context.Warn(
                    NotApplied,
                    string.Format(CultureInfo.InvariantCulture, "edges: a slope of {0} degrees was asked for segment {1} and the sketch holds {2}.", asked.SlopeDegrees, asked.Segment, Math.Round(got, 2)));
            }
        }

        // An edge of the old outline had a slope and the new one that replaces none has no slope: said, never silently.
        bool hadSlope = prepared.Old.Loops[0].Any(static e => e.DefinesSlope == true);
        HashSet<int> named = prepared.Slopes.Select(p => CurveIndex(p.Segment, count, prepared.OuterReversed)).ToHashSet();
        List<int> orphans = [.. Enumerable.Range(0, count).Where(i => hadSlope && prepared.States[0][i] is null && !named.Contains(i))];
        if (orphans.Count > 0)
        {
            context.Warn(
                NotApplied,
                "edges: segment(s) " + string.Join(", ", orphans.Select(i => (prepared.OuterReversed ? count - i : i + 1).ToString(CultureInfo.InvariantCulture)))
                + " replace no edge of the old outline and have no slope; name them in 'edges' to give one.");
        }
    }

    private static void WarnLost(WriteContext<EditSketchRequest> context, List<long> lost)
    {
        if (lost.Count == 0)
        {
            return;
        }

        string ids = string.Join(", ", lost.Take(EditSketchLimits.MaxLostNamed).Select(static id => id.ToString(CultureInfo.InvariantCulture)));
        context.Warn(
            EditSketchTool.AttachmentLostWarningCode,
            string.Format(
                CultureInfo.InvariantCulture,
                "{0} attached wall(s) or hosted element(s) are no longer attached to the element or were deleted with it: {1}{2}. Revit dropped them; nothing was re-created.",
                lost.Count,
                ids,
                lost.Count > EditSketchLimits.MaxLostNamed ? " and others" : string.Empty));
    }

    // What deleting the element deletes with it: hosted instances (skylights), sweeps, openings, tags.
    private static HashSet<long> HostedDependents(Element element)
    {
        var ids = new HashSet<long>();
        foreach (ElementId id in element.GetDependentElements(null))
        {
            // The roof's own sketch, sketch plane and curves are not counted: only what it carries.
            if (id == element.Id || element.Document.GetElement(id) is not (FamilyInstance or HostedSweep or Opening or IndependentTag))
            {
                continue;
            }

            _ = ids.Add(RevitElements.ToInt64(id));
        }

        return ids;
    }

    // The walls attached to the element and the family instances it hosts (ids).
    private static HashSet<long> ReadAttached(Document document, Element element)
    {
        var ids = new HashSet<long>();
        long own = RevitElements.ToInt64(element.Id);
        if (element is not Wall)
        {
            using var walls = new FilteredElementCollector(document);
            foreach (Wall wall in walls.OfClass(typeof(Wall)).Cast<Wall>())
            {
                if (WallAttachmentCompatibility.GetIds(wall, top: true).Contains(own) || WallAttachmentCompatibility.GetIds(wall, top: false).Contains(own))
                {
                    _ = ids.Add(RevitElements.ToInt64(wall.Id));
                }
            }
        }

        foreach (ElementId id in element.GetDependentElements(new ElementClassFilter(typeof(FamilyInstance))))
        {
            if (document.GetElement(id) is FamilyInstance { Host: { } host } instance && host.Id == element.Id)
            {
                _ = ids.Add(RevitElements.ToInt64(instance.Id));
            }
        }

        return ids;
    }

    private static double? Area(Element element) =>
        element.get_Parameter(BuiltInParameter.HOST_AREA_COMPUTED)?.AsDouble() is > 0 and { } feet ? RevitUnits.ToRoundedSquareMetres(feet) : null;

    private static double PlanDistance(XYZ a, XYZ b) => Math.Sqrt(Math.Pow(a.X - b.X, 2) + Math.Pow(a.Y - b.Y, 2));

    private sealed record Prepared(
        Element Element,
        string Noun,
        SketchContent Old,
        IReadOnlyList<IReadOnlyList<Curve>> Loops,
        IReadOnlyList<IReadOnlyList<RoofEdgeState?>>? States,
        IReadOnlyList<RoofEdgePlan> Slopes,
        bool OuterReversed);
}
