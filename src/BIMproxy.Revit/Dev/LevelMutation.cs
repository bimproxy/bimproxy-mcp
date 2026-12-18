// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

#if DEBUG
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Autodesk.Revit.ApplicationServices;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Transport.Rpc;

namespace BIMproxy.Revit.Dev;

/// <summary>Changes the levels, types and views of a working copy (<c>mutateLevel</c>).</summary>
internal static class LevelMutation
{
    public static MutateLevelResult Mutate(UIApplication app, MutateLevelParams request)
    {
        Document? document = app.ActiveUIDocument?.Document;
        if (document is null)
        {
            throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, "No active document is open.");
        }

        WorkingCopy.Ensure(document);

        switch (request.Action)
        {
            case "create":
                {
                    if (string.IsNullOrWhiteSpace(request.Name) || request.ElevationMetres is not { } elevationMetres)
                    {
                        throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, "'create' requires 'name' and 'elevationMetres'.");
                    }

                    using var transaction = new Transaction(document, request.TransactionName ?? "BIMproxy dev: create level");
                    transaction.Start();
                    double elevation = UnitUtils.ConvertToInternalUnits(elevationMetres, UnitTypeId.Meters);
                    Level level = Level.Create(document, elevation);
                    level.Name = request.Name;
                    transaction.Commit();
                    return new MutateLevelResult(RevitElements.ToInt64(level.Id), level.UniqueId);
                }

            case "modify":
                {
                    if (request.Id is not { } id || (request.Name is null && request.ElevationMetres is null))
                    {
                        throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, "'modify' requires 'id' and at least 'name' or 'elevationMetres'.");
                    }

                    if (document.GetElement(new ElementId(id)) is not Level level)
                    {
                        throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, "No level found with the supplied 'id'.");
                    }

                    using var transaction = new Transaction(document, request.TransactionName ?? "BIMproxy dev: modify level");
                    transaction.Start();
                    if (request.Name is not null)
                    {
                        level.Name = request.Name;
                    }

                    if (request.ElevationMetres is { } elevationMetres)
                    {
                        level.Elevation = UnitUtils.ConvertToInternalUnits(elevationMetres, UnitTypeId.Meters);
                    }

                    transaction.Commit();
                    return new MutateLevelResult(RevitElements.ToInt64(level.Id), level.UniqueId);
                }

            case "delete":
                {
                    if (request.Id is not { } id)
                    {
                        throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, "'delete' requires 'id'.");
                    }

                    if (document.GetElement(new ElementId(id)) is not Level level)
                    {
                        throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, "No level found with the supplied 'id'.");
                    }

                    using var transaction = new Transaction(document, request.TransactionName ?? "BIMproxy dev: delete level");
                    transaction.Start();
                    document.Delete(level.Id);
                    transaction.Commit();
                    return new MutateLevelResult(id, null);
                }

            case "save":
                {
                    document.Save();
                    return new MutateLevelResult(0, null);
                }

            case "wallTypeOfKind":
                return new MutateLevelResult(WallTypeOfKind(app.Application, document, request.Name), null);

            case "curtainTypeOf":
                return new MutateLevelResult(CurtainTypeOf(document, request.Name), null);

            case "floorTypeOfThickness":
                return new MutateLevelResult(FloorTypeOfThickness(document, request.Name), null);

            case "roofTypeOfKind":
                return new MutateLevelResult(BasicRoofType(document), null);

            case "rebarBarType":
                return new MutateLevelResult(RebarBarTypeOf(document), null);

            case "deleteView":
                {
                    if (request.Id is not { } deleteId || document.GetElement(new ElementId(deleteId)) is not View doomed)
                    {
                        throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, "'deleteView' requires the 'id' of a view.");
                    }

                    using var transaction = new Transaction(document, request.TransactionName ?? "BIMproxy dev: delete view");
                    transaction.Start();
                    _ = document.Delete(doomed.Id);
                    transaction.Commit();
                    return new MutateLevelResult(deleteId, null);
                }

            case "lockView3D":
                {
                    if (request.Id is not { } viewId || document.GetElement(new ElementId(viewId)) is not View3D view3D)
                    {
                        throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, "'lockView3D' requires the 'id' of a 3D view.");
                    }

                    using var transaction = new Transaction(document, request.TransactionName ?? "BIMproxy dev: lock 3D view");
                    transaction.Start();
                    view3D.SaveOrientationAndLock();
                    transaction.Commit();
                    return new MutateLevelResult(viewId, null);
                }

            default:
                throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, "Unknown action; expected 'create', 'modify', 'delete', 'save', 'wallTypeOfKind', 'curtainTypeOf', 'roofTypeOfKind', 'floorTypeOfThickness', 'rebarBarType', 'deleteView' or 'lockView3D'.");
        }
    }

    // Id of a mullion or panel type chosen by what the type holds, never by its localized name: "MullionRectangular"
    // (has the rectangular width parameter), "PanelGlazed" (has the system panel thickness), "PanelEmpty" (has none).
    // Lowest id first; with no match, the lowest id of the category.
    private static long CurtainTypeOf(Document document, string? kind)
    {
        (BuiltInCategory category, BuiltInParameter? parameter, bool wanted) = kind?.ToUpperInvariant() switch
        {
            "MULLIONRECTANGULAR" => (BuiltInCategory.OST_CurtainWallMullions, BuiltInParameter.RECT_MULLION_WIDTH1, true),
            "PANELGLAZED" => (BuiltInCategory.OST_CurtainWallPanels, BuiltInParameter.CURTAIN_WALL_SYSPANEL_THICKNESS, true),
            "PANELEMPTY" => (BuiltInCategory.OST_CurtainWallPanels, BuiltInParameter.CURTAIN_WALL_SYSPANEL_THICKNESS, false),
            _ => throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, "'curtainTypeOf' requires 'name': MullionRectangular, PanelGlazed or PanelEmpty."),
        };

        List<ElementType> types = new FilteredElementCollector(document).OfCategory(category).WhereElementIsElementType()
            .Cast<ElementType>().OrderBy(t => RevitElements.ToInt64(t.Id)).ToList();
        ElementType? match = types.FirstOrDefault(t => (t.get_Parameter(parameter!.Value) is not null) == wanted) ?? types.FirstOrDefault();
        return match is null
            ? throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, "The model holds no type of this category.")
            : RevitElements.ToInt64(match.Id);
    }

    // Id of the floor type whose structure is as thick as 'name' (metres, invariant culture), lowest id first.
    private static long FloorTypeOfThickness(Document document, string? metres)
    {
        if (!double.TryParse(metres, NumberStyles.Float, CultureInfo.InvariantCulture, out double wanted))
        {
            throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, "'floorTypeOfThickness' requires 'name': a thickness in metres.");
        }

        double wantedFeet = UnitUtils.ConvertToInternalUnits(wanted, UnitTypeId.Meters);
        FloorType? match = new FilteredElementCollector(document).OfClass(typeof(FloorType)).Cast<FloorType>()
            .OrderBy(t => RevitElements.ToInt64(t.Id)).FirstOrDefault(t => t.GetCompoundStructure() is { } structure && Math.Abs(structure.GetWidth() - wantedFeet) < 1e-4);
        return match is null
            ? throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, "The model holds no floor type of this thickness.")
            : RevitElements.ToInt64(match.Id);
    }

    // Id of the first rebar bar type, a 12 mm one created when the model has none (the model is left with it).
    private static long RebarBarTypeOf(Document document)
    {
        Autodesk.Revit.DB.Structure.RebarBarType? existing = new FilteredElementCollector(document).OfClass(typeof(Autodesk.Revit.DB.Structure.RebarBarType))
            .Cast<Autodesk.Revit.DB.Structure.RebarBarType>().OrderBy(t => RevitElements.ToInt64(t.Id)).FirstOrDefault();
        if (existing is not null)
        {
            return RevitElements.ToInt64(existing.Id);
        }

        using var transaction = new Transaction(document, "BIMproxy dev: rebar bar type");
        transaction.Start();
        var created = (Autodesk.Revit.DB.Structure.RebarBarType)document.GetElement(Autodesk.Revit.DB.Structure.RebarBarType.CreateDefaultRebarBarType(document));
        created.StandardBendDiameter = UnitUtils.ConvertToInternalUnits(100, UnitTypeId.Millimeters);
        created.StandardHookBendDiameter = UnitUtils.ConvertToInternalUnits(100, UnitTypeId.Millimeters);
        created.StirrupTieBendDiameter = UnitUtils.ConvertToInternalUnits(60, UnitTypeId.Millimeters);
        created.BarNominalDiameter = UnitUtils.ConvertToInternalUnits(12, UnitTypeId.Millimeters);
        created.BarModelDiameter = UnitUtils.ConvertToInternalUnits(12, UnitTypeId.Millimeters);
        transaction.Commit();
        return RevitElements.ToInt64(created.Id);
    }

    // Id of a basic roof type (a compound structure, not a sloped glazing system), lowest id first.
    private static long BasicRoofType(Document document)
    {
        RoofType? match = new FilteredElementCollector(document).OfClass(typeof(RoofType)).Cast<RoofType>()
            .OrderBy(t => RevitElements.ToInt64(t.Id)).FirstOrDefault(t => t.GetCompoundStructure() is not null);
        return match is null
            ? throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, "The model holds no basic roof type.")
            : RevitElements.ToInt64(match.Id);
    }

    // Id of a wall type of the kind ("Basic", "Curtain", "Stacked"); a missing curtain or stacked type is copied from
    // the types of a new project of the default template.
    private static long WallTypeOfKind(Application app, Document document, string? kind)
    {
        if (!Enum.TryParse(kind, ignoreCase: true, out WallKind wanted) || wanted == WallKind.Unknown)
        {
            throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, "'wallTypeOfKind' requires 'name': Basic, Curtain or Stacked.");
        }

        WallType? existing = new FilteredElementCollector(document).OfClass(typeof(WallType)).Cast<WallType>().FirstOrDefault(t => t.Kind == wanted);
        if (existing is not null)
        {
            return RevitElements.ToInt64(existing.Id);
        }

        string template = app.DefaultProjectTemplate;
        if (string.IsNullOrEmpty(template) || !File.Exists(template))
        {
            throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, "No default project template to copy a wall type from.");
        }

        Document source = app.NewProjectDocument(template);
        try
        {
            WallType? from = new FilteredElementCollector(source).OfClass(typeof(WallType)).Cast<WallType>().FirstOrDefault(t => t.Kind == wanted);
            if (from is null)
            {
                throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, "The default template holds no wall type of this kind.");
            }

            using var transaction = new Transaction(document, "BIMproxy dev: wall type from the template");
            transaction.Start();
            _ = ElementTransformUtils.CopyElements(source, new List<ElementId> { from.Id }, document, Transform.Identity, new CopyPasteOptions());
            transaction.Commit();
        }
        finally
        {
            source.Close(false);
        }

        WallType copied = new FilteredElementCollector(document).OfClass(typeof(WallType)).Cast<WallType>().First(t => t.Kind == wanted);
        return RevitElements.ToInt64(copied.Id);
    }
}

internal sealed record MutateLevelParams(string Action, long? Id, string? Name, double? ElevationMetres, string? TransactionName);

internal sealed record MutateLevelResult(long Id, string? UniqueId);
#endif
