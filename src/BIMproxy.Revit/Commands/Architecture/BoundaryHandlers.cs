// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using Autodesk.Revit.DB.Mechanical;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Architecture;
using BIMproxy.Core.Content;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Geometry;
using BIMproxy.Core.Paging;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Architecture;

/// <summary>Handler for <c>get_room_boundaries</c> (architecture, Read): boundary loops, bounding elements and openings.</summary>
public sealed class GetRoomBoundariesHandler : RevitToolHandler<GetRoomBoundariesRequest, GetRoomBoundariesResult>
{
    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    /// <param name="text">Model text factory.</param>
    public GetRoomBoundariesHandler(ToolHandlerServices services, ModelTextFactory text)
        : base(services)
    {
        _text = text ?? throw new ArgumentNullException(nameof(text));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => SpatialTools.GetRoomBoundaries;

    /// <inheritdoc />
    protected override JsonTypeInfo<GetRoomBoundariesRequest> RequestTypeInfo => ContractsJsonContext.Default.GetRoomBoundariesRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<GetRoomBoundariesResult>> ResponseTypeInfo => ContractsJsonContext.Default.ToolResponseGetRoomBoundariesResult;

    /// <inheritdoc />
    protected override UnitsInfo? Units => UnitsInfo.MetresProject;

    /// <inheritdoc />
    protected override GetRoomBoundariesResult Execute(ToolCall<GetRoomBoundariesRequest> toolCall)
    {
        Document document = toolCall.Document.Document;
        GetRoomBoundariesRequest request = toolCall.Request;
        if (request.Ids is null || request.Ids.Count is 0 or > SpatialTools.MaxBoundaryIds)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'ids' must hold 1 to 50 ids of rooms, areas or spaces.", "Find rooms with query_elements (OST_Rooms).");
        }

        bool centre = request.Location switch
        {
            null or BoundaryLocations.Finish => false,
            BoundaryLocations.Centre => true,
            _ => throw new BimproxyException(ErrorCodes.InvalidArguments, "'location' must be 'finish' or 'centre'.", "Omit 'location' for the finish face."),
        };
        double tolerance = SpatialMeasures.ResolveTolerance(request.Tolerance)
            ?? throw new BimproxyException(ErrorCodes.InvalidArguments, "'tolerance' must be between 0.001 and 1 metre.", "Omit 'tolerance' for 0.02 m.");

        List<SpatialElement> elements = request.Ids.Distinct().Select(id => SpatialSupport.Require(document, id, "ids")).ToList();
        bool withOpenings = request.IncludeOpenings != false;
        OpeningIndex? openings = withOpenings && elements.OfType<Room>().Any() ? SpatialSupport.BuildOpenings(document, elements.OfType<Room>(), toolCall.CancellationToken) : null;

        var items = new List<SpatialBoundaryInfo>(elements.Count);
        foreach (SpatialElement element in elements)
        {
            toolCall.CancellationToken.ThrowIfCancellationRequested();
            List<BoundaryLoop> loops = SpatialSupport.ReadLoops(document, element, centre, tolerance);
            double? volume = element switch
            {
                Room room when room.Volume > 0 => SpatialSupport.CubicMetres(room.Volume),
                Space space when space.Volume > 0 => SpatialSupport.CubicMetres(space.Volume),
                _ => null,
            };
            var list = new List<BoundaryOpening>();
            if (element is Room placedRoom && openings is not null)
            {
                foreach (OpeningEntry entry in openings.Of(placedRoom))
                {
                    double? width = SpatialSupport.OpeningWidthFeet(entry.Instance);
                    double? height = SpatialSupport.OpeningHeightFeet(entry.Instance);
                    list.Add(new BoundaryOpening(
                        RevitElements.ToRef(entry.Instance),
                        entry.Category,
                        entry.Side,
                        entry.OtherRoomId,
                        entry.Instance.Host is { } host ? RevitElements.ToInt64(host.Id) : null,
                        width is null ? null : SpatialSupport.Metres(width.Value),
                        height is null ? null : SpatialSupport.Metres(height.Value)));
                }
            }

            items.Add(new SpatialBoundaryInfo(
                RevitElements.ToRef(element),
                SpatialSupport.KindOf(element)!,
                SpatialSupport.NameText(_text, element),
                SpatialSupport.NumberText(_text, element),
                SpatialSupport.LevelIdOf(element),
                SpatialSupport.SquareMetres(element.Area),
                SpatialSupport.PerimeterMetres(element),
                volume,
                centre ? BoundaryLocations.Centre : BoundaryLocations.Finish,
                loops,
                list));
        }

        return new GetRoomBoundariesResult(items);
    }
}

/// <summary>Handler for <c>compute_room_finishes</c> (architecture, Read): estimated wall, floor and ceiling finish areas.</summary>
public sealed class ComputeRoomFinishesHandler : RevitToolHandler<ComputeRoomFinishesRequest, ComputeRoomFinishesResult>
{
    private const int MaxIds = 500;

    private readonly Paginator _paginator;
    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    /// <param name="paginator">Paginator.</param>
    /// <param name="text">Model text factory.</param>
    public ComputeRoomFinishesHandler(ToolHandlerServices services, Paginator paginator, ModelTextFactory text)
        : base(services)
    {
        _paginator = paginator ?? throw new ArgumentNullException(nameof(paginator));
        _text = text ?? throw new ArgumentNullException(nameof(text));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => SpatialTools.ComputeRoomFinishes;

    /// <inheritdoc />
    protected override JsonTypeInfo<ComputeRoomFinishesRequest> RequestTypeInfo => ContractsJsonContext.Default.ComputeRoomFinishesRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<ComputeRoomFinishesResult>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseComputeRoomFinishesResult;

    /// <inheritdoc />
    protected override UnitsInfo? Units => UnitsInfo.MetresProject;

    /// <inheritdoc />
    protected override ComputeRoomFinishesResult Execute(ToolCall<ComputeRoomFinishesRequest> toolCall)
    {
        PageWindow window = _paginator.GetWindow(toolCall.Request);
        Document document = toolCall.Document.Document;
        ComputeRoomFinishesRequest request = toolCall.Request;
        if (request.HeightOverride is { } over && (over <= 0 || over > 100))
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'heightOverride' must be between 0 and 100 metres.", "Omit it to use the height of each room.");
        }

        List<Room> rooms = Select(document, request);

        // Only the rooms of the returned page are measured: the totals are those of the page.
        List<Room> pageRooms = rooms.Skip(window.Offset).Take(window.Size).ToList();
        OpeningIndex openings = SpatialSupport.BuildOpenings(document, pageRooms, toolCall.CancellationToken);
        var infos = new List<RoomFinishInfo>(pageRooms.Count);
        var totals = new Dictionary<long, (WallType Type, double Gross, double Openings, double Net)>();
        foreach (Room room in pageRooms)
        {
            toolCall.CancellationToken.ThrowIfCancellationRequested();
            RoomFinishInfo info = Measure(document, room, openings, request.HeightOverride, totals);
            infos.Add(info);
        }

        if (rooms.Count > pageRooms.Count)
        {
            toolCall.Warn(
                "totals_page_only",
                "The totals cover the " + pageRooms.Count + " rooms of this page, not the " + rooms.Count + " rooms of the selection: follow 'nextCursor' and add the pages, or raise 'limit'.");
        }

        Page<RoomFinishInfo> page = Paginator.Paginate(rooms, window, room => infos[pageRooms.IndexOf(room)]);
        return new ComputeRoomFinishesResult(
            true,
            "Boundary length at the finish face along walls times the room height, minus the doors and windows of those walls that open onto the room (FromRoom or ToRoom). Floor and ceiling area are the room area. Estimate only.",
            page.Items,
            page.TotalCount,
            page.NextCursor,
            Math.Round(infos.Sum(i => i.NetWallAreaM2), 3),
            Math.Round(infos.Sum(i => i.FloorAreaM2), 3),
            Math.Round(infos.Sum(i => i.CeilingAreaM2), 3),
            totals.OrderBy(t => t.Value.Type.Name, StringComparer.Ordinal).ThenBy(t => t.Key)
                .Select(t => new WallTypeTotal(
                    t.Key,
                    _text.Create(t.Value.Type.Name, DataClass.Technical),
                    Math.Round(t.Value.Gross, 3),
                    Math.Round(t.Value.Openings, 3),
                    Math.Round(t.Value.Net, 3)))
                .ToList());
    }

    private static List<Room> Select(Document document, ComputeRoomFinishesRequest request)
    {
        IEnumerable<Room> rooms;
        if (request.Ids is { } ids)
        {
            if (ids.Count is 0 or > MaxIds)
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "'ids' must hold 1 to 500 room ids.", "Omit 'ids' to measure every placed room.");
            }

            rooms = ids.Distinct().Select(id => SpatialSupport.Require(document, id, "ids") as Room
                ?? throw new BimproxyException(ErrorCodes.InvalidArguments, "'ids' must be rooms.", "Finishes are computed for rooms only."))
                .ToList();
        }
        else
        {
            using var collector = new FilteredElementCollector(document);
            rooms = collector.OfCategory(BuiltInCategory.OST_Rooms).WhereElementIsNotElementType().OfType<Room>().Where(r => r.Area > 0).ToList();
        }

        if (request.LevelId is { } levelId)
        {
            rooms = rooms.Where(r => r.LevelId == new ElementId(levelId)).ToList();
        }

        return rooms.OrderBy(r => r.Number, StringComparer.Ordinal).ThenBy(r => RevitElements.ToInt64(r.Id)).ToList();
    }

    private RoomFinishInfo Measure(
        Document document,
        Room room,
        OpeningIndex openings,
        double? heightOverrideMetres,
        Dictionary<long, (WallType Type, double Gross, double Openings, double Net)> totals)
    {
        double heightMetres = heightOverrideMetres ?? SpatialSupport.Metres(room.UnboundedHeight);
        var options = new SpatialElementBoundaryOptions { SpatialElementBoundaryLocation = SpatialElementBoundaryLocation.Finish };
        var wallLengths = new Dictionary<long, (Wall Wall, double Feet)>();
        double otherFeet = 0;

        // SpatialElement.GetBoundarySegments: since Revit 2012. BoundarySegment.ElementId: since Revit 2016.
        IList<IList<BoundarySegment>>? loops = room.Area > 0 ? room.GetBoundarySegments(options) : null;
        if (loops is not null)
        {
            foreach (IList<BoundarySegment> loop in loops)
            {
                foreach (BoundarySegment segment in loop)
                {
                    double feet = segment.GetCurve().Length;
                    if (document.GetElement(segment.ElementId) is Wall wall)
                    {
                        long wallId = RevitElements.ToInt64(wall.Id);
                        wallLengths[wallId] = wallLengths.TryGetValue(wallId, out (Wall Wall, double Feet) existing) ? (wall, existing.Feet + feet) : (wall, feet);
                    }
                    else
                    {
                        otherFeet += feet;
                    }
                }
            }
        }

        // Openings in the walls of the room, each counted once, never taller than the finish.
        var openingByWall = new Dictionary<long, double>();
        var counted = new HashSet<long>();
        foreach (OpeningEntry entry in openings.Of(room))
        {
            long instanceId = RevitElements.ToInt64(entry.Instance.Id);
            if (entry.Instance.Host is not { } host || !wallLengths.ContainsKey(RevitElements.ToInt64(host.Id)) || !counted.Add(instanceId))
            {
                continue;
            }

            double? width = SpatialSupport.OpeningWidthFeet(entry.Instance);
            double? height = SpatialSupport.OpeningHeightFeet(entry.Instance);
            if (width is null || height is null)
            {
                continue;
            }

            double areaM2 = SpatialSupport.Metres(width.Value) * Math.Min(SpatialSupport.Metres(height.Value), heightMetres);
            long wallId = RevitElements.ToInt64(host.Id);
            openingByWall[wallId] = (openingByWall.TryGetValue(wallId, out double sum) ? sum : 0) + areaM2;
        }

        var byType = new Dictionary<long, (WallType Type, double Length, double Opening)>();
        foreach (KeyValuePair<long, (Wall Wall, double Feet)> pair in wallLengths)
        {
            long wallId = pair.Key;
            Wall wall = pair.Value.Wall;
            double feet = pair.Value.Feet;
            WallType type = wall.WallType;
            long typeId = RevitElements.ToInt64(type.Id);
            (WallType Type, double Length, double Opening) row = byType.TryGetValue(typeId, out var existing) ? existing : (type, 0, 0);
            byType[typeId] = (type, row.Length + SpatialSupport.Metres(feet), row.Opening + (openingByWall.TryGetValue(wallId, out double open) ? open : 0));
        }

        var walls = new List<WallTypeFinish>(byType.Count);
        foreach (KeyValuePair<long, (WallType Type, double Length, double Opening)> pair in byType.OrderBy(t => t.Value.Type.Name, StringComparer.Ordinal).ThenBy(t => t.Key))
        {
            long typeId = pair.Key;
            WallType type = pair.Value.Type;
            double length = pair.Value.Length;
            double opening = pair.Value.Opening;
            double gross = length * heightMetres;
            double net = SpatialMeasures.NetWallArea(length, heightMetres, opening);
            walls.Add(new WallTypeFinish(
                typeId,
                _text.Create(type.Name, DataClass.Technical),
                Math.Round(length, 3),
                Math.Round(gross, 3),
                Math.Round(opening, 3),
                Math.Round(net, 3)));
            (WallType Type, double Gross, double Openings, double Net) total = totals.TryGetValue(typeId, out var t) ? t : (type, 0, 0, 0);
            totals[typeId] = (type, total.Gross + gross, total.Openings + opening, total.Net + net);
        }

        double floor = SpatialSupport.SquareMetres(room.Area);
        return new RoomFinishInfo(
            RevitElements.ToRef(room),
            SpatialSupport.NameText(_text, room),
            SpatialSupport.NumberText(_text, room),
            SpatialSupport.LevelIdOf(room),
            Math.Round(heightMetres, 3),
            floor,
            floor,
            Math.Round(walls.Sum(w => w.NetAreaM2), 3),
            SpatialSupport.Metres(otherFeet),
            walls);
    }
}
