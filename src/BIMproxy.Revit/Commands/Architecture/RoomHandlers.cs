// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Architecture;
using BIMproxy.Core.Content;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Geometry;
using BIMproxy.Core.Privacy;
using BIMproxy.Revit.Commands.Walls;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Geometry;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Architecture;

/// <summary>Handler for <c>create_room</c> (architecture, Write): one room at a point, or one in every closed space of a level.</summary>
public sealed class CreateRoomHandler : RevitWriteHandler<CreateRoomRequest, CreateRoomResult>
{
    private const int MaxTextLength = 100;

    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    /// <param name="text">Model text factory.</param>
    public CreateRoomHandler(ToolHandlerServices services, ModelTextFactory text)
        : base(services)
    {
        _text = text ?? throw new ArgumentNullException(nameof(text));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => RoomTools.CreateRoom;

    /// <inheritdoc />
    protected override JsonTypeInfo<CreateRoomRequest> RequestTypeInfo => ContractsJsonContext.Default.CreateRoomRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<WriteResult<CreateRoomResult>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseWriteResultCreateRoomResult;

    /// <inheritdoc />
    protected override UnitsInfo? Units => UnitsInfo.MetresProject;

    /// <inheritdoc />
    protected override WritePlan Plan(WriteContext<CreateRoomRequest> context)
    {
        (Level _, XYZ? point) = Validate(context.Document.Document, context.Request);
        return new WritePlan(
            CreateCount: point is null ? 0 : 1,
            ModifyCount: 0,
            DeleteCount: 0,
            DeletedKinds: DeletedElementKinds.None,
            Summary: point is null ? "Place a room in every closed space of the level without one." : "Place 1 room.");
    }

    /// <inheritdoc />
    protected override CreateRoomResult Apply(WriteContext<CreateRoomRequest> context)
    {
        Document document = context.Document.Document;
        CreateRoomRequest request = context.Request;
        (Level level, XYZ? point) = Validate(document, request);

        Phase phase = PhaseOfLevel(document, level);
        List<Room> rooms = context.Transaction("BIMproxy: create room", () =>
        {
            if (point is null)
            {
                return PlaceInFreeCircuits(document, level, phase);
            }

            Room room = PlaceAt(document, level, phase, point)
                ?? throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "The point is not in a space closed by walls or room separators.",
                    "Pick a point inside closed walls, or draw room separators with create_room_separator first.");
            if (Trimmed(request.Name) is { } name)
            {
                room.Name = name;
            }

            if (Trimmed(request.Number) is { } number)
            {
                room.Number = number;
            }

            document.Regenerate();
            return [room];
        });

        foreach (Room room in rooms)
        {
            context.RecordCreated(room);
        }

        return new CreateRoomResult(
            RevitElements.ToRef(level),
            rooms.Select(r => new CreatedRoom(
                RevitElements.ToRef(r),
                // Room.Name returns "name number": the ROOM_NAME parameter holds the name alone.
                _text.Create(r.get_Parameter(BuiltInParameter.ROOM_NAME)?.AsString() ?? string.Empty, DataClass.FreeText),
                _text.Create(r.Number ?? string.Empty, DataClass.Technical),
                Math.Round(UnitUtils.ConvertFromInternalUnits(r.Area, UnitTypeId.SquareMeters), 3))).ToList());
    }

    /// <summary>
    /// Returns the phase new rooms of this level are placed in. Rooms belong to one phase only: the phase most rooms of the
    /// level already use, else the phase of the first floor plan of the level (the phase the user sees), else the last phase.
    /// </summary>
    internal static Phase PhaseOfLevel(Document document, Level level)
    {
        using (var rooms = new FilteredElementCollector(document))
        {
            ElementId? roomPhase = rooms.OfCategory(BuiltInCategory.OST_Rooms).WhereElementIsNotElementType().OfType<Room>()
                .Where(r => r.LevelId == level.Id && r.Area > 0)
                .Select(r => r.get_Parameter(BuiltInParameter.ROOM_PHASE)?.AsElementId())
                .Where(id => id is not null && id != ElementId.InvalidElementId)
                .GroupBy(id => RevitElements.ToInt64(id!))
                .OrderByDescending(g => g.Count())
                .Select(g => g.First())
                .FirstOrDefault();
            if (roomPhase is not null && document.GetElement(roomPhase) is Phase fromRooms)
            {
                return fromRooms;
            }
        }

        using var plans = new FilteredElementCollector(document);
        ElementId? planPhase = plans.OfClass(typeof(ViewPlan)).Cast<ViewPlan>()
            .Where(v => !v.IsTemplate && v.ViewType == ViewType.FloorPlan && v.GenLevel?.Id == level.Id)
            .Select(v => v.get_Parameter(BuiltInParameter.VIEW_PHASE)?.AsElementId())
            .FirstOrDefault(id => id is not null && id != ElementId.InvalidElementId);
        if (planPhase is not null && document.GetElement(planPhase) is Phase fromPlan)
        {
            return fromPlan;
        }

        // Document.Phases: since Revit 2013, in chronological order.
        return document.Phases.Cast<Phase>().Last();
    }

    /// <summary>
    /// Places a room in every closed circuit of the level that holds no room yet. A circuit counts as taken when it is
    /// located in the phase or when its inside point is in an existing room of any phase (rooms of another phase than the
    /// plans are common in real models; NewRooms2 would duplicate them).
    /// </summary>
    private static List<Room> PlaceInFreeCircuits(Document document, Level level, Phase phase)
    {
        List<Room> existing;
        using (var rooms = new FilteredElementCollector(document))
        {
            existing = rooms.OfCategory(BuiltInCategory.OST_Rooms).WhereElementIsNotElementType().OfType<Room>()
                .Where(r => r.LevelId == level.Id && r.Area > 0)
                .ToList();
        }

        var created = new List<Room>();
        double z = level.Elevation + WallSupport.MetresToFeet(0.3);
        foreach (PlanCircuit circuit in document.get_PlanTopology(level, phase).Circuits)
        {
            // PlanCircuit.GetPointInside: since Revit 2013.
            UV inside = circuit.GetPointInside();
            var point = new XYZ(inside.U, inside.V, z);
            if (circuit.IsRoomLocated || existing.Any(r => r.IsPointInRoom(point)))
            {
                continue;
            }

            created.Add(document.Create.NewRoom(null, circuit));
        }

        document.Regenerate();
        return created;
    }

    /// <summary>Places a new room in the closed circuit of the level that contains the point, or returns null.</summary>
    private static Room? PlaceAt(Document document, Level level, Phase phase, XYZ point)
    {
        // Document.PlanTopology(Level, Phase), PlanCircuit.IsRoomLocated, Creation.Document.NewRoom(Room, PlanCircuit) and
        // Room.IsPointInRoom: since Revit 2013. A circuit has no containment test: each free circuit gets a room that is kept
        // only if it contains the point.
        foreach (PlanCircuit circuit in document.get_PlanTopology(level, phase).Circuits)
        {
            if (circuit.IsRoomLocated)
            {
                continue;
            }

            Room candidate = document.Create.NewRoom(null, circuit);
            document.Regenerate();
            if (candidate.Area > 0 && candidate.IsPointInRoom(point))
            {
                return candidate;
            }

            _ = document.Delete(candidate.Id);
        }

        return null;
    }

    private static (Level Level, XYZ? Point) Validate(Document document, CreateRoomRequest request)
    {
        Level level = WallSupport.ResolveLevel(document, request.LevelId, "levelId");
        bool all = request.AllClosedSpaces ?? false;
        if (all == (request.Point is not null))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Pass either 'point' or 'allClosedSpaces': true.",
                "For example {\"levelId\": 123, \"point\": {\"x\": 5, \"y\": 3}, \"name\": \"Office\"}.");
        }

        if (all)
        {
            if (request.Name is not null || request.Number is not null)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "'name' and 'number' apply to one room ('point') only.",
                    "Create the rooms, then rename them with rename_elements and renumber.");
            }

            return (level, null);
        }

        CheckLength(request.Name, "name");
        CheckLength(request.Number, "number");
        Transform projectToInternal = CoordinateFrameResolver.Resolve(document, CoordinateFrames.Project).InternalToFrame.Inverse;
        XYZ xy = projectToInternal.OfPoint(new XYZ(WallSupport.MetresToFeet(request.Point!.X), WallSupport.MetresToFeet(request.Point.Y), 0));
        var point = new XYZ(xy.X, xy.Y, level.Elevation + WallSupport.MetresToFeet(0.3));

        // Room.IsPointInRoom: since Revit 2013. Every placed room of the level, whatever its phase (Document.GetRoomAtPoint
        // only looks at one phase).
        Room? existing;
        using (var rooms = new FilteredElementCollector(document))
        {
            existing = rooms.OfCategory(BuiltInCategory.OST_Rooms).WhereElementIsNotElementType().OfType<Room>()
                .FirstOrDefault(r => r.LevelId == level.Id && r.Area > 0 && r.IsPointInRoom(point));
        }

        if (existing is not null)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "The point is already in a room.",
                "Pick a point in a space without a room, or rename the existing room with rename_elements.",
                ErrorDetails.Technical(("roomId", RevitElements.ToInt64(existing.Id).ToString(CultureInfo.InvariantCulture))));
        }

        if (Trimmed(request.Number) is { } number)
        {
            using var collector = new FilteredElementCollector(document);
            if (collector.OfCategory(BuiltInCategory.OST_Rooms).WhereElementIsNotElementType().OfType<Room>()
                .Any(r => string.Equals(r.Number, number, StringComparison.OrdinalIgnoreCase)))
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "A room already has this number.",
                    "Choose another number, or omit 'number' to let Revit number the room.");
            }
        }

        return (level, point);
    }

    private static void CheckLength(string? value, string name)
    {
        if (value is not null && value.Length > MaxTextLength)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'" + name + "' is longer than 100 characters.", "Use a shorter value.");
        }
    }

    private static string? Trimmed(string? value) => string.IsNullOrWhiteSpace(value) ? null : value!.Trim();
}

/// <summary>Handler for <c>create_room_separator</c> (architecture, Write): room separation lines along a polyline of a plan.</summary>
public sealed class CreateRoomSeparatorHandler : RevitWriteHandler<CreateRoomSeparatorRequest, CreateRoomSeparatorResult>
{
    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    public CreateRoomSeparatorHandler(ToolHandlerServices services)
        : base(services)
    {
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => RoomTools.CreateRoomSeparator;

    /// <inheritdoc />
    protected override JsonTypeInfo<CreateRoomSeparatorRequest> RequestTypeInfo => ContractsJsonContext.Default.CreateRoomSeparatorRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<WriteResult<CreateRoomSeparatorResult>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseWriteResultCreateRoomSeparatorResult;

    /// <inheritdoc />
    protected override UnitsInfo? Units => UnitsInfo.MetresProject;

    /// <inheritdoc />
    protected override WritePlan Plan(WriteContext<CreateRoomSeparatorRequest> context)
    {
        (_, _, List<Line> lines) = Validate(context.Document.Document, context.Request);
        return new WritePlan(lines.Count, 0, 0, DeletedElementKinds.None,
            string.Format(CultureInfo.InvariantCulture, "Draw {0} room separation line(s).", lines.Count));
    }

    /// <inheritdoc />
    protected override CreateRoomSeparatorResult Apply(WriteContext<CreateRoomSeparatorRequest> context)
    {
        Document document = context.Document.Document;
        (ViewPlan view, Level level, List<Line> lines) = Validate(document, context.Request);

        List<Element> created = context.Transaction("BIMproxy: create room separators", () =>
        {
            // SketchPlane.Create(Document, ElementId levelId): since Revit 2014.
            SketchPlane plane = SketchPlane.Create(document, level.Id);
            var curves = new CurveArray();
            foreach (Line line in lines)
            {
                curves.Append(line);
            }

            // Creation.Document.NewRoomBoundaryLines: since Revit 2013.
            ModelCurveArray separators = document.Create.NewRoomBoundaryLines(plane, curves, view);
            return separators.Cast<Element>().ToList();
        });

        foreach (Element line in created)
        {
            context.RecordCreated(line);
        }

        return new CreateRoomSeparatorResult(created.Select(RevitElements.ToRef).ToList(), RevitElements.ToRef(level));
    }

    private static (ViewPlan View, Level Level, List<Line> Lines) Validate(Document document, CreateRoomSeparatorRequest request)
    {
        if (request.ViewId <= 0
            || document.GetElement(new ElementId(request.ViewId)) is not ViewPlan { IsTemplate: false, GenLevel: { } level } view
            || view.ViewType != ViewType.FloorPlan)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'viewId' must be a floor plan.",
                "Call list_views with viewType 'FloorPlan'.");
        }

        // Application.ShortCurveTolerance: since Revit 2014.
        double minSegmentMetres = UnitUtils.ConvertFromInternalUnits(document.Application.ShortCurveTolerance, UnitTypeId.Meters);
        IReadOnlyList<WallSegment2D> segments = WallPathBuilder.BuildSegments(request.Points, request.Closed ?? false, minSegmentMetres);
        Transform projectToInternal = CoordinateFrameResolver.Resolve(document, CoordinateFrames.Project).InternalToFrame.Inverse;
        XYZ ToInternal(double x, double y)
        {
            XYZ p = projectToInternal.OfPoint(new XYZ(WallSupport.MetresToFeet(x), WallSupport.MetresToFeet(y), 0));
            return new XYZ(p.X, p.Y, level.Elevation);
        }

        // Line.CreateBound: since Revit 2014.
        List<Line> lines = segments.Select(s => Line.CreateBound(ToInternal(s.StartX, s.StartY), ToInternal(s.EndX, s.EndY))).ToList();
        return (view, level, lines);
    }
}
