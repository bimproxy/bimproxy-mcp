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
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Architecture;
using BIMproxy.Core.Content;
using BIMproxy.Core.Errors;
using BIMproxy.Revit.Commands.Walls;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Architecture;

/// <summary>Handler for <c>create_rooms_in_closed_areas</c> (architecture, Write): <c>NewRooms2</c> on a level and phase.</summary>
public sealed class CreateRoomsInClosedAreasHandler : RevitWriteHandler<CreateRoomsInClosedAreasRequest, CreateRoomsInClosedAreasResult>
{
    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    /// <param name="text">Model text factory.</param>
    public CreateRoomsInClosedAreasHandler(ToolHandlerServices services, ModelTextFactory text)
        : base(services)
    {
        _text = text ?? throw new ArgumentNullException(nameof(text));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => SpatialTools.CreateRoomsInClosedAreas;

    /// <inheritdoc />
    protected override JsonTypeInfo<CreateRoomsInClosedAreasRequest> RequestTypeInfo => ContractsJsonContext.Default.CreateRoomsInClosedAreasRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<WriteResult<CreateRoomsInClosedAreasResult>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseWriteResultCreateRoomsInClosedAreasResult;

    /// <inheritdoc />
    protected override UnitsInfo? Units => UnitsInfo.MetresProject;

    /// <inheritdoc />
    protected override WritePlan Plan(WriteContext<CreateRoomsInClosedAreasRequest> context)
    {
        Document document = context.Document.Document;
        (Level level, Phase phase) = Validate(document, context.Request);

        int free = SpatialSupport.CountCircuits(document, level, phase, freeOnly: true);
        return new WritePlan(
            free,
            0,
            0,
            DeletedElementKinds.None,
            string.Format(CultureInfo.InvariantCulture, "Place a room in each of up to {0} closed area(s) without a room.", free));
    }

    /// <inheritdoc />
    protected override CreateRoomsInClosedAreasResult Apply(WriteContext<CreateRoomsInClosedAreasRequest> context)
    {
        Document document = context.Document.Document;
        CreateRoomsInClosedAreasRequest request = context.Request;
        (Level level, Phase phase) = Validate(document, request);
        string? prefix = SpatialSupport.Trimmed(request.NamePrefix);

        List<Room> existing;
        using (var collector = new FilteredElementCollector(document))
        {
            existing = collector.OfCategory(BuiltInCategory.OST_Rooms).WhereElementIsNotElementType().OfType<Room>().ToList();
        }

        int deletedZeroArea = 0;
        List<Room> created = context.Transaction("BIMproxy: create rooms in closed areas", () =>
        {
            // Creation.Document.NewRooms2(Level, Phase): since Revit 2013.
            ICollection<ElementId>? ids = document.Create.NewRooms2(level, phase);
            document.Regenerate();
            List<Room> rooms = (ids ?? []).Select(id => document.GetElement(id)).OfType<Room>().ToList();

            // A circuit that is not properly enclosed (for example a chain of walls that does not close) gets a room without area:
            // Revit reports "not in a properly enclosed region" for it. Such rooms are not closed areas: remove them again.
            List<ElementId> notEnclosed = rooms.Where(r => r.Area <= 0).Select(r => r.Id).ToList();
            if (notEnclosed.Count > 0)
            {
                // Document.Delete(ICollection<ElementId>): old API.
                _ = document.Delete(notEnclosed);
                deletedZeroArea = notEnclosed.Count;
                rooms = rooms.Where(r => r.IsValidObject).ToList();
            }

            // NewRooms2 places one room in each circuit of the requested phase that has none (the same circuits as Plan counts).
            // Rooms of other phases are independent of them and are never deleted.
            Number(rooms, existing, request.StartNumber, prefix);
            document.Regenerate();
            return rooms;
        });

        foreach (Room room in created)
        {
            context.RecordCreated(room);
        }

        if (deletedZeroArea > 0)
        {
            context.Warn(
                "rooms_without_area_deleted",
                string.Format(CultureInfo.InvariantCulture, "{0} room(s) Revit created without area (not in a properly enclosed region) were deleted again.", deletedZeroArea));
        }

        return new CreateRoomsInClosedAreasResult(
            RevitElements.ToRef(level),
            RevitElements.ToRef(phase),
            created.Select(r => new CreatedRoom(
                RevitElements.ToRef(r),
                SpatialSupport.NameText(_text, r),
                SpatialSupport.NumberText(_text, r),
                SpatialSupport.SquareMetres(r.Area))).ToList(),
            deletedZeroArea);
    }

    private static void Number(List<Room> created, List<Room> existing, int? startNumber, string? prefix)
    {
        if (startNumber is null && prefix is null)
        {
            return;
        }

        var used = new HashSet<string>(existing.Select(r => r.Number), StringComparer.OrdinalIgnoreCase);
        int next = startNumber ?? 0;
        foreach (Room room in created.OrderBy(r => RevitElements.ToInt64(r.Id)))
        {
            if (startNumber is not null)
            {
                while (used.Contains(next.ToString(CultureInfo.InvariantCulture)))
                {
                    next++;
                }

                room.Number = next.ToString(CultureInfo.InvariantCulture);
                _ = used.Add(room.Number);
                next++;
            }

            if (prefix is not null)
            {
                room.Name = prefix + " " + room.Number;
            }
        }
    }

    private static (Level Level, Phase Phase) Validate(Document document, CreateRoomsInClosedAreasRequest request)
    {
        Level level = WallSupport.ResolveLevel(document, request.LevelId, "levelId");
        Phase phase = SpatialSupport.ResolvePhase(document, request.PhaseId, level);
        SpatialSupport.CheckLength(request.NamePrefix, "namePrefix");
        if (request.StartNumber is < 0 or > 999999)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'startNumber' must be between 0 and 999999.", "Use a whole number such as 101.");
        }

        return (level, phase);
    }
}
