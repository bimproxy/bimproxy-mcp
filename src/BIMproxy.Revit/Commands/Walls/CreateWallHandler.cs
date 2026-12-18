// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Annotation;
using BIMproxy.Contracts.Tools.Walls;
using BIMproxy.Core.Content;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Geometry;
using BIMproxy.Core.Privacy;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Geometry;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Walls;

/// <summary>
/// <c>create_wall</c> (core, Write): creates one or more joined basic walls along a 2D polyline or closed loop in the project
/// coordinate frame, returning every created wall with its project-frame location line.
/// </summary>
public sealed class CreateWallHandler : RevitWriteHandler<CreateWallRequest, CreateWallResult>
{
    private const int MaxProfilePoints = 200;

    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    public CreateWallHandler(ToolHandlerServices services, ModelTextFactory text)
        : base(services)
    {
        _text = text ?? throw new ArgumentNullException(nameof(text));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => CreateWallTool.Descriptor;

    /// <inheritdoc />
    protected override JsonTypeInfo<CreateWallRequest> RequestTypeInfo => ContractsJsonContext.Default.CreateWallRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<WriteResult<CreateWallResult>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseWriteResultCreateWallResult;

    /// <inheritdoc />
    protected override UnitsInfo? Units => UnitsInfo.MetresProject;

    /// <inheritdoc />
    protected override WritePlan Plan(WriteContext<CreateWallRequest> context)
    {
        ValidatedCreatePlan validated = Validate(context.Document.Document, context.Request);

        string shape = context.Request.Closed ? "closed loop" : "polyline";
        string summary = validated.Segments.Count == 1
            ? "Create 1 basic wall."
            : string.Format(
                CultureInfo.InvariantCulture,
                "Create {0} joined basic walls ({1}).",
                validated.Segments.Count,
                shape);

        int typeCopies = validated.Curtain is not null
            && !SpecialWallSupport.GridTypeExists(context.Document.Document, validated.WallType, validated.Curtain)
                ? 1
                : 0;
        if (validated.Profile is not null)
        {
            summary = "Create 1 profile-edited wall.";
        }
        else if (validated.Segments.Count(static s => s.Arc is not null) is > 0 and int arcCount)
        {
            summary += string.Format(CultureInfo.InvariantCulture, " {0} of them on arcs.", arcCount);
        }

        return new WritePlan(
            CreateCount: validated.Segments.Count + typeCopies,
            ModifyCount: 0,
            DeleteCount: 0,
            DeletedKinds: DeletedElementKinds.None,
            Summary: summary);
    }

    /// <inheritdoc />
    protected override CreateWallResult Apply(WriteContext<CreateWallRequest> context)
    {
        Document document = context.Document.Document;
        ValidatedCreatePlan validated = Validate(document, context.Request);
        ResolvedCoordinateFrame projectFrame = CoordinateFrameResolver.Resolve(document, CoordinateFrames.Project);
        Transform projectToInternal = projectFrame.InternalToFrame.Inverse;

        double baseZInternal = validated.BaseLevel.Elevation;
        double baseOffsetFeet = WallSupport.MetresToFeet(validated.BaseOffsetMetres);
        double topOffsetFeet = WallSupport.MetresToFeet(validated.TopOffsetMetres);
        double initialHeightFeet = validated.Profile is not null
            ? 0.0
            : validated.TopLevel is not null
                ? (validated.TopLevel.Elevation + topOffsetFeet) - (baseZInternal + baseOffsetFeet)
                : WallSupport.MetresToFeet(validated.HeightMetres!.Value);

        List<WallJunction>? junctions = null;
        List<WallSummary> summaries = context.Transaction("BIMproxy: create walls", () =>
        {
            WallType wallType = validated.Curtain is { } curtain
                ? SpecialWallSupport.EnsureGridType(context, validated.WallType, curtain)
                : validated.WallType;

            if (validated.Profile is { } profile)
            {
                Wall profileWall = CreateProfileWall(document, context.Request, validated, wallType, profile, projectToInternal);
                document.Regenerate();
                context.RecordCreated(profileWall);
                return [WallSupport.BuildSummary(document, profileWall, projectFrame, _text)];
            }

            var createdWalls = new List<(Wall Wall, Curve Curve)>(validated.Segments.Count);

            foreach (WallSegment2D segment in validated.Segments)
            {
                XYZ startProjectFeet = new(WallSupport.MetresToFeet(segment.StartX), WallSupport.MetresToFeet(segment.StartY), 0.0);
                XYZ endProjectFeet = new(WallSupport.MetresToFeet(segment.EndX), WallSupport.MetresToFeet(segment.EndY), 0.0);

                XYZ startInternalXy = projectToInternal.OfPoint(startProjectFeet);
                XYZ endInternalXy = projectToInternal.OfPoint(endProjectFeet);

                XYZ startInternal = new(startInternalXy.X, startInternalXy.Y, baseZInternal);
                XYZ endInternal = new(endInternalXy.X, endInternalXy.Y, baseZInternal);

                Curve curve;
                try
                {
                    curve = segment.Arc is { } arc
                        ? CreateArc(startInternal, endInternal, arc, projectToInternal, baseZInternal)
                        : Line.CreateBound(startInternal, endInternal);
                }
                catch (Autodesk.Revit.Exceptions.ArgumentException ex)
                {
                    throw new BimproxyException(
                        ErrorCodes.InvalidArguments,
                        segment.Arc is null
                            ? "One of the wall segments is not a valid line curve for Revit."
                            : "Revit refused one of the arcs as a wall curve.",
                        "Ensure consecutive points are distinct and separated by at least Revit's short-curve tolerance.",
                        ex);
                }

                Wall wall;
                try
                {
                    wall = Wall.Create(
                        document,
                        curve,
                        wallType.Id,
                        validated.BaseLevel.Id,
                        initialHeightFeet,
                        baseOffsetFeet,
                        flip: false,
                        structural: context.Request.Structural);
                }
                catch (Autodesk.Revit.Exceptions.ArgumentOutOfRangeException ex)
                {
                    throw new BimproxyException(
                        ErrorCodes.InvalidArguments,
                        "Revit refused the wall height or offset as out of range.",
                        "Verify wall height (0 < height <= 9000 m) and offsets within Revit's supported range.",
                        ex);
                }
                catch (Autodesk.Revit.Exceptions.ArgumentException ex)
                {
                    throw new BimproxyException(
                        ErrorCodes.InvalidArguments,
                        "Revit refused to create one of the requested walls.",
                        "Check the wall coordinates, type, height, and level constraints.",
                        ex);
                }

                if (validated.TopLevel is not null)
                {
                    // Stacked walls may expose these constraints as read-only: skip them instead of failing.
                    _ = SpecialWallSupport.TrySetId(wall, BuiltInParameter.WALL_HEIGHT_TYPE, validated.TopLevel.Id);
                    _ = SpecialWallSupport.TrySetDouble(wall, BuiltInParameter.WALL_TOP_OFFSET, topOffsetFeet);
                }

                WallUtils.AllowWallJoinAtEnd(wall, 0);
                WallUtils.AllowWallJoinAtEnd(wall, 1);

                createdWalls.Add((wall, curve));
            }

            // Revit keeps the body centred on the location curve whatever the location line says: the curve is moved so that the
            // requested face of the wall lies on the path given, then the location line is set and the face is checked on the body.
            if (validated.LocationLine != WallLocationLine.WallCenterline)
            {
                document.Regenerate();
                PlaceOnLocationLine(context, document, createdWalls, wallType, validated.LocationLine, validated.Closed);
            }

            document.Regenerate();

            var result = new List<WallSummary>(createdWalls.Count);
            foreach ((Wall wall, _) in createdWalls)
            {
                context.RecordCreated(wall);
                result.Add(WallSupport.BuildSummary(document, wall, projectFrame, _text));
            }

            junctions = ReadJunctions(createdWalls.Select(static c => c.Wall).ToList(), validated, projectFrame);
            return result;
        });

        return new CreateWallResult(CoordinateFrames.Project, summaries, junctions);
    }

    // Moves each wall so that its requested location line lies on the curve it was drawn along (corners of straight walls are mitred).
    private static void PlaceOnLocationLine(
        WriteContext<CreateWallRequest> context,
        Document document,
        List<(Wall Wall, Curve Curve)> walls,
        WallType wallType,
        WallLocationLine line,
        bool closed)
    {
        double offset = WallPlacementSupport.FaceOffsetFeet(wallType, line);
        var shifts = new double[walls.Count];
        for (int i = 0; i < walls.Count; i++)
        {
            // Along the measure of Shifted: the centre goes back by the offset of the line towards the exterior.
            shifts[i] = -offset * WallPlacementSupport.ExteriorSign(walls[i].Wall, walls[i].Curve);
        }

        var targets = new Curve?[walls.Count];
        for (int i = 0; i < walls.Count; i++)
        {
            targets[i] = WallPlacementSupport.Shifted(walls[i].Curve, shifts[i], document.Application.ShortCurveTolerance);
        }

        // Straight neighbours meet at the intersection of their shifted lines, as walls drawn on the path would.
        for (int i = 0; i < walls.Count; i++)
        {
            int next = (i + 1) % walls.Count;
            if ((i == walls.Count - 1 && !closed) || walls.Count < 2)
            {
                continue;
            }

            if (walls[i].Curve is Line && walls[next].Curve is Line && targets[i] is Line a && targets[next] is Line b
                && WallPlacementSupport.Intersect(a, b) is { } corner)
            {
                targets[i] = Line.CreateBound(a.GetEndPoint(0), new XYZ(corner.X, corner.Y, a.GetEndPoint(1).Z));
                targets[next] = Line.CreateBound(new XYZ(corner.X, corner.Y, b.GetEndPoint(0).Z), b.GetEndPoint(1));
            }
        }

        for (int i = 0; i < walls.Count; i++)
        {
            if (targets[i] is { } target && walls[i].Wall.Location is LocationCurve locationCurve)
            {
                locationCurve.Curve = target;
            }
        }

        document.Regenerate();
        double toleranceFeet = WallSupport.MetresToFeet(0.001);
        for (int i = 0; i < walls.Count; i++)
        {
            Wall wall = walls[i].Wall;
            _ = wall.get_Parameter(BuiltInParameter.WALL_KEY_REF_PARAM)?.Set((int)line);
        }

        document.Regenerate();
        for (int i = 0; i < walls.Count; i++)
        {
            Wall wall = walls[i].Wall;
            if (walls[i].Curve is not { } path || WallPlacementSupport.BodyRange(wall, path) is not { } range)
            {
                continue;
            }

            // The requested face: the centre of the body moved towards the exterior by the offset of the line, measured on the body.
            int sign = WallPlacementSupport.ExteriorSign(wall, path);
            double face = ((range.Min + range.Max) / 2.0) + (sign * offset);
            if (Math.Abs(face - WallPlacementSupport.ReferenceMeasure(path)) > toleranceFeet)
            {
                context.Warn(
                    "value_not_applied",
                    "The requested location line of wall " + RevitElements.ToInt64(wall.Id).ToString(CultureInfo.InvariantCulture) + " is " + ((face - WallPlacementSupport.ReferenceMeasure(path)) * 304.8).ToString("0.#", CultureInfo.InvariantCulture) + " mm from the path given.");
            }
        }
    }

    /// <summary>
    /// For each junction of an arc with its neighbour, whether the two walls are tangent, read from the location curves Revit
    /// holds after regeneration. A closed loop also has the junction of its last segment with its first.
    /// </summary>
    private static List<WallJunction>? ReadJunctions(List<Wall> walls, ValidatedCreatePlan validated, ResolvedCoordinateFrame frame)
    {
        if (validated.Segments.All(static s => s.Arc is null))
        {
            return null;
        }

        int count = walls.Count;
        var junctions = new List<WallJunction>();
        for (int i = 0; i < (validated.Closed ? count : count - 1); i++)
        {
            int next = (i + 1) % count;
            if (validated.Segments[i].Arc is null && validated.Segments[next].Arc is null)
            {
                continue;
            }

            if (WallCurveReader.ReadTangent(walls[i], frame, atEnd: true) is { } leaving
                && WallCurveReader.ReadTangent(walls[next], frame, atEnd: false) is { } entering)
            {
                double deflection = ArcMath.DeflectionDegrees(leaving, entering);
                junctions.Add(new WallJunction(i + 1, next + 1, ArcMath.AreTangent(leaving, entering), Math.Round(deflection, 3) + 0.0));
            }
        }

        return junctions.Count == 0 ? null : junctions;
    }

    private static Arc CreateArc(XYZ start, XYZ end, Arc2D arc, Transform projectToInternal, double baseZInternal)
    {
        (double mx, double my) = arc.MidPoint;
        XYZ midInternalXy = projectToInternal.OfPoint(new XYZ(WallSupport.MetresToFeet(mx), WallSupport.MetresToFeet(my), 0.0));
        return Arc.Create(start, end, new XYZ(midInternalXy.X, midInternalXy.Y, baseZInternal));
    }

    private ValidatedCreatePlan Validate(Document document, CreateWallRequest request)
    {
        double minSegmentMetres = UnitUtils.ConvertFromInternalUnits(document.Application.ShortCurveTolerance, UnitTypeId.Meters);
        if (request.Profile is not null && request.Arcs is not null)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'profile' and 'arcs' cannot be combined: a profile wall is one straight wall.",
                "Draw the arc as walls without 'profile', or give each straight wall its own 'profile'.");
        }

        // An arc may not be tighter than half the wall thickness: the type is needed before the path.
        WallType? arcType = request.Arcs is { Count: > 0 }
            ? WallSupport.ResolveBasicWallType(document, _text, request.TypeId, request.TypeName, required: true, allowSpecialKinds: true)
            : null;
        double minArcRadiusMetres = arcType is null ? 0.0 : RevitUnits.ToMetres(arcType.Width) / 2.0;
        IReadOnlyList<WallSegment2D> segments = WallPathBuilder.BuildSegments(Coordinates(request), request.Closed, request.Arcs, minSegmentMetres, minArcRadiusMetres);

        string canonicalLocationLine = WallPathBuilder.ParseLocationLine(request.LocationLine);
        WallLocationLine locationLine = WallSupport.ToRevitLocationLine(canonicalLocationLine);

        WallType wallType = arcType ?? WallSupport.ResolveBasicWallType(document, _text, request.TypeId, request.TypeName, required: true, allowSpecialKinds: true)!;
        CurtainOptions? curtain = SpecialWallSupport.Validate(
            document,
            _text,
            wallType,
            request.VerticalGridSpacing,
            request.HorizontalGridSpacing,
            request.MullionTypeId);
        Level baseLevel = WallSupport.ResolveLevel(document, request.BaseLevelId, "baseLevelId");

        bool hasTopLevel = request.TopLevelId is not null;
        bool hasHeight = request.Height is not null;
        if (request.Profile is not null)
        {
            return ValidateProfile(request, segments, wallType, baseLevel, curtain, locationLine, document);
        }

        if (hasTopLevel && hasHeight)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Specify either 'topLevelId' or 'height', not both.",
                "Use 'topLevelId' for a top-constrained wall, or 'height' (m) for an unconnected wall.");
        }

        if (!hasTopLevel && !hasHeight)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Specify either 'topLevelId' (top-constrained wall) or 'height' (unconnected height in metres).",
                "Pass 'height' (for example 3.2) or 'topLevelId' (from list_levels).");
        }

        double baseOffsetMetres = request.BaseOffset is { } bo ? WallPathBuilder.ValidateOffset(bo, "baseOffset") : 0.0;
        double topOffsetMetres = 0.0;
        Level? topLevel = null;
        double? heightMetres = null;

        if (hasTopLevel)
        {
            topLevel = WallSupport.ResolveLevel(document, request.TopLevelId!.Value, "topLevelId");
            if (request.TopOffset is { } to)
            {
                topOffsetMetres = WallPathBuilder.ValidateOffset(to, "topOffset");
            }

            double effectiveBaseFeet = baseLevel.Elevation + WallSupport.MetresToFeet(baseOffsetMetres);
            double effectiveTopFeet = topLevel.Elevation + WallSupport.MetresToFeet(topOffsetMetres);
            if (effectiveTopFeet <= effectiveBaseFeet + document.Application.ShortCurveTolerance)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "The wall top elevation (topLevelId + topOffset) must be strictly above the base elevation (baseLevelId + baseOffset).",
                    "Choose a higher 'topLevelId', increase 'topOffset', decrease 'baseOffset', or pass an unconnected 'height'.",
                    ErrorDetails.Technical(
                        ("baseElevationMetres", WallSupport.FeetToRoundedMetres(effectiveBaseFeet).ToString(CultureInfo.InvariantCulture)),
                        ("topElevationMetres", WallSupport.FeetToRoundedMetres(effectiveTopFeet).ToString(CultureInfo.InvariantCulture))));
            }
        }
        else
        {
            if (request.TopOffset is not null)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "'topOffset' applies only when 'topLevelId' is set.",
                    "Omit 'topOffset' when specifying unconnected 'height', or pass 'topLevelId' instead of 'height'.");
            }

            heightMetres = WallPathBuilder.ValidateHeight(request.Height!.Value);
        }

        return new ValidatedCreatePlan(
            segments,
            wallType,
            baseLevel,
            topLevel,
            heightMetres,
            baseOffsetMetres,
            topOffsetMetres,
            locationLine,
            curtain,
            null,
            request.Closed);
    }

    // The points are coordinates here: the write pipeline resolved every reference before Plan (ADR 0033).
    private static List<IReadOnlyList<double>> Coordinates(CreateWallRequest request) =>
        request.Points is null ? [] : request.Points.Select(p => (IReadOnlyList<double>)new[] { p.X, p.Y }).ToList();

    private static ValidatedCreatePlan ValidateProfile(
        CreateWallRequest request,
        IReadOnlyList<WallSegment2D> segments,
        WallType wallType,
        Level baseLevel,
        CurtainOptions? curtain,
        WallLocationLine locationLine,
        Document document)
    {
        if (request.Closed || segments.Count != 1)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "A profile-edited wall is one straight wall: pass exactly 2 'points' and no 'closed'.",
                "Create one wall per segment, each with its own 'profile'.");
        }

        if (request.TopLevelId is not null || request.Height is not null || request.TopOffset is not null || request.LocationLine is not null)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'profile' defines the wall outline: do not pass 'height', 'topLevelId', 'topOffset' or 'locationLine'.",
                "Give the elevations in 'profile' ([along, up] in metres above the base level).");
        }

        if (wallType.Kind == WallKind.Stacked)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "A stacked wall type cannot have a custom profile.",
                "Use a basic or curtain wall type with 'profile', or create the stacked wall without it.");
        }

        IReadOnlyList<PlanPoint> raw = request.Profile!;
        if (raw.Count is < 3 or > MaxProfilePoints)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'profile' needs 3 to 200 points [along, up].",
                "For example [[0, 0], [5, 0], [5, 3], [2.5, 4], [0, 3]].");
        }

        WallSegment2D segment = segments[0];
        double length = Math.Sqrt(Math.Pow(segment.EndX - segment.StartX, 2) + Math.Pow(segment.EndY - segment.StartY, 2));
        double toleranceMetres = UnitUtils.ConvertFromInternalUnits(document.Application.ShortCurveTolerance, UnitTypeId.Meters);
        var points = new List<(double Along, double Up)>(raw.Count);
        foreach (PlanPoint p in raw)
        {
            if (double.IsNaN(p.X) || double.IsInfinity(p.X) || double.IsNaN(p.Y) || double.IsInfinity(p.Y) || Math.Abs(p.Y) > 9000)
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "'profile' points must be finite numbers of metres.", "For example [2.5, 4].");
            }

            if (p.X < -toleranceMetres || p.X > length + toleranceMetres)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "A 'profile' point lies outside the wall: 'along' must be between 0 and the wall length.",
                    "The wall is " + length.ToString("0.###", CultureInfo.InvariantCulture) + " m long; keep 'along' within it.");
            }

            points.Add((Math.Min(Math.Max(p.X, 0.0), length), p.Y));
        }

        for (int i = 0; i < points.Count; i++)
        {
            (double ax, double ay) = points[i];
            (double bx, double by) = points[(i + 1) % points.Count];
            if (Math.Sqrt(Math.Pow(bx - ax, 2) + Math.Pow(by - ay, 2)) <= toleranceMetres)
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "Two consecutive 'profile' points are the same.", "Remove the duplicate points.");
            }
        }

        if (OutlineValidator.FindSelfCrossing(points.Select(static p => new Point2D(p.Along, p.Up)).ToList()) is { } crossing)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                string.Format(CultureInfo.InvariantCulture, "The profile crosses itself (edge {0} crosses edge {1}).", crossing.First + 1, crossing.Second + 1),
                "Order the points around the outline, without crossing edges.");
        }

        double twiceArea = 0;
        for (int i = 0; i < points.Count; i++)
        {
            (double ax, double ay) = points[i];
            (double bx, double by) = points[(i + 1) % points.Count];
            twiceArea += (ax * by) - (bx * ay);
        }

        if (Math.Abs(twiceArea) < toleranceMetres * toleranceMetres)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "The profile has no area.", "Pass points that do not all lie on one line.");
        }

        double baseOffset = request.BaseOffset is { } bo ? WallPathBuilder.ValidateOffset(bo, "baseOffset") : 0.0;
        return new ValidatedCreatePlan(segments, wallType, baseLevel, null, null, baseOffset, 0.0, locationLine, curtain, points, request.Closed);
    }

    private static Wall CreateProfileWall(
        Document document,
        CreateWallRequest request,
        ValidatedCreatePlan validated,
        WallType wallType,
        IReadOnlyList<(double Along, double Up)> profile,
        Transform projectToInternal)
    {
        WallSegment2D segment = validated.Segments[0];
        XYZ start = projectToInternal.OfPoint(new XYZ(WallSupport.MetresToFeet(segment.StartX), WallSupport.MetresToFeet(segment.StartY), 0.0));
        XYZ end = projectToInternal.OfPoint(new XYZ(WallSupport.MetresToFeet(segment.EndX), WallSupport.MetresToFeet(segment.EndY), 0.0));
        XYZ direction = new XYZ(end.X - start.X, end.Y - start.Y, 0.0).Normalize();
        double baseZ = validated.BaseLevel.Elevation + WallSupport.MetresToFeet(validated.BaseOffsetMetres);

        var corners = profile
            .Select(p => new XYZ(
                start.X + (direction.X * WallSupport.MetresToFeet(p.Along)),
                start.Y + (direction.Y * WallSupport.MetresToFeet(p.Along)),
                baseZ + WallSupport.MetresToFeet(p.Up)))
            .ToList();

        try
        {
            var curves = new List<Curve>(corners.Count);
            for (int i = 0; i < corners.Count; i++)
            {
                curves.Add(Line.CreateBound(corners[i], corners[(i + 1) % corners.Count]));
            }

            // The normal is direction x Z (reversed by 'flip') so the exterior side does not depend on the profile's winding.
            XYZ normal = direction.CrossProduct(XYZ.BasisZ);
            if (request.Flip)
            {
                normal = normal.Negate();
            }

            return Wall.Create(document, curves, wallType.Id, validated.BaseLevel.Id, request.Structural, normal);
        }
        catch (Autodesk.Revit.Exceptions.InvalidOperationException ex)
        {
            throw new BimproxyException(
                ErrorCodes.RevitFailure,
                "Revit could not create a wall from this profile.",
                "Check that the outline is closed, simple and lies in the wall plane.",
                ex);
        }
        catch (Autodesk.Revit.Exceptions.ArgumentException ex)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Revit refused this wall profile.",
                "Use straight edges forming one closed outline in the wall plane.",
                ex);
        }
    }

    private sealed record ValidatedCreatePlan(
        IReadOnlyList<WallSegment2D> Segments,
        WallType WallType,
        Level BaseLevel,
        Level? TopLevel,
        double? HeightMetres,
        double BaseOffsetMetres,
        double TopOffsetMetres,
        WallLocationLine LocationLine,
        CurtainOptions? Curtain,
        IReadOnlyList<(double Along, double Up)>? Profile,
        bool Closed);
}
