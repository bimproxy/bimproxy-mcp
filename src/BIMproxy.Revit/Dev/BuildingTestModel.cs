// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

#if DEBUG
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.ApplicationServices;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using Autodesk.Revit.DB.Structure;

namespace BIMproxy.Revit.Dev;

/// <summary>Generates <c>BIMproxy-Test-Building.rvt</c>, the acceptance test model.</summary>
internal static class BuildingTestModel
{
    /// <summary>Levels of the Building acceptance test model.</summary>
    public static readonly IReadOnlyList<(string Name, double Elevation)> Levels =
    [
        ("B L00", 0.0),
        ("B L01", 3.2),
        ("B Roof", 6.4),
    ];

    public static string Create(Application app, string template, string path, string revitLinkPath)
    {
        Document document = app.NewProjectDocument(template);
        try
        {
            // A relative link path needs a host location: save next to the linked file before linking.
            document.SaveAs(path, new SaveAsOptions { OverwriteExistingFile = true });

            using (var transaction = new Transaction(document, "BIMproxy: generate building test model"))
            {
                transaction.Start();

                // Levels: B L00 (0 m), B L01 (3.2 m), B Roof (6.4 m).
                List<Level> existing = new FilteredElementCollector(document)
                    .OfClass(typeof(Level))
                    .Cast<Level>()
                    .OrderBy(level => level.ProjectElevation)
                    .ToList();

                var levels = new List<Level>(Levels.Count);
                for (int i = 0; i < Levels.Count; i++)
                {
                    double elevation = UnitUtils.ConvertToInternalUnits(Levels[i].Elevation, UnitTypeId.Meters);
                    Level level = i < existing.Count ? existing[i] : Level.Create(document, elevation);
                    level.Elevation = elevation;
                    level.Name = Levels[i].Name;
                    levels.Add(level);
                }

                for (int i = Levels.Count; i < existing.Count; i++)
                {
                    document.Delete(existing[i].Id);
                }

                // Floor plans: one per level; keep B L01 plan to place on the sheet.
                ViewFamilyType? floorPlanType = new FilteredElementCollector(document)
                    .OfClass(typeof(ViewFamilyType))
                    .Cast<ViewFamilyType>()
                    .FirstOrDefault(vft => vft.ViewFamily == ViewFamily.FloorPlan);

                var floorPlansByLevel = new Dictionary<ElementId, ViewPlan>();
                foreach (ViewPlan existingPlan in new FilteredElementCollector(document)
                    .OfClass(typeof(ViewPlan))
                    .Cast<ViewPlan>()
                    .Where(view => !view.IsTemplate && view.ViewType == ViewType.FloorPlan && view.GenLevel is not null))
                {
                    if (!floorPlansByLevel.ContainsKey(existingPlan.GenLevel.Id))
                    {
                        floorPlansByLevel[existingPlan.GenLevel.Id] = existingPlan;
                    }
                }

                if (floorPlanType is not null)
                {
                    foreach (Level level in levels)
                    {
                        if (!floorPlansByLevel.ContainsKey(level.Id))
                        {
                            floorPlansByLevel[level.Id] = ViewPlan.Create(document, floorPlanType.Id, level.Id);
                        }
                    }
                }

                // Every plan shows the latest phase, where the generated elements are built.
                foreach (ViewPlan plan in floorPlansByLevel.Values)
                {
                    Vision.VisionViews.ShowLatestPhase(document, plan);
                }

                // Resolve wall, floor, door and window types from the template (never load external files).
                WallType wallType = new FilteredElementCollector(document)
                    .OfClass(typeof(WallType))
                    .Cast<WallType>()
                    .FirstOrDefault(wt => wt.Kind == WallKind.Basic)
                    ?? new FilteredElementCollector(document)
                        .OfClass(typeof(WallType))
                        .Cast<WallType>()
                        .First();

                FloorType? floorType = new FilteredElementCollector(document)
                    .OfClass(typeof(FloorType))
                    .Cast<FloorType>()
                    .FirstOrDefault();

                FamilySymbol? doorSymbol = FindHostedSymbol(document, BuiltInCategory.OST_Doors);
                FamilySymbol? windowSymbol = FindHostedSymbol(document, BuiltInCategory.OST_Windows);
                bool activatedAny = false;
                if (doorSymbol is not null && !doorSymbol.IsActive)
                {
                    doorSymbol.Activate();
                    activatedAny = true;
                }

                if (windowSymbol is not null && !windowSymbol.IsActive)
                {
                    windowSymbol.Activate();
                    activatedAny = true;
                }

                if (activatedAny)
                {
                    document.Regenerate();
                }

                double m20 = UnitUtils.ConvertToInternalUnits(20.0, UnitTypeId.Meters);
                double m12 = UnitUtils.ConvertToInternalUnits(12.0, UnitTypeId.Meters);
                double m8 = UnitUtils.ConvertToInternalUnits(8.0, UnitTypeId.Meters);
                double m6 = UnitUtils.ConvertToInternalUnits(6.0, UnitTypeId.Meters);
                double m4 = UnitUtils.ConvertToInternalUnits(4.0, UnitTypeId.Meters);
                double m3 = UnitUtils.ConvertToInternalUnits(3.0, UnitTypeId.Meters);
                double m9 = UnitUtils.ConvertToInternalUnits(9.0, UnitTypeId.Meters);
                double m14 = UnitUtils.ConvertToInternalUnits(14.0, UnitTypeId.Meters);
                double wallHeight = UnitUtils.ConvertToInternalUnits(3.2, UnitTypeId.Meters);
                double windowSill = UnitUtils.ConvertToInternalUnits(1.0, UnitTypeId.Meters);

                for (int floorIndex = 0; floorIndex < 2; floorIndex++)
                {
                    Level level = levels[floorIndex];
                    double z = level.Elevation;
                    string prefix = floorIndex == 0 ? "B-L00" : "B-L01";

                    Wall south = CreateBuildingWall(document, wallType, level, new XYZ(0, 0, z), new XYZ(m20, 0, z), wallHeight, prefix + "-W1", floorIndex == 1 ? "Fire rating EI 60" : null);
                    Wall east = CreateBuildingWall(document, wallType, level, new XYZ(m20, 0, z), new XYZ(m20, m12, z), wallHeight, prefix + "-W2", null);
                    Wall north = CreateBuildingWall(document, wallType, level, new XYZ(m20, m12, z), new XYZ(0, m12, z), wallHeight, prefix + "-W3", null);
                    _ = CreateBuildingWall(document, wallType, level, new XYZ(0, m12, z), new XYZ(0, 0, z), wallHeight, prefix + "-W4", null);
                    Wall interiorV = CreateBuildingWall(document, wallType, level, new XYZ(m8, 0, z), new XYZ(m8, m12, z), wallHeight, prefix + "-W5", null);
                    _ = CreateBuildingWall(document, wallType, level, new XYZ(m8, m6, z), new XYZ(m20, m6, z), wallHeight, prefix + "-W6", null);

                    if (floorType is not null)
                    {
                        var loop = CurveLoop.Create(new List<Curve>
                        {
                            Line.CreateBound(new XYZ(0, 0, z), new XYZ(m20, 0, z)),
                            Line.CreateBound(new XYZ(m20, 0, z), new XYZ(m20, m12, z)),
                            Line.CreateBound(new XYZ(m20, m12, z), new XYZ(0, m12, z)),
                            Line.CreateBound(new XYZ(0, m12, z), new XYZ(0, 0, z)),
                        });
                        _ = Floor.Create(document, new List<CurveLoop> { loop }, floorType.Id, level.Id);
                    }

                    if (doorSymbol is not null)
                    {
                        _ = document.Create.NewFamilyInstance(new XYZ(m4, 0, z), doorSymbol, south, level, StructuralType.NonStructural);
                        _ = document.Create.NewFamilyInstance(new XYZ(m8, m3, z), doorSymbol, interiorV, level, StructuralType.NonStructural);
                    }

                    if (windowSymbol is not null)
                    {
                        _ = document.Create.NewFamilyInstance(new XYZ(m14, m12, z + windowSill), windowSymbol, north, level, StructuralType.NonStructural);
                        _ = document.Create.NewFamilyInstance(new XYZ(m20, m9, z + windowSill), windowSymbol, east, level, StructuralType.NonStructural);
                    }
                }

                document.Regenerate();

                // Rooms in all 6 closed spaces (3 per level), including canary project name and canary e-mail.
                CreateBuildingRoom(document, levels[0], new UV(m4, m6), "001", "Lobby", null);
                CreateBuildingRoom(document, levels[0], new UV(m14, m3), "002", "Meeting Room", null);
                CreateBuildingRoom(document, levels[0], new UV(m14, m9), "003", "Archive", "jean.canari@example.com");

                CreateBuildingRoom(document, levels[1], new UV(m4, m6), "101", "Office 101", null);
                CreateBuildingRoom(document, levels[1], new UV(m14, m3), "102", "Room Canary Tower", null);
                CreateBuildingRoom(document, levels[1], new UV(m14, m9), "103", "Office 103", null);

                // Project Information with the canary values of AnonymizationInRevitTests.
                ProjectInfo info = document.ProjectInformation;
                info.ClientName = "Canary Client SA";
                info.Name = "Canary Tower";
                info.Address = "1 rue du Canari 75001 Paris";
                info.Author = "Jean Canari";

                // One sheet with the B L01 floor plan placed on it.
                ViewSheet sheet = ViewSheet.Create(document, ElementId.InvalidElementId);
                sheet.SheetNumber = "A-101";
                sheet.Name = "Level 1 floor plan";
                document.Regenerate();

                if (floorPlansByLevel.TryGetValue(levels[1].Id, out ViewPlan? l01Plan)
                    && Viewport.CanAddViewToSheet(document, sheet.Id, l01Plan.Id))
                {
                    _ = Viewport.Create(document, sheet.Id, l01Plan.Id, XYZ.Zero);
                }

                // Revit link of BIMproxy-Test-Link.rvt (same placement as BIMproxy-Test-Levels.rvt).
                TestModelGenerator.AddRelativeTestLink(document, revitLinkPath);

                transaction.Commit();
            }

            TestModelGenerator.SaveGeneratedModel(document, path, alreadySavedHere: true);
            return path;
        }
        finally
        {
            document.Close(false);
        }
    }

    private static FamilySymbol? FindHostedSymbol(Document document, BuiltInCategory category)
    {
        List<FamilySymbol> symbols = new FilteredElementCollector(document)
            .OfCategory(category)
            .OfClass(typeof(FamilySymbol))
            .Cast<FamilySymbol>()
            .ToList();
        return symbols.FirstOrDefault(s => s.Family.FamilyPlacementType == FamilyPlacementType.OneLevelBasedHosted)
            ?? symbols.FirstOrDefault();
    }

    private static Wall CreateBuildingWall(
        Document document,
        WallType wallType,
        Level level,
        XYZ start,
        XYZ end,
        double heightInternal,
        string mark,
        string? comment)
    {
        Line curve = Line.CreateBound(start, end);
        Wall wall = Wall.Create(document, curve, wallType.Id, level.Id, heightInternal, offset: 0.0, flip: false, structural: false);
        wall.get_Parameter(BuiltInParameter.WALL_ATTR_ROOM_BOUNDING)?.Set(1);
        wall.get_Parameter(BuiltInParameter.ALL_MODEL_MARK)?.Set(mark);
        if (comment is not null)
        {
            wall.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.Set(comment);
        }

        return wall;
    }

    private static void CreateBuildingRoom(Document document, Level level, UV point, string number, string name, string? comment)
    {
        Room room = document.Create.NewRoom(level, point);
        room.Number = number;
        room.Name = name;
        if (comment is not null)
        {
            room.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.Set(comment);
        }
    }
}
#endif
