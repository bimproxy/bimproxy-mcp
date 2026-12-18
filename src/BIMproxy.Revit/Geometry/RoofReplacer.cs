// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Autodesk.Revit.DB;
using BIMproxy.Core.Errors;
using BIMproxy.Contracts.Responses;
using BIMproxy.Revit.Compatibility;

namespace BIMproxy.Revit.Geometry;

/// <summary>
/// Makes a footprint roof again when Revit does not let its sketch be edited in place: the same type, level, offset, slopes and
/// writable parameters, the walls attached to the old one attached to the new one. Also what undo needs to bring the old one back.
/// </summary>
internal static class RoofReplacer
{
    // Parameters that Revit derives from the sketch or that the creation sets itself.
    private static readonly HashSet<BuiltInParameter> Skipped =
    [
        BuiltInParameter.ROOF_BASE_LEVEL_PARAM,
        BuiltInParameter.ROOF_LEVEL_OFFSET_PARAM,
        BuiltInParameter.ELEM_TYPE_PARAM,
        BuiltInParameter.ELEM_FAMILY_AND_TYPE_PARAM,
        BuiltInParameter.ELEM_FAMILY_PARAM,
    ];

    private sealed record StoredParameter(long Id, string Storage, string? Text, double? Number, long? Reference);

    private sealed record Snapshot(long TypeId, long LevelId, double OffsetFeet, string Sketch, List<StoredParameter> Parameters, List<long> TopWalls, List<long> BaseWalls);

    /// <summary>Tells whether Revit lets the sketch of <paramref name="owner"/> be edited in place.</summary>
    public static bool CanEditInPlace(Document document, Element owner)
    {
        Sketch? sketch = SketchReader.SketchOf(document, owner);
        if (sketch is null)
        {
            return false;
        }

        using var scope = new SketchEditScope(document, "BIMproxy sketch probe");
        return scope.IsSketchEditingSupported(sketch.Id);
    }

    /// <summary>Takes the snapshot of a roof as JSON, for undo.</summary>
    public static string Capture(Document document, FootPrintRoof roof, SketchContent sketch)
    {
        var parameters = new List<StoredParameter>();
        foreach (Parameter parameter in roof.Parameters)
        {
            if (parameter.IsReadOnly || !parameter.HasValue || parameter.Definition is InternalDefinition { BuiltInParameter: { } builtIn } && Skipped.Contains(builtIn))
            {
                continue;
            }

            long id = RevitElements.ToInt64(parameter.Id);
            switch (parameter.StorageType)
            {
                case StorageType.String:
                    parameters.Add(new StoredParameter(id, "text", parameter.AsString(), null, null));
                    break;
                case StorageType.Integer:
                    parameters.Add(new StoredParameter(id, "int", null, parameter.AsInteger(), null));
                    break;
                case StorageType.Double:
                    parameters.Add(new StoredParameter(id, "double", null, parameter.AsDouble(), null));
                    break;
                case StorageType.ElementId:
                    parameters.Add(new StoredParameter(id, "id", null, null, RevitElements.ToInt64(parameter.AsElementId())));
                    break;
            }
        }

        var snapshot = new Snapshot(
            RevitElements.ToInt64(roof.GetTypeId()),
            RevitElements.ToInt64(roof.get_Parameter(BuiltInParameter.ROOF_BASE_LEVEL_PARAM)?.AsElementId() ?? ElementId.InvalidElementId),
            roof.get_Parameter(BuiltInParameter.ROOF_LEVEL_OFFSET_PARAM)?.AsDouble() ?? 0.0,
            SketchWriter.Store(sketch),
            parameters,
            AttachedWalls(document, roof, top: true),
            AttachedWalls(document, roof, top: false));
        return JsonSerializer.Serialize(snapshot);
    }

    /// <summary>Makes the roof of a snapshot again, drawn with the loops and slopes of its sketch; returns it.</summary>
    public static FootPrintRoof Recreate(Document document, string json)
    {
        Snapshot snapshot = JsonSerializer.Deserialize<Snapshot>(json)
            ?? throw new BimproxyException(ErrorCodes.UndoConflict, "The stored roof cannot be read.", "Use native Ctrl+Z in Revit.");
        (IReadOnlyList<IReadOnlyList<Curve>> loops, IReadOnlyList<IReadOnlyList<RoofEdgeState?>> states) = SketchWriter.Load(snapshot.Sketch);
        FootPrintRoof roof = Create(document, new ElementId(snapshot.TypeId), new ElementId(snapshot.LevelId), snapshot.OffsetFeet, loops, states);
        CopyParameters(roof, snapshot.Parameters);
        Attach(document, roof, snapshot.TopWalls, top: true);
        Attach(document, roof, snapshot.BaseWalls, top: false);
        return roof;
    }

    /// <summary>Makes a footprint roof of the type and level of <paramref name="from"/>, with the loops and slopes asked.</summary>
    public static FootPrintRoof CreateLike(
        Document document,
        FootPrintRoof from,
        string snapshotJson,
        IReadOnlyList<IReadOnlyList<Curve>> loops,
        IReadOnlyList<IReadOnlyList<RoofEdgeState?>> states)
    {
        Snapshot snapshot = JsonSerializer.Deserialize<Snapshot>(snapshotJson)!;
        FootPrintRoof roof = Create(document, from.GetTypeId(), new ElementId(snapshot.LevelId), snapshot.OffsetFeet, loops, states);
        CopyParameters(roof, snapshot.Parameters);
        Attach(document, roof, snapshot.TopWalls, top: true);
        Attach(document, roof, snapshot.BaseWalls, top: false);
        return roof;
    }

    /// <summary>Gets the walls attached to the roof of a snapshot, for the result.</summary>
    public static IReadOnlyList<long> WallsOf(string snapshotJson)
    {
        Snapshot snapshot = JsonSerializer.Deserialize<Snapshot>(snapshotJson)!;
        return [.. snapshot.TopWalls.Concat(snapshot.BaseWalls).Distinct()];
    }

    private static FootPrintRoof Create(
        Document document,
        ElementId typeId,
        ElementId levelId,
        double offsetFeet,
        IReadOnlyList<IReadOnlyList<Curve>> loops,
        IReadOnlyList<IReadOnlyList<RoofEdgeState?>> states)
    {
        if (document.GetElement(typeId) is not RoofType type || document.GetElement(levelId) is not Level level)
        {
            throw new BimproxyException(ErrorCodes.RevitFailure, "The type or the level of the roof no longer exists.", "Pick them again with create_roof.");
        }

        var footprint = new CurveArray();
        foreach (IReadOnlyList<Curve> loop in loops)
        {
            foreach (Curve curve in loop)
            {
                footprint.Append(curve);
            }
        }

        var edges = new ModelCurveArray();
        FootPrintRoof roof = document.Create.NewFootPrintRoof(footprint, level, type, out edges);
        roof.get_Parameter(BuiltInParameter.ROOF_LEVEL_OFFSET_PARAM)?.Set(offsetFeet);
        SketchWriter.ApplySlopes(document, roof, loops, states);
        return roof;
    }

    private static List<long> AttachedWalls(Document document, Element roof, bool top)
    {
        var ids = new List<long>();
        long own = RevitElements.ToInt64(roof.Id);
        using var walls = new FilteredElementCollector(document);
        foreach (Wall wall in walls.OfClass(typeof(Wall)).Cast<Wall>())
        {
            if (WallAttachmentCompatibility.GetIds(wall, top).Contains(own))
            {
                ids.Add(RevitElements.ToInt64(wall.Id));
            }
        }

        return ids;
    }

    private static void Attach(Document document, Element roof, IEnumerable<long> wallIds, bool top)
    {
        foreach (long id in wallIds)
        {
            if (document.GetElement(new ElementId(id)) is Wall wall && WallAttachmentCompatibility.IsSupported)
            {
                WallAttachmentCompatibility.Add(wall, roof.Id, top);
            }
        }
    }

    private static void CopyParameters(Element target, IEnumerable<StoredParameter> parameters)
    {
        foreach (StoredParameter stored in parameters)
        {
            Parameter? parameter = target.Parameters.Cast<Parameter>().FirstOrDefault(p => RevitElements.ToInt64(p.Id) == stored.Id);
            if (parameter is null || parameter.IsReadOnly)
            {
                continue;
            }

            switch (stored.Storage)
            {
                case "text" when parameter.StorageType == StorageType.String:
                    parameter.Set(stored.Text ?? string.Empty);
                    break;
                case "int" when parameter.StorageType == StorageType.Integer:
                    parameter.Set((int)Math.Round(stored.Number ?? 0, 0, MidpointRounding.AwayFromZero));
                    break;
                case "double" when parameter.StorageType == StorageType.Double:
                    parameter.Set(stored.Number ?? 0);
                    break;
                case "id" when parameter.StorageType == StorageType.ElementId && stored.Reference is { } reference:
                    parameter.Set(new ElementId(reference));
                    break;
            }
        }
    }
}
