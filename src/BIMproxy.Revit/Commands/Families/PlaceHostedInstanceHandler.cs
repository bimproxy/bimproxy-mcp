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
using BIMproxy.Contracts.Tools.Families;
using BIMproxy.Core.Content;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Geometry;
using BIMproxy.Core.Privacy;
using BIMproxy.Core.Units;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Geometry;
using BIMproxy.Revit.Naming;
using BIMproxy.Revit.Tools;
using ModelText = BIMproxy.Contracts.Model.ModelText;

namespace BIMproxy.Revit.Commands.Families;

/// <summary>
/// <c>place_hosted_instance</c> (core, Write): places one wall-hosted door or window (<c>OST_Doors</c> or
/// <c>OST_Windows</c>) in an existing basic wall, activating an inactive symbol inside the transaction,
/// enforcing wall-fit validation, and returning the instance, host, level, and project-frame location point.
/// </summary>
public sealed class PlaceHostedInstanceHandler : RevitWriteHandler<PlaceHostedInstanceRequest, PlaceHostedInstanceResult>
{
    private const int MaxListedTypes = 50;

    private static readonly BuiltInCategory[] AllowedCategories =
    [
        BuiltInCategory.OST_Doors,
        BuiltInCategory.OST_Windows,
    ];

    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    /// <param name="text">Model text factory.</param>
    public PlaceHostedInstanceHandler(ToolHandlerServices services, ModelTextFactory text)
        : base(services)
    {
        _text = text ?? throw new ArgumentNullException(nameof(text));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => PlaceHostedInstanceTool.Descriptor;

    /// <inheritdoc />
    protected override JsonTypeInfo<PlaceHostedInstanceRequest> RequestTypeInfo =>
        ContractsJsonContext.Default.PlaceHostedInstanceRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<WriteResult<PlaceHostedInstanceResult>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseWriteResultPlaceHostedInstanceResult;

    /// <inheritdoc />
    protected override UnitsInfo? Units => UnitsInfo.MetresProject;

    /// <inheritdoc />
    protected override WritePlan Plan(WriteContext<PlaceHostedInstanceRequest> context)
    {
        ValidatedPlacement validated = Validate(context.Document.Document, context.Request);
        string kind = validated.Category == BuiltInCategory.OST_Doors ? "door" : "window";
        string summary = string.Format(
            CultureInfo.InvariantCulture,
            "Place 1 hosted {0} in wall {1}.",
            kind,
            RevitElements.ToInt64(validated.HostWall.Id));

        return new WritePlan(
            CreateCount: 1,
            ModifyCount: 1,
            DeleteCount: 0,
            DeletedKinds: DeletedElementKinds.None,
            Summary: summary);
    }

    /// <inheritdoc />
    protected override PlaceHostedInstanceResult Apply(WriteContext<PlaceHostedInstanceRequest> context)
    {
        Document document = context.Document.Document;
        ValidatedPlacement validated = Validate(document, context.Request);
        ResolvedCoordinateFrame projectFrame = validated.ProjectFrame;

        HostedInstanceSummary summary;
        try
        {
            summary = context.Transaction("BIMproxy: place hosted instance", () =>
            {
                if (!validated.Symbol.IsActive)
                {
                    // FamilySymbol.IsActive / Activate: since Revit 2014.
                    validated.Symbol.Activate();
                    document.Regenerate();
                }

                double placementZ = validated.BaseLevel.Elevation
                    + (validated.SillHeightMetres is { } sillM ? MetresToFeet(sillM) : 0.0);
                XYZ placementPoint = new(
                    validated.PointOnCurveInternal.X,
                    validated.PointOnCurveInternal.Y,
                    placementZ);

                FamilyInstance? instance;
                try
                {
                    // Creation.Document.NewFamilyInstance(XYZ, FamilySymbol, Element, Level, StructuralType): pre-2024 API.
                    instance = document.Create.NewFamilyInstance(
                        placementPoint,
                        validated.Symbol,
                        validated.HostWall,
                        validated.BaseLevel,
                        StructuralType.NonStructural);
                }
                catch (Autodesk.Revit.Exceptions.ArgumentException ex)
                {
                    throw BuildPlacementFailure(
                        ErrorCodes.InvalidArguments,
                        "Revit refused to place the hosted instance in the host wall",
                        "Verify the host wall, family type, and placement position along the wall.",
                        validated,
                        ex);
                }

                if (instance is null)
                {
                    throw BuildPlacementFailure(
                        ErrorCodes.RevitFailure,
                        "Revit returned no instance when placing the hosted opening in the host wall",
                        "Verify the opening fits in the host wall and does not conflict with existing openings.",
                        validated,
                        innerException: null);
                }

                if (validated.SillHeightMetres is { } requestedSillMetres)
                {
                    double requestedSillFeet = MetresToFeet(requestedSillMetres);
                    Parameter? sillParam = instance.get_Parameter(BuiltInParameter.INSTANCE_SILL_HEIGHT_PARAM);
                    if (sillParam is null)
                    {
                        throw new BimproxyException(
                            ErrorCodes.InvalidArguments,
                            "The selected family instance does not expose a sill height parameter.",
                            "Omit 'sillHeight' to use the family default.");
                    }

                    if (sillParam.IsReadOnly)
                    {
                        double currentSillMetres = FeetToMetres(sillParam.AsDouble());
                        if (Math.Abs(currentSillMetres - requestedSillMetres) > HostedPlacementCalculator.FitToleranceMetres)
                        {
                            throw new BimproxyException(
                                ErrorCodes.InvalidArguments,
                                "The sill height parameter of the selected family is read-only.",
                                "Omit 'sillHeight' or choose a family with a writable sill height parameter.");
                        }
                    }
                    else
                    {
                        ParameterWrites.SetParameterOrThrow(sillParam, requestedSillFeet, "the sill height");
                    }
                }

                if (context.Request.FlipFacing)
                {
                    // FamilyInstance.CanFlipFacing / flipFacing: pre-2024 API.
                    if (!instance.CanFlipFacing || !instance.flipFacing())
                    {
                        throw new BimproxyException(
                            ErrorCodes.InvalidArguments,
                            "The selected family instance does not support flipping facing orientation.",
                            "Omit 'flipFacing' or set it to false for this family.");
                    }
                }

                if (context.Request.FlipHand)
                {
                    // FamilyInstance.CanFlipHand / flipHand: pre-2024 API.
                    if (!instance.CanFlipHand || !instance.flipHand())
                    {
                        throw new BimproxyException(
                            ErrorCodes.InvalidArguments,
                            "The selected family instance does not support flipping hand orientation.",
                            "Omit 'flipHand' or set it to false for this family.");
                    }
                }

                document.Regenerate();

                context.RecordCreated(instance);
                return BuildSummary(document, instance, validated, projectFrame, placementPoint);
            });
        }
        catch (BimproxyException ex) when (ex.Code == ErrorCodes.RevitFailure)
        {
            throw EnrichRevitFailureWithDimensions(ex, validated);
        }

        return new PlaceHostedInstanceResult(CoordinateFrames.Project, summary);
    }

    private ValidatedPlacement Validate(Document document, PlaceHostedInstanceRequest request)
    {
        Wall hostWall = ResolveHostWall(document, request.HostId, out Curve wallCurve);
        Level baseLevel = ResolveWallBaseLevel(document, hostWall);
        FamilySymbol symbol = ResolveHostedSymbol(document, request, out BuiltInCategory category);

        double wallLengthMetres = FeetToMetres(wallCurve.Length);
        double wallWidthMetres = FeetToMetres(hostWall.Width);
        double wallBaseOffsetMetres = FeetToMetres(hostWall.get_Parameter(BuiltInParameter.WALL_BASE_OFFSET)?.AsDouble() ?? 0.0);
        double wallHeightMetres = FeetToMetres(hostWall.get_Parameter(BuiltInParameter.WALL_USER_HEIGHT_PARAM)?.AsDouble() ?? 0.0);

        double? typeWidthMetres = TryReadTypeWidthMetres(symbol, category);
        double? typeHeightMetres = TryReadTypeHeightMetres(symbol, category);

        ResolvedCoordinateFrame projectFrame = CoordinateFrameResolver.Resolve(document, CoordinateFrames.Project);
        (double distanceAlongWallMetres, XYZ pointOnCurveInternal) = ResolvePosition(
            request,
            wallCurve,
            wallLengthMetres,
            wallWidthMetres,
            typeWidthMetres,
            projectFrame);

        double? validatedSillMetres = null;
        if (request.SillHeight is { } requestedSill)
        {
            validatedSillMetres = HostedPlacementCalculator.ValidateSillHeight(
                requestedSill,
                wallBaseOffsetMetres,
                wallHeightMetres,
                typeHeightMetres,
                wallLengthMetres,
                typeWidthMetres);
        }
        else
        {
            HostedPlacementCalculator.ValidateVerticalFitForDefaultSill(
                wallHeightMetres,
                typeHeightMetres,
                wallLengthMetres,
                typeWidthMetres);
        }

        return new ValidatedPlacement(
            hostWall,
            baseLevel,
            symbol,
            category,
            projectFrame,
            distanceAlongWallMetres,
            pointOnCurveInternal,
            wallLengthMetres,
            typeWidthMetres,
            validatedSillMetres);
    }

    private static Wall ResolveHostWall(Document document, long hostId, out Curve wallCurve)
    {
        if (hostId <= 0)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'hostId' must be a positive 64-bit integer.",
                "Pass the ElementId of an existing wall (for example from query_elements or create_wall).");
        }

        Element? element = document.GetElement(new ElementId(hostId));
        if (element is not Wall wall)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "The requested 'hostId' was not found or is not a Wall.",
                "Pass the ElementId of an existing wall in this document.",
                ErrorDetails.Technical(("hostId", hostId.ToString(CultureInfo.InvariantCulture))));
        }

        if (wall.WallType.Kind == WallKind.Curtain)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Curtain walls cannot host standard wall-hosted doors or windows.",
                "Choose a basic (non-curtain) wall as 'hostId'.",
                ErrorDetails.Technical(("hostId", hostId.ToString(CultureInfo.InvariantCulture)), ("wallKind", wall.WallType.Kind.ToString())));
        }

        if (wall.Location is not LocationCurve { Curve: { } curve } || !curve.IsBound || curve.Length <= 0.0)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "The host wall does not have a valid bounded location curve.",
                "Choose a standard wall with a valid location curve as 'hostId'.",
                ErrorDetails.Technical(("hostId", hostId.ToString(CultureInfo.InvariantCulture))));
        }

        wallCurve = curve;
        return wall;
    }

    private static Level ResolveWallBaseLevel(Document document, Wall wall)
    {
        ElementId baseLevelId = wall.get_Parameter(BuiltInParameter.WALL_BASE_CONSTRAINT)?.AsElementId() ?? wall.LevelId;
        if (baseLevelId != ElementId.InvalidElementId && document.GetElement(baseLevelId) is Level level)
        {
            return level;
        }

        throw new BimproxyException(
            ErrorCodes.InvalidArguments,
            "The host wall does not have a valid base constraint level.",
            "Ensure the host wall is associated with a valid Level before placing hosted openings.",
            ErrorDetails.Technical(("hostId", RevitElements.ToInt64(wall.Id).ToString(CultureInfo.InvariantCulture))));
    }

    private FamilySymbol ResolveHostedSymbol(Document document, PlaceHostedInstanceRequest request, out BuiltInCategory category)
    {
        bool hasId = request.TypeId is not null;
        bool hasFamily = request.FamilyName is not null;
        bool hasType = request.TypeName is not null;

        if (hasId && (hasFamily || hasType))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Specify either 'typeId' or 'familyName' + 'typeName', not both.",
                "Pass only 'typeId', or pass both 'familyName' and 'typeName'.");
        }

        List<FamilySymbol> availableSymbols = CollectHostedDoorAndWindowSymbols(document);

        if (!hasId && !hasFamily && !hasType)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "A door or window type is required: specify 'typeId' or 'familyName' + 'typeName'.",
                "Pick one of the available wall-hosted door/window types in details.availableTypes (or call list_types for OST_Doors / OST_Windows).",
                BuildAvailableTypesDetails(availableSymbols));
        }

        if (!hasId && (!hasFamily || !hasType))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Specify both 'familyName' and 'typeName' when 'typeId' is omitted.",
                "Pass both 'familyName' and 'typeName', or pass 'typeId' from details.availableTypes.",
                BuildAvailableTypesDetails(availableSymbols));
        }

        if (hasId)
        {
            long requestedId = request.TypeId!.Value;
            if (requestedId <= 0)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "'typeId' must be a positive 64-bit integer.",
                    "Pick one of the available door/window types in details.availableTypes.",
                    BuildAvailableTypesDetails(availableSymbols));
            }

            Element? element = document.GetElement(new ElementId(requestedId));
            if (element is not FamilySymbol symbol)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "The requested 'typeId' was not found or is not a loadable family type (FamilySymbol).",
                    "Pick one of the available wall-hosted door/window types in details.availableTypes.",
                    BuildAvailableTypesDetails(availableSymbols, ("requestedTypeId", requestedId.ToString(CultureInfo.InvariantCulture))));
            }

            category = EnsureSupportedDoorOrWindowSymbol(symbol, availableSymbols);
            return symbol;
        }

        string trimmedFamily = request.FamilyName!.Trim();
        string trimmedType = request.TypeName!.Trim();
        if (trimmedFamily.Length == 0 || trimmedType.Length == 0)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'familyName' and 'typeName' must not be empty.",
                "Pick one of the available door/window types in details.availableTypes.",
                BuildAvailableTypesDetails(availableSymbols));
        }

        List<FamilySymbol> matches = availableSymbols
            .Where(s =>
                string.Equals(s.FamilyName, trimmedFamily, StringComparison.OrdinalIgnoreCase)
                && string.Equals(s.Name, trimmedType, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (matches.Count == 1)
        {
            category = matches[0].Category.BuiltInCategory;
            return matches[0];
        }

        if (matches.Count > 1)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Multiple wall-hosted door/window types match 'familyName' and 'typeName'.",
                "Pass 'typeId' to disambiguate using one of the ids listed in details.availableTypes.",
                BuildAvailableTypesDetails(matches));
        }

        // Check if a door/window symbol matched by name exists but is face-based or unhosted (give a targeted reason).
        using var elementCollector1 = new FilteredElementCollector(document);
        FamilySymbol? unsupportedDoorOrWindow = elementCollector1
            .WherePasses(new ElementMulticategoryFilter(AllowedCategories))
            .OfClass(typeof(FamilySymbol))
            .Cast<FamilySymbol>()
            .FirstOrDefault(s =>
                string.Equals(s.FamilyName, trimmedFamily, StringComparison.OrdinalIgnoreCase)
                && string.Equals(s.Name, trimmedType, StringComparison.OrdinalIgnoreCase));

        if (unsupportedDoorOrWindow is not null)
        {
            _ = EnsureSupportedDoorOrWindowSymbol(unsupportedDoorOrWindow, availableSymbols);
        }

        throw new BimproxyException(
            ErrorCodes.InvalidArguments,
            "No wall-hosted door or window type matches 'familyName' and 'typeName'.",
            "Pick one of the available door/window types in details.availableTypes (or call list_types with category 'OST_Doors' or 'OST_Windows').",
            BuildAvailableTypesDetails(availableSymbols));
    }

    private BuiltInCategory EnsureSupportedDoorOrWindowSymbol(FamilySymbol symbol, IReadOnlyList<FamilySymbol> availableSymbols)
    {
        BuiltInCategory? builtIn = symbol.Category?.BuiltInCategory;
        if (builtIn is not (BuiltInCategory.OST_Doors or BuiltInCategory.OST_Windows))
        {
            string actualCategory = builtIn?.ToString() ?? "none";
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Only wall-hosted door (OST_Doors) and window (OST_Windows) types are supported by place_hosted_instance.",
                "Pick one of the available door/window types in details.availableTypes.",
                BuildAvailableTypesDetails(availableSymbols, ("actualCategory", actualCategory)));
        }

        // Family.FamilyPlacementType: since Revit 2013. Rejects face-based (WorkPlaneBased) and unhosted (OneLevelBased).
        FamilyPlacementType placementType = symbol.Family.FamilyPlacementType;
        if (placementType != FamilyPlacementType.OneLevelBasedHosted)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Face-based and unhosted families are not supported by place_hosted_instance; only wall-hosted door and window families are supported.",
                "Pick one of the wall-hosted door/window types in details.availableTypes.",
                BuildAvailableTypesDetails(availableSymbols, ("familyPlacementType", placementType.ToString())));
        }

        return builtIn.Value;
    }

    private static (double DistanceAlongWallMetres, XYZ PointOnCurveInternal) ResolvePosition(
        PlaceHostedInstanceRequest request,
        Curve wallCurve,
        double wallLengthMetres,
        double wallWidthMetres,
        double? typeWidthMetres,
        ResolvedCoordinateFrame projectFrame)
    {
        bool hasDistance = request.DistanceAlongWall is not null;
        bool hasPoint = request.Point is not null;

        if (hasDistance && hasPoint)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Specify either 'distanceAlongWall' or 'point', not both.",
                "Pass 'distanceAlongWall' (metres from wall start) or 'point' ([x, y] in project metres).");
        }

        if (!hasDistance && !hasPoint)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "A placement position is required: specify 'distanceAlongWall' or 'point'.",
                "Pass 'distanceAlongWall' (metres from wall start) or 'point' ([x, y] in project metres).");
        }

        if (hasDistance)
        {
            double validatedDistance = HostedPlacementCalculator.ValidateDistanceAlongWall(
                request.DistanceAlongWall!.Value,
                wallLengthMetres,
                typeWidthMetres);

            double normalized = Math.Max(0.0, Math.Min(1.0, MetresToFeet(validatedDistance) / wallCurve.Length));
            // Curve.Evaluate(double, bool): pre-2024 API (uniform arc-length for Line and Arc walls).
            XYZ pointOnCurve = wallCurve.Evaluate(normalized, normalized: true);
            return (validatedDistance, pointOnCurve);
        }

        (double pointX, double pointY) = HostedPlacementCalculator.ValidatePoint2D(request.Point);
        double maxPerpMetres = HostedPlacementCalculator.ComputeMaxPointProjectionDistance(wallWidthMetres);

        if (wallCurve is Line line && line.IsBound)
        {
            Point3D startProject = ResolvedCoordinateFrame.FeetToMetres(projectFrame.InternalToFrame.OfPoint(line.GetEndPoint(0)));
            Point3D endProject = ResolvedCoordinateFrame.FeetToMetres(projectFrame.InternalToFrame.OfPoint(line.GetEndPoint(1)));

            HostedWallProjection projection = HostedPlacementCalculator.ProjectPointOntoLine2D(
                pointX,
                pointY,
                startProject.X,
                startProject.Y,
                endProject.X,
                endProject.Y,
                maxPerpMetres,
                typeWidthMetres);

            double normalized = Math.Max(0.0, Math.Min(1.0, MetresToFeet(projection.DistanceAlongWallMetres) / wallCurve.Length));
            XYZ pointOnCurve = wallCurve.Evaluate(normalized, normalized: true);
            return (projection.DistanceAlongWallMetres, pointOnCurve);
        }

        // Curved (Arc or general bound curve) host wall: transform query point to internal XY at wall curve Z and project.
        Transform projectToInternal = projectFrame.InternalToFrame.Inverse;
        XYZ inputProjectFeet = new(MetresToFeet(pointX), MetresToFeet(pointY), 0.0);
        XYZ inputInternalXy = projectToInternal.OfPoint(inputProjectFeet);
        XYZ queryInternal = new(inputInternalXy.X, inputInternalXy.Y, wallCurve.GetEndPoint(0).Z);

        // Curve.Project / Curve.ComputeNormalizedParameter: pre-2024 API.
        IntersectionResult? projected = wallCurve.Project(queryInternal);
        if (projected is null)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Could not project the requested 'point' onto the host wall curve.",
                "Pass a [x, y] point near the host wall in project coordinates, or use 'distanceAlongWall'.");
        }

        double dxFeet = queryInternal.X - projected.XYZPoint.X;
        double dyFeet = queryInternal.Y - projected.XYZPoint.Y;
        double perpMetres = FeetToMetres(Math.Sqrt((dxFeet * dxFeet) + (dyFeet * dyFeet)));
        if (perpMetres > maxPerpMetres + HostedPlacementCalculator.FitToleranceMetres)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                string.Format(
                    CultureInfo.InvariantCulture,
                    "The requested 'point' is too far from the host wall (perpendicular distance {0:0.###} m; maximum {1:0.###} m).",
                    Quantities.RoundLength(perpMetres),
                    Quantities.RoundLength(maxPerpMetres)),
                "Pass a [x, y] point on or near the host wall in project coordinates, or use 'distanceAlongWall'.",
                ErrorDetails.Technical(
                    ("perpendicularDistanceMetres", Quantities.RoundLength(perpMetres).ToString(CultureInfo.InvariantCulture)),
                    ("maxPerpendicularDistanceMetres", Quantities.RoundLength(maxPerpMetres).ToString(CultureInfo.InvariantCulture)),
                    ("wallLengthMetres", Quantities.RoundLength(wallLengthMetres).ToString(CultureInfo.InvariantCulture))));
        }

        double normalizedParam = Math.Max(0.0, Math.Min(1.0, wallCurve.ComputeNormalizedParameter(projected.Parameter)));
        double distanceAlongMetres = normalizedParam * wallLengthMetres;
        HostedPlacementCalculator.ValidateOpeningFit(distanceAlongMetres, wallLengthMetres, typeWidthMetres);

        return (distanceAlongMetres, projected.XYZPoint);
    }

    private HostedInstanceSummary BuildSummary(
        Document document,
        FamilyInstance instance,
        ValidatedPlacement validated,
        ResolvedCoordinateFrame projectFrame,
        XYZ fallbackInternalPoint)
    {
        FamilySymbol symbol = instance.Symbol;
        Element hostElement = instance.Host ?? validated.HostWall;
        Category instanceCategory = instance.Category ?? symbol.Category;

        Level resolvedLevel = instance.LevelId != ElementId.InvalidElementId
            && document.GetElement(instance.LevelId) is Level instanceLevel
            ? instanceLevel
            : validated.BaseLevel;

        XYZ actualInternal = instance.Location is LocationPoint lp ? lp.Point : fallbackInternalPoint;
        Point3D locationProject = ResolvedCoordinateFrame.FeetToRoundedMetres(
            projectFrame.InternalToFrame.OfPoint(actualInternal));

        double sillFeet = instance.get_Parameter(BuiltInParameter.INSTANCE_SILL_HEIGHT_PARAM)?.AsDouble() ?? 0.0;
        double? widthMetres = validated.TypeWidthMetres is { } w ? Quantities.RoundLength(w) : null;

        return new HostedInstanceSummary(
            Element: RevitElements.ToRef(instance),
            Category: CategoryCatalog.ToRef(instanceCategory, _text),
            TypeId: RevitElements.ToRef(symbol),
            FamilyName: _text.Create(symbol.FamilyName, DataClass.Technical),
            TypeName: _text.Create(symbol.Name, DataClass.Technical),
            Host: RevitElements.ToRef(hostElement),
            Level: RevitElements.ToRef(resolvedLevel),
            LevelName: _text.Create(resolvedLevel.Name, DataClass.Technical),
            Location: locationProject,
            DistanceAlongWall: Quantities.RoundLength(validated.DistanceAlongWallMetres),
            SillHeight: FeetToRoundedMetres(sillFeet),
            Width: widthMetres,
            FacingFlipped: instance.FacingFlipped,
            HandFlipped: instance.HandFlipped);
    }

    private static List<FamilySymbol> CollectHostedDoorAndWindowSymbols(Document document)
    {
        var categoryFilter = new ElementMulticategoryFilter(AllowedCategories);
        using var collector = new FilteredElementCollector(document);
        return collector
            .WherePasses(categoryFilter)
            .OfClass(typeof(FamilySymbol))
            .Cast<FamilySymbol>()
            .Where(static s => s.Family is not null && s.Family.FamilyPlacementType == FamilyPlacementType.OneLevelBasedHosted)
            .OrderBy(static s => s.Category?.BuiltInCategory.ToString() ?? string.Empty, StringComparer.Ordinal)
            .ThenBy(static s => s.FamilyName, StringComparer.Ordinal)
            .ThenBy(static s => s.Name, StringComparer.Ordinal)
            .ThenBy(static s => RevitElements.ToInt64(s.Id))
            .ToList();
    }

    private Dictionary<string, ModelText> BuildAvailableTypesDetails(
        IReadOnlyList<FamilySymbol> symbols,
        params (string Key, string Value)[] extraTechnical)
    {
        var details = new Dictionary<string, ModelText>(StringComparer.Ordinal);
        foreach ((string key, string value) in extraTechnical)
        {
            details[key] = new ModelText(value, false, DataClass.Technical);
        }

        int shown = Math.Min(symbols.Count, MaxListedTypes);
        string formatted = shown == 0
            ? "(none)"
            : string.Join(
                ", ",
                symbols
                    .Take(shown)
                    .Select(static s => string.Format(
                        CultureInfo.InvariantCulture,
                        "{0} : {1} (id {2}, {3})",
                        s.FamilyName,
                        s.Name,
                        RevitElements.ToInt64(s.Id),
                        s.Category?.BuiltInCategory.ToString() ?? "unknown")));

        if (symbols.Count > shown)
        {
            formatted += string.Format(
                CultureInfo.InvariantCulture,
                " (+{0} more; call list_types with category 'OST_Doors' or 'OST_Windows')",
                symbols.Count - shown);
        }

        details["availableTypes"] = _text.Create(formatted, DataClass.Technical);
        details["availableTypeCount"] = new ModelText(symbols.Count.ToString(CultureInfo.InvariantCulture), false, DataClass.Technical);
        return details;
    }

    private static double? TryReadTypeWidthMetres(FamilySymbol symbol, BuiltInCategory category)
    {
        BuiltInParameter categoryWidth = category == BuiltInCategory.OST_Doors
            ? BuiltInParameter.DOOR_WIDTH
            : BuiltInParameter.WINDOW_WIDTH;

        return TryReadFirstPositiveLengthMetres(
            symbol,
            categoryWidth,
            BuiltInParameter.FAMILY_WIDTH_PARAM,
            BuiltInParameter.GENERIC_WIDTH,
            BuiltInParameter.FAMILY_ROUGH_WIDTH_PARAM);
    }

    private static double? TryReadTypeHeightMetres(FamilySymbol symbol, BuiltInCategory category)
    {
        BuiltInParameter categoryHeight = category == BuiltInCategory.OST_Doors
            ? BuiltInParameter.DOOR_HEIGHT
            : BuiltInParameter.WINDOW_HEIGHT;

        return TryReadFirstPositiveLengthMetres(
            symbol,
            categoryHeight,
            BuiltInParameter.FAMILY_HEIGHT_PARAM,
            BuiltInParameter.GENERIC_HEIGHT,
            BuiltInParameter.FAMILY_ROUGH_HEIGHT_PARAM);
    }

    private static double? TryReadFirstPositiveLengthMetres(FamilySymbol symbol, params BuiltInParameter[] candidates)
    {
        foreach (BuiltInParameter builtIn in candidates)
        {
            Parameter? param = symbol.get_Parameter(builtIn);
            if (param is not null && param.StorageType == StorageType.Double)
            {
                double feet = param.AsDouble();
                if (feet > 0.0)
                {
                    return FeetToMetres(feet);
                }
            }
        }

        return null;
    }

    private static BimproxyException BuildPlacementFailure(
        string code,
        string prefix,
        string hint,
        ValidatedPlacement validated,
        Exception? innerException)
    {
        double wallLength = Quantities.RoundLength(validated.WallLengthMetres);
        string message = validated.TypeWidthMetres is { } w
            ? string.Format(
                CultureInfo.InvariantCulture,
                "{0} (wall length is {1:0.###} m, type width is {2:0.###} m).",
                prefix,
                wallLength,
                Quantities.RoundLength(w))
            : string.Format(
                CultureInfo.InvariantCulture,
                "{0} (wall length is {1:0.###} m).",
                prefix,
                wallLength);

        if (innerException is not null)
        {
            return new BimproxyException(code, message, hint, innerException);
        }

        var detailPairs = new List<(string Key, string Value)>
        {
            ("wallLengthMetres", wallLength.ToString(CultureInfo.InvariantCulture)),
            ("distanceAlongWallMetres", Quantities.RoundLength(validated.DistanceAlongWallMetres).ToString(CultureInfo.InvariantCulture)),
        };
        if (validated.TypeWidthMetres is { } width)
        {
            detailPairs.Add(("typeWidthMetres", Quantities.RoundLength(width).ToString(CultureInfo.InvariantCulture)));
        }

        return new BimproxyException(code, message, hint, ErrorDetails.Technical(detailPairs.ToArray()));
    }

    private static BimproxyException EnrichRevitFailureWithDimensions(BimproxyException original, ValidatedPlacement validated)
    {
        double wallLength = Quantities.RoundLength(validated.WallLengthMetres);
        string dimensions = validated.TypeWidthMetres is { } w
            ? string.Format(
                CultureInfo.InvariantCulture,
                " (wall length is {0:0.###} m, type width is {1:0.###} m)",
                wallLength,
                Quantities.RoundLength(w))
            : string.Format(
                CultureInfo.InvariantCulture,
                " (wall length is {0:0.###} m)",
                wallLength);

        var merged = new Dictionary<string, ModelText>(StringComparer.Ordinal);
        if (original.Details is not null)
        {
            foreach (KeyValuePair<string, ModelText> kvp in original.Details)
            {
                merged[kvp.Key] = kvp.Value;
            }
        }

        merged["wallLengthMetres"] = new ModelText(wallLength.ToString(CultureInfo.InvariantCulture), false, DataClass.Technical);
        merged["distanceAlongWallMetres"] = new ModelText(
            Quantities.RoundLength(validated.DistanceAlongWallMetres).ToString(CultureInfo.InvariantCulture),
            false,
            DataClass.Technical);
        if (validated.TypeWidthMetres is { } width)
        {
            merged["typeWidthMetres"] = new ModelText(
                Quantities.RoundLength(width).ToString(CultureInfo.InvariantCulture),
                false,
                DataClass.Technical);
        }

        return new BimproxyException(
            original.Code,
            original.Message + dimensions,
            original.Hint ?? "Check that the opening fits in the host wall and does not overlap existing openings.",
            merged);
    }

    private static double FeetToMetres(double feet) =>
        RevitUnits.ToMetres(feet);

    private static double FeetToRoundedMetres(double feet) =>
        RevitUnits.ToRoundedMetres(feet);

    private static double MetresToFeet(double metres) =>
        RevitUnits.ToFeet(metres);

    private sealed record ValidatedPlacement(
        Wall HostWall,
        Level BaseLevel,
        FamilySymbol Symbol,
        BuiltInCategory Category,
        ResolvedCoordinateFrame ProjectFrame,
        double DistanceAlongWallMetres,
        XYZ PointOnCurveInternal,
        double WallLengthMetres,
        double? TypeWidthMetres,
        double? SillHeightMetres);
}
