// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using Autodesk.Revit.DB.Mechanical;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Requests;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Tools.Annotation;
using BIMproxy.Contracts.Tools.Architecture;
using BIMproxy.Core.Content;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Privacy;
using BIMproxy.Core.Geometry;
using BIMproxy.Revit.Commands.Walls;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Geometry;
using BIMproxy.Revit.Tools;
using ModelText = BIMproxy.Contracts.Model.ModelText;

namespace BIMproxy.Revit.Commands.Architecture;

/// <summary>Shared helpers of the room, area and space tools: units, texts, boundaries and openings.</summary>
internal static class SpatialSupport
{
    /// <summary>Maximum length of a name or number written to a room, area or space.</summary>
    public const int MaxTextLength = 100;

    /// <summary>
    /// Counts the closed circuits of a level and phase, or only the ones without a room. Revit may rebuild the plan topology
    /// after a change of the model and then needs a transaction: outside one, a transaction is opened and rolled back.
    /// </summary>
    /// <param name="document">The document.</param>
    /// <param name="level">The level.</param>
    /// <param name="phase">The phase.</param>
    /// <param name="freeOnly">True to count only the circuits that hold no room.</param>
    /// <returns>The number of circuits.</returns>
    public static int CountCircuits(Document document, Level level, Phase phase, bool freeOnly)
    {
        // Document.get_PlanTopology(Level, Phase), PlanCircuit.IsRoomLocated: since Revit 2013.
        int Count() => document.get_PlanTopology(level, phase).Circuits.Cast<PlanCircuit>().Count(c => !freeOnly || !c.IsRoomLocated);
        if (document.IsModifiable)
        {
            return Count();
        }

        using var transaction = new Transaction(document, "BIMproxy: read plan topology");
        _ = transaction.Start();
        try
        {
            return Count();
        }
        finally
        {
            _ = transaction.RollBack();
        }
    }

    /// <summary>Converts square feet to square metres, rounded to 3 decimals.</summary>
    public static double SquareMetres(double squareFeet) =>
        Math.Round(UnitUtils.ConvertFromInternalUnits(squareFeet, UnitTypeId.SquareMeters), 3);

    /// <summary>Converts cubic feet to cubic metres, rounded to 3 decimals.</summary>
    public static double CubicMetres(double cubicFeet) =>
        Math.Round(UnitUtils.ConvertFromInternalUnits(cubicFeet, UnitTypeId.CubicMeters), 3);

    /// <summary>Converts feet to metres, rounded to 3 decimals.</summary>
    public static double Metres(double feet) =>
        Math.Round(UnitUtils.ConvertFromInternalUnits(feet, UnitTypeId.Meters), 3);

    /// <summary>Returns 'room', 'area' or 'space', or null for another element.</summary>
    public static string? KindOf(Element element) => element switch
    {
        Room => "room",
        Area => "area",
        Space => "space",
        _ => null,
    };

    /// <summary>Returns the room, area or space with this id, or refuses.</summary>
    public static SpatialElement Require(Document document, long id, string parameterName)
    {
        if (id <= 0 || document.GetElement(new ElementId(id)) is not SpatialElement element || KindOf(element) is null)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'" + parameterName + "' holds an id that is not a room, an area or a space of this document.",
                "Find rooms with query_elements (OST_Rooms), areas with list_areas and spaces with list_spaces.",
                ErrorDetails.Technical(("id", id.ToString(CultureInfo.InvariantCulture))));
        }

        return element;
    }

    /// <summary>Reads the name of a room, area or space (<c>Element.Name</c> of a room is 'name number').</summary>
    public static string NameOf(Element element) => element.get_Parameter(BuiltInParameter.ROOM_NAME)?.AsString() ?? string.Empty;

    /// <summary>Reads the number of a room, area or space.</summary>
    public static string NumberOf(Element element) => element.get_Parameter(BuiltInParameter.ROOM_NUMBER)?.AsString() ?? string.Empty;

    /// <summary>Builds the model text of a name.</summary>
    public static ModelText NameText(ModelTextFactory text, Element element) => text.Create(NameOf(element), DataClass.FreeText);

    /// <summary>Builds the model text of a number.</summary>
    public static ModelText NumberText(ModelTextFactory text, Element element) => text.Create(NumberOf(element), DataClass.Technical);

    /// <summary>Returns the id of the level of an element, or null.</summary>
    public static long? LevelIdOf(Element element) =>
        element.LevelId is { } id && id != ElementId.InvalidElementId ? RevitElements.ToInt64(id) : null;

    /// <summary>Returns the perimeter in metres (the Perimeter parameter, shared by rooms, areas and spaces).</summary>
    public static double PerimeterMetres(Element element) =>
        Metres(element.get_Parameter(BuiltInParameter.ROOM_PERIMETER)?.AsDouble() ?? 0);

    /// <summary>Returns the phase a room or space belongs to, or the last phase.</summary>
    public static Phase PhaseOf(Document document, Element element)
    {
        ElementId? id = element.get_Parameter(BuiltInParameter.ROOM_PHASE)?.AsElementId();
        if (id is not null && id != ElementId.InvalidElementId && document.GetElement(id) is Phase phase)
        {
            return phase;
        }

        // Document.Phases: since Revit 2013, in chronological order.
        return document.Phases.Cast<Phase>().Last();
    }

    /// <summary>Resolves a phase id, or the phase of the level when none is given.</summary>
    public static Phase ResolvePhase(Document document, long? phaseId, Level level)
    {
        if (phaseId is null)
        {
            return CreateRoomHandler.PhaseOfLevel(document, level);
        }

        if (phaseId <= 0 || document.GetElement(new ElementId(phaseId.Value)) is not Phase phase)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'phaseId' is not a phase of this document.", "Call list_phases to obtain phase ids.");
        }

        return phase;
    }

    /// <summary>Validates an optional text written to a room, area or space.</summary>
    public static void CheckLength(string? value, string name)
    {
        if (value is not null && value.Length > MaxTextLength)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'" + name + "' is longer than 100 characters.", "Use a shorter value.");
        }
    }

    /// <summary>Returns a trimmed value, or null when empty.</summary>
    public static string? Trimmed(string? value) => string.IsNullOrWhiteSpace(value) ? null : value!.Trim();

    /// <summary>Returns the transform from internal coordinates to project coordinates.</summary>
    public static Transform InternalToProject(Document document) =>
        CoordinateFrameResolver.Resolve(document, CoordinateFrames.Project).InternalToFrame;

    /// <summary>Converts a point [x, y] of project metres to an internal point at the given elevation (feet).</summary>
    public static XYZ ToInternal(Document document, PlanPoint point, double elevationFeet)
    {
        Transform projectToInternal = InternalToProject(document).Inverse;
        XYZ p = projectToInternal.OfPoint(new XYZ(WallSupport.MetresToFeet(point.X), WallSupport.MetresToFeet(point.Y), 0));
        return new XYZ(p.X, p.Y, elevationFeet);
    }

    /// <summary>Sets a text parameter of a room, area or space, recording the undo before the change.</summary>
    public static bool SetText<TRequest>(WriteContext<TRequest> undo, Element element, BuiltInParameter parameter, string value)
        where TRequest : WriteRequest
    {
        Parameter? target = element.get_Parameter(parameter);
        if (target is null || target.IsReadOnly || string.Equals(target.AsString(), value, StringComparison.Ordinal))
        {
            return false;
        }

        undo.RecordUndoParameter(element, target, parameter.ToString(), isTypeParameter: false);
        ParameterWrites.SetParameterOrThrow(target, value, "a text of the room, area or space");
        return true;
    }

    /// <summary>Reads the boundary loops of a room, area or space as closed project-metre polylines.</summary>
    public static List<BoundaryLoop> ReadLoops(Document document, SpatialElement element, bool centre, double toleranceMetres)
    {
        var options = new SpatialElementBoundaryOptions
        {
            SpatialElementBoundaryLocation = centre ? SpatialElementBoundaryLocation.Center : SpatialElementBoundaryLocation.Finish,
        };

        // SpatialElement.GetBoundarySegments: since Revit 2012; SpatialElementBoundaryLocation Finish and Center are the only values accepted for areas.
        IList<IList<BoundarySegment>>? raw = element.GetBoundarySegments(options);
        var loops = new List<BoundaryLoop>();
        if (raw is null)
        {
            return loops;
        }

        Transform toProject = InternalToProject(document);
        double toleranceFeet = WallSupport.MetresToFeet(toleranceMetres);
        foreach (IList<BoundarySegment> loop in raw)
        {
            var points = new List<PlanPoint>();
            var segments = new List<BoundarySegmentInfo>();
            foreach (BoundarySegment segment in loop)
            {
                IList<XYZ> pts = Tessellate(segment.GetCurve(), toleranceFeet);
                if (pts.Count < 2)
                {
                    continue;
                }

                PlanPoint first = ToPlan(toProject, pts[0]);
                if (points.Count == 0 || !SamePoint(points[points.Count - 1], first))
                {
                    points.Add(first);
                }

                int start = points.Count - 1;

                for (int i = 1; i < pts.Count; i++)
                {
                    points.Add(ToPlan(toProject, pts[i]));
                }

                // BoundarySegment.ElementId: since Revit 2016 (the link instance for a bounding element of a link).
                ElementId boundingId = segment.ElementId;
                long? id = boundingId is not null && boundingId != ElementId.InvalidElementId ? RevitElements.ToInt64(boundingId) : null;
                string? category = id is null ? null : AnnotationCategory(document.GetElement(boundingId));
                segments.Add(new BoundarySegmentInfo(start, points.Count - 1, id, category));
            }

            if (points.Count > 1 && !SamePoint(points[0], points[points.Count - 1]))
            {
                points.Add(points[0]);
            }

            if (segments.Count > 0)
            {
                loops.Add(new BoundaryLoop(points, segments));
            }
        }

        return loops;
    }

    /// <summary>
    /// Returns the doors and windows hosted by the walls of the boundaries of the given rooms, grouped by the rooms they open onto
    /// (only the requested rooms are indexed).
    /// </summary>
    public static OpeningIndex BuildOpenings(Document document, IEnumerable<Room> rooms, CancellationToken cancellationToken)
    {
        List<Room> requested = rooms.ToList();
        var requestedIds = new HashSet<long>(requested.Select(r => RevitElements.ToInt64(r.Id)));
        var phases = new Dictionary<long, Phase>();
        var wallIds = new HashSet<long>();
        var boundaryOptions = new SpatialElementBoundaryOptions { SpatialElementBoundaryLocation = SpatialElementBoundaryLocation.Finish };
        foreach (Room room in requested)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Phase phase = PhaseOf(document, room);
            phases[RevitElements.ToInt64(phase.Id)] = phase;

            // SpatialElement.GetBoundarySegments: since Revit 2012; BoundarySegment.ElementId: since Revit 2016.
            IList<IList<BoundarySegment>>? loops = room.Area > 0 ? room.GetBoundarySegments(boundaryOptions) : null;
            if (loops is null)
            {
                continue;
            }

            foreach (IList<BoundarySegment> loop in loops)
            {
                foreach (BoundarySegment segment in loop)
                {
                    if (segment.ElementId is { } boundingId && boundingId != ElementId.InvalidElementId)
                    {
                        _ = wallIds.Add(RevitElements.ToInt64(boundingId));
                    }
                }
            }
        }

        var instances = new List<(FamilyInstance Instance, string Category)>();
        foreach (BuiltInCategory category in new[] { BuiltInCategory.OST_Doors, BuiltInCategory.OST_Windows })
        {
            using var collector = new FilteredElementCollector(document);
            foreach (FamilyInstance instance in collector.OfCategory(category).WhereElementIsNotElementType().OfType<FamilyInstance>())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (instance.Host is Wall host && wallIds.Contains(RevitElements.ToInt64(host.Id)))
                {
                    instances.Add((instance, category.ToString()));
                }
            }
        }

        var byRoom = new Dictionary<long, List<OpeningEntry>>();
        foreach (Phase phase in phases.Values)
        {
            foreach ((FamilyInstance instance, string category) in instances)
            {
                cancellationToken.ThrowIfCancellationRequested();

                // FamilyInstance.FromRoom / ToRoom (Phase): since Revit 2008.
                Room? from = instance.get_FromRoom(phase);
                Room? to = instance.get_ToRoom(phase);
                if (from is not null && requestedIds.Contains(RevitElements.ToInt64(from.Id)))
                {
                    Add(byRoom, from, new OpeningEntry(instance, category, "from", to is null ? null : RevitElements.ToInt64(to.Id)));
                }

                if (to is not null && requestedIds.Contains(RevitElements.ToInt64(to.Id)))
                {
                    Add(byRoom, to, new OpeningEntry(instance, category, "to", from is null ? null : RevitElements.ToInt64(from.Id)));
                }
            }
        }

        return new OpeningIndex(byRoom);
    }

    /// <summary>Returns the width of a door or window in feet (type parameters first), or null when unknown.</summary>
    public static double? OpeningWidthFeet(FamilyInstance instance) => Dimension(
        instance,
        BuiltInParameter.DOOR_WIDTH,
        BuiltInParameter.WINDOW_WIDTH,
        BuiltInParameter.FAMILY_WIDTH_PARAM,
        BuiltInParameter.FAMILY_ROUGH_WIDTH_PARAM);

    /// <summary>Returns the height of a door or window in feet (type parameters first), or null when unknown.</summary>
    public static double? OpeningHeightFeet(FamilyInstance instance) => Dimension(
        instance,
        BuiltInParameter.DOOR_HEIGHT,
        BuiltInParameter.WINDOW_HEIGHT,
        BuiltInParameter.FAMILY_HEIGHT_PARAM,
        BuiltInParameter.FAMILY_ROUGH_HEIGHT_PARAM);

    /// <summary>Returns the built-in category name of an element, or null.</summary>
    public static string? AnnotationCategory(Element? element) =>
        element?.Category is { } category && category.BuiltInCategory != BuiltInCategory.INVALID ? category.BuiltInCategory.ToString() : null;

    private static double? Dimension(FamilyInstance instance, params BuiltInParameter[] candidates)
    {
        foreach (BuiltInParameter id in candidates)
        {
            Parameter? parameter = instance.get_Parameter(id) ?? instance.Symbol?.get_Parameter(id);
            if (parameter is { HasValue: true, StorageType: StorageType.Double } && parameter.AsDouble() > 0)
            {
                return parameter.AsDouble();
            }
        }

        return null;
    }

    private static void Add(Dictionary<long, List<OpeningEntry>> byRoom, Room room, OpeningEntry entry)
    {
        long id = RevitElements.ToInt64(room.Id);
        if (!byRoom.TryGetValue(id, out List<OpeningEntry>? list))
        {
            list = [];
            byRoom[id] = list;
        }

        list.Add(entry);
    }

    private static IList<XYZ> Tessellate(Curve curve, double toleranceFeet)
    {
        if (curve is Line line)
        {
            return [line.GetEndPoint(0), line.GetEndPoint(1)];
        }

        if (curve is Arc { IsBound: true } arc && arc.Radius > 0)
        {
            int count = SpatialMeasures.ArcSegments(arc.Radius, arc.Length / arc.Radius, toleranceFeet);
            var points = new List<XYZ>(count + 1);
            for (int i = 0; i <= count; i++)
            {
                // Curve.Evaluate (normalized parameter): since Revit 2011.
                points.Add(arc.Evaluate((double)i / count, true));
            }

            return points;
        }

        return curve.Tessellate();
    }

    private static PlanPoint ToPlan(Transform toProject, XYZ internalPoint)
    {
        XYZ p = toProject.OfPoint(internalPoint);
        return new PlanPoint(
            Math.Round(UnitUtils.ConvertFromInternalUnits(p.X, UnitTypeId.Meters), 3),
            Math.Round(UnitUtils.ConvertFromInternalUnits(p.Y, UnitTypeId.Meters), 3));
    }

    private static bool SamePoint(PlanPoint a, PlanPoint b) => Math.Abs(a.X - b.X) < 0.0005 && Math.Abs(a.Y - b.Y) < 0.0005;
}

/// <summary>One door or window that opens onto a room.</summary>
/// <param name="Instance">The door or window.</param>
/// <param name="Category">Built-in category name.</param>
/// <param name="Side">'from' or 'to'.</param>
/// <param name="OtherRoomId">Room on the other side, or null.</param>
internal sealed record OpeningEntry(FamilyInstance Instance, string Category, string Side, long? OtherRoomId);

/// <summary>Doors and windows grouped by the room they open onto.</summary>
internal sealed class OpeningIndex
{
    private readonly Dictionary<long, List<OpeningEntry>> _byRoom;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="byRoom">Entries by room id.</param>
    public OpeningIndex(Dictionary<long, List<OpeningEntry>> byRoom)
    {
        _byRoom = byRoom;
    }

    /// <summary>Returns the openings of a room (empty when none).</summary>
    /// <param name="room">The room.</param>
    public IReadOnlyList<OpeningEntry> Of(Room room) =>
        _byRoom.TryGetValue(RevitElements.ToInt64(room.Id), out List<OpeningEntry>? list) ? list : [];
}
