// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

#if DEBUG
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Geometry;

namespace BIMproxy.Revit.Dev;

/// <summary>
/// Debug-only fixtures of <c>get_sketch</c>: no tool draws a curved outline, a hole, an extruded roof or a filled region yet.
/// Reached through <c>bimproxy/dev/sketch</c>; coordinates are metres in the internal frame.
/// </summary>
internal static class SketchTestModel
{
    /// <summary>Method name of the hook.</summary>
    public const string Method = IpcProtocol.DevMethodPrefix + "sketch";

    /// <summary>Runs one action on Revit's main thread (the caller is a RevitExecutor work item).</summary>
    public static JsonElement Handle(UIApplication app, JsonElement parameters)
    {
        Document document = app.ActiveUIDocument?.Document ?? throw new InvalidOperationException("No active document is open.");
        WorkingCopy.Ensure(document);
        string action = parameters.TryGetProperty("action", out JsonElement a) ? a.GetString() ?? string.Empty : string.Empty;
        return action switch
        {
            "floor" => CreateFloor(document, parameters),
            "extrusionRoof" => CreateExtrusionRoof(document, parameters),
            "filledRegion" => CreateFilledRegion(document),
            _ => throw new InvalidOperationException("Unknown sketch action: use floor, extrusionRoof or filledRegion."),
        };
    }

    // loops: [[{start:[x,y], end:[x,y], through:[x,y]?}, ...], ...]; the first loop is the outline, the others are holes.
    private static JsonElement CreateFloor(Document document, JsonElement p)
    {
        var level = document.GetElement(new ElementId(p.GetProperty("levelId").GetInt64())) as Level
            ?? throw new InvalidOperationException("levelId is not a level.");
        var loops = new List<CurveLoop>();
        foreach (JsonElement loop in p.GetProperty("loops").EnumerateArray())
        {
            var curveLoop = new CurveLoop();
            foreach (JsonElement edge in loop.EnumerateArray())
            {
                XYZ start = Point(edge.GetProperty("start"), level.Elevation);
                XYZ end = Point(edge.GetProperty("end"), level.Elevation);
                curveLoop.Append(edge.TryGetProperty("through", out JsonElement through)
                    ? Arc.Create(start, end, Point(through, level.Elevation))
                    : Line.CreateBound(start, end));
            }

            loops.Add(curveLoop);
        }

        using var transaction = new Transaction(document, "BIMproxy dev: sketch floor");
        transaction.Start();
        Floor floor = Floor.Create(document, loops, Floor.GetDefaultFloorType(document, false), level.Id);
        transaction.Commit();
        return Result(("id", RevitElements.ToInt64(floor.Id)));
    }

    // A three-point gable profile on a vertical reference plane along X at y = -20 m, 3 m above the level.
    private static JsonElement CreateExtrusionRoof(Document document, JsonElement p)
    {
        var level = document.GetElement(new ElementId(p.GetProperty("levelId").GetInt64())) as Level
            ?? throw new InvalidOperationException("levelId is not a level.");
        View view = new FilteredElementCollector(document).OfClass(typeof(ViewPlan)).Cast<View>().First(v => !v.IsTemplate);
        RoofType type = new FilteredElementCollector(document).OfClass(typeof(RoofType)).Cast<RoofType>().First();
        double z = level.Elevation + RevitUnits.ToFeet(3);
        var profile = new CurveArray();
        profile.Append(Line.CreateBound(new XYZ(RevitUnits.ToFeet(30), RevitUnits.ToFeet(-20), z), new XYZ(RevitUnits.ToFeet(33), RevitUnits.ToFeet(-20), z + RevitUnits.ToFeet(2))));
        profile.Append(Line.CreateBound(new XYZ(RevitUnits.ToFeet(33), RevitUnits.ToFeet(-20), z + RevitUnits.ToFeet(2)), new XYZ(RevitUnits.ToFeet(36), RevitUnits.ToFeet(-20), z)));

        using var transaction = new Transaction(document, "BIMproxy dev: sketch extrusion roof");
        transaction.Start();
        ReferencePlane plane = document.Create.NewReferencePlane(
            new XYZ(RevitUnits.ToFeet(30), RevitUnits.ToFeet(-20), level.Elevation),
            new XYZ(RevitUnits.ToFeet(36), RevitUnits.ToFeet(-20), level.Elevation),
            XYZ.BasisZ,
            view);
        ExtrusionRoof roof = document.Create.NewExtrusionRoof(profile, plane, level, type, 0, RevitUnits.ToFeet(4));
        transaction.Commit();
        return Result(("id", RevitElements.ToInt64(roof.Id)), ("referencePlaneId", RevitElements.ToInt64(plane.Id)));
    }

    // A 2 m square on the first plan view that is not a template.
    private static JsonElement CreateFilledRegion(Document document)
    {
        View view = new FilteredElementCollector(document).OfClass(typeof(ViewPlan)).Cast<View>().First(v => !v.IsTemplate);
        FilledRegionType type = new FilteredElementCollector(document).OfClass(typeof(FilledRegionType)).Cast<FilledRegionType>().First();
        double z = view.Origin.Z;
        double side = RevitUnits.ToFeet(2);
        XYZ[] corners = [new(0, 0, z), new(side, 0, z), new(side, side, z), new(0, side, z)];
        var loop = new CurveLoop();
        for (int i = 0; i < corners.Length; i++)
        {
            loop.Append(Line.CreateBound(corners[i], corners[(i + 1) % corners.Length]));
        }

        using var transaction = new Transaction(document, "BIMproxy dev: sketch filled region");
        transaction.Start();
        FilledRegion region = FilledRegion.Create(document, type.Id, view.Id, [loop]);
        transaction.Commit();
        return Result(("id", RevitElements.ToInt64(region.Id)), ("viewId", RevitElements.ToInt64(view.Id)));
    }

    private static XYZ Point(JsonElement xy, double z) =>
        new(RevitUnits.ToFeet(xy[0].GetDouble()), RevitUnits.ToFeet(xy[1].GetDouble()), z);

    private static JsonElement Result(params (string Name, long Value)[] values)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            foreach ((string name, long value) in values)
            {
                writer.WriteNumber(name, value);
            }

            writer.WriteEndObject();
        }

        using JsonDocument document = JsonDocument.Parse(stream.ToArray());
        return document.RootElement.Clone();
    }
}
#endif
