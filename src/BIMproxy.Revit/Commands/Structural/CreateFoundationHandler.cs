// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Structural;
using BIMproxy.Core.Content;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Privacy;
using BIMproxy.Revit.Commands.Walls;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Structural;

/// <summary>Handler for <c>create_foundation</c> (structure, Write): isolated footings and continuous wall footings.</summary>
public sealed class CreateFoundationHandler : RevitWriteHandler<CreateFoundationRequest, CreateFoundationResult>
{
    private const int MaxFoundations = 200;

    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    /// <param name="text">Model text factory.</param>
    public CreateFoundationHandler(ToolHandlerServices services, ModelTextFactory text)
        : base(services)
    {
        _text = text ?? throw new ArgumentNullException(nameof(text));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => Structure2Tools.CreateFoundation;

    /// <inheritdoc />
    protected override JsonTypeInfo<CreateFoundationRequest> RequestTypeInfo => ContractsJsonContext.Default.CreateFoundationRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<WriteResult<CreateFoundationResult>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseWriteResultCreateFoundationResult;

    /// <inheritdoc />
    protected override UnitsInfo? Units => UnitsInfo.MetresProject;

    /// <inheritdoc />
    protected override WritePlan Plan(WriteContext<CreateFoundationRequest> context)
    {
        Validated v = Validate(context.Document.Document, context.Request);
        return new WritePlan(v.Count, 0, 0, DeletedElementKinds.None, string.Format(CultureInfo.InvariantCulture, "Create {0} foundation(s).", v.Count));
    }

    /// <inheritdoc />
    protected override CreateFoundationResult Apply(WriteContext<CreateFoundationRequest> context)
    {
        Document document = context.Document.Document;
        Validated v = Validate(document, context.Request);

        var elements = new List<Element>(v.Count);
        List<CreatedFoundation> created = context.Transaction("BIMproxy: create foundations", () =>
        {
            // Records are made after the commit: a rollback must not leave recorded ids behind.
            elements.Clear();
            var result = new List<CreatedFoundation>(v.Count);
            if (v.WallType is { } wallType)
            {
                foreach (Wall wall in v.Walls)
                {
                    WallFoundation foundation = CreateWallFoundation(document, wallType, wall);
                    elements.Add(foundation);
                    result.Add(new CreatedFoundation(RevitElements.ToRef(foundation), RevitElements.ToRef(wall), null, null));
                }
            }
            else
            {
                StructureSupport.Activate(v.Symbol!);
                foreach (FootingSite site in v.Sites)
                {
                    FamilyInstance footing = CreateFooting(document, v.Symbol!, site);
                    elements.Add(footing);
                    (double x, double y) = StructureSupport.ToProject(document, site.Point);
                    result.Add(new CreatedFoundation(RevitElements.ToRef(footing), site.Column is null ? null : RevitElements.ToRef(site.Column), x, y));
                }
            }

            document.Regenerate();
            return result;
        });

        foreach (Element element in elements)
        {
            context.RecordCreated(element);
        }

        foreach (long skippedId in v.SkippedColumns)
        {
            context.Warn("foundation_exists", "Column " + skippedId.ToString(CultureInfo.InvariantCulture) + " already has a foundation at its base: skipped.");
        }

        ElementType type = (ElementType?)v.WallType ?? v.Symbol!;
        return new CreateFoundationResult(
            context.Request.Kind,
            RevitElements.ToRef(type),
            _text.Create(type.Name, DataClass.Technical),
            created);
    }

    private static WallFoundation CreateWallFoundation(Document document, WallFoundationType type, Wall wall)
    {
        try
        {
            // WallFoundation.Create(Document, ElementId, ElementId): since Revit 2017.
            return WallFoundation.Create(document, type.Id, wall.Id)
                ?? throw new BimproxyException(ErrorCodes.RevitFailure, "Revit did not create the wall foundation.", "Check that the wall is vertical and has no foundation yet.");
        }
        catch (Autodesk.Revit.Exceptions.InvalidOperationException ex)
        {
            throw new BimproxyException(
                ErrorCodes.RevitFailure,
                "Revit refused the foundation of a wall in its current state.",
                "Check that the wall is not already supported by a foundation and is not a curtain wall.",
                ex);
        }
        catch (Autodesk.Revit.Exceptions.ArgumentException ex)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Revit refused the wall or the wall foundation type.",
                "Pass straight, vertical walls and a wall foundation type of this document.",
                ex);
        }
    }

    private static FamilyInstance CreateFooting(Document document, FamilySymbol symbol, FootingSite site)
    {
        try
        {
            // Creation.Document.NewFamilyInstance(XYZ, FamilySymbol, Level, StructuralType): since Revit 2013.
            return document.Create.NewFamilyInstance(site.Point, symbol, site.Level, StructuralType.Footing);
        }
        catch (Autodesk.Revit.Exceptions.InvalidOperationException ex)
        {
            throw new BimproxyException(
                ErrorCodes.RevitFailure,
                "Revit could not place the footing in the current state of the model.",
                "Check that the type is active and that the point is not inside another footing.",
                ex);
        }
        catch (Autodesk.Revit.Exceptions.ArgumentException ex)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Revit refused to place the footing at one of the positions.",
                "Check the footing type, the level and the position.",
                ex);
        }
    }

    private static Validated Validate(Document document, CreateFoundationRequest request)
    {
        if (string.Equals(request.Kind, FoundationKinds.Wall, StringComparison.Ordinal))
        {
            return ValidateWalls(document, request);
        }

        if (string.Equals(request.Kind, FoundationKinds.Isolated, StringComparison.Ordinal))
        {
            return ValidateIsolated(document, request);
        }

        throw new BimproxyException(ErrorCodes.InvalidArguments, "Unknown 'kind'.", "Use 'isolated' or 'wall'.");
    }

    private static Validated ValidateWalls(Document document, CreateFoundationRequest request)
    {
        if (request.WallIds is null)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "Kind 'wall' needs 'wallIds'.", "Pass the walls from query_elements.");
        }

        List<long> ids = Structure2Support.Ids(request.WallIds, "wallIds", MaxFoundations);
        WallFoundationType type = Structure2Support.ResolveType<WallFoundationType>(
            document, request.TypeId, "wall foundation type", "typeId", "Load or create a wall foundation type in Revit (Structure > Foundation > Wall).");
        var walls = new List<Wall>(ids.Count);
        foreach (long id in ids)
        {
            if (document.GetElement(new ElementId(id)) is not Wall wall || wall.WallType.Kind == WallKind.Curtain)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "An id of 'wallIds' is not a basic or stacked wall.",
                    "Pass walls from query_elements with category 'OST_Walls'.",
                    ErrorDetails.Technical(("id", id.ToString(CultureInfo.InvariantCulture))));
            }

            walls.Add(wall);
        }

        return new Validated(walls.Count, type, null, walls, [], []);
    }

    private static Validated ValidateIsolated(Document document, CreateFoundationRequest request)
    {
        bool byColumns = request.ColumnIds is { Count: > 0 };
        bool byPoints = request.Points is { Count: > 0 };
        if (byColumns == byPoints)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "Kind 'isolated' needs either 'columnIds' or 'points'.", "For example {\"columnIds\": [101, 102]}.");
        }

        FamilySymbol symbol = StructureSupport.ResolveSymbol(document, request.TypeId, BuiltInCategory.OST_StructuralFoundation, "structural foundation");
        // Family.FamilyPlacementType: since Revit 2013.
        if (symbol.Family.FamilyPlacementType is not (FamilyPlacementType.OneLevelBased or FamilyPlacementType.WorkPlaneBased))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'typeId' is not an isolated footing family (it is not placed at a point).",
                "Use list_types with category 'OST_StructuralFoundation' and pick an isolated footing type.");
        }

        var sites = new List<FootingSite>();
        var skipped = new List<long>();
        if (byColumns)
        {
            foreach (long id in Structure2Support.Ids(request.ColumnIds, "columnIds", MaxFoundations))
            {
                FootingSite site = SiteUnderColumn(document, id);
                if (HasFoundationAt(document, site))
                {
                    skipped.Add(id);
                    continue;
                }

                sites.Add(site);
            }
        }
        else
        {
            if (request.LevelId is not { } levelId)
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "'points' needs 'levelId'.", "Call list_levels.");
            }

            if (request.Points!.Count > MaxFoundations)
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "At most 200 foundations per call.", "Split the call.");
            }

            Level level = WallSupport.ResolveLevel(document, levelId, "levelId");
            double offset = request.Offset ?? 0;
            if (double.IsNaN(offset) || double.IsInfinity(offset))
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "'offset' must be a finite number of metres.", "For example -0.5.");
            }

            sites.AddRange(request.Points.Select(p =>
                new FootingSite(StructureSupport.ToInternal(document, p, level.Elevation + WallSupport.MetresToFeet(offset)), level, null)));
        }

        return new Validated(sites.Count, null, symbol, [], sites, skipped);
    }

    private static FootingSite SiteUnderColumn(Document document, long id)
    {
        if (document.GetElement(new ElementId(id)) is not FamilyInstance { StructuralType: StructuralType.Column } column)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "An id of 'columnIds' is not a structural column.",
                "Pass structural columns (category 'OST_StructuralColumns') from query_elements.",
                ErrorDetails.Technical(("id", id.ToString(CultureInfo.InvariantCulture))));
        }

        if (column.Location is not LocationPoint location)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "A slanted column cannot receive an isolated footing.",
                "Pass vertical columns, or place the footing with 'points'.",
                ErrorDetails.Technical(("id", id.ToString(CultureInfo.InvariantCulture))));
        }

        Level level = document.GetElement(column.get_Parameter(BuiltInParameter.FAMILY_BASE_LEVEL_PARAM)?.AsElementId() ?? ElementId.InvalidElementId) as Level
            ?? throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "A column has no base level.",
                "Set the base level of the column in Revit first.",
                ErrorDetails.Technical(("id", id.ToString(CultureInfo.InvariantCulture))));
        double baseOffset = column.get_Parameter(BuiltInParameter.FAMILY_BASE_LEVEL_OFFSET_PARAM)?.AsDouble() ?? 0;
        return new FootingSite(new XYZ(location.Point.X, location.Point.Y, level.Elevation + baseOffset), level, column);
    }

    private static bool HasFoundationAt(Document document, FootingSite site)
    {
        const double ToleranceFeet = 0.1;
        using var elementCollector1 = new FilteredElementCollector(document);
        foreach (FamilyInstance existing in elementCollector1.OfCategory(BuiltInCategory.OST_StructuralFoundation).OfClass(typeof(FamilyInstance)).Cast<FamilyInstance>())
        {
            if (existing.Location is LocationPoint lp
                && Math.Abs(lp.Point.X - site.Point.X) < ToleranceFeet
                && Math.Abs(lp.Point.Y - site.Point.Y) < ToleranceFeet
                && Math.Abs(lp.Point.Z - site.Point.Z) < ToleranceFeet + 1.0)
            {
                return true;
            }
        }

        return false;
    }

    private sealed record FootingSite(XYZ Point, Level Level, FamilyInstance? Column);

    private sealed record Validated(int Count, WallFoundationType? WallType, FamilySymbol? Symbol, List<Wall> Walls, List<FootingSite> Sites, List<long> SkippedColumns);
}
