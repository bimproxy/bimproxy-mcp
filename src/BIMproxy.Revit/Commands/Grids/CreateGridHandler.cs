// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Grids;
using BIMproxy.Core.Content;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Geometry;
using BIMproxy.Core.Units;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Geometry;
using BIMproxy.Revit.Tools;
using ModelText = BIMproxy.Contracts.Model.ModelText;

namespace BIMproxy.Revit.Commands.Grids;

/// <summary>
/// <c>create_grid</c> (core, Write): creates a straight or circular arc grid line in project coordinates (metres).
/// </summary>
public sealed class CreateGridHandler : RevitWriteHandler<CreateGridRequest, CreateGridResult>
{
    private const double DegreesToRadians = Math.PI / 180.0;
    private const double MaxArcRadiusFeet = 30000.0;
    private const double MaxArcSweepDegrees = 360.0 - 1e-6;
    private const int MaxPolylineVertices = 32;

    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    public CreateGridHandler(ToolHandlerServices services, ModelTextFactory text)
        : base(services)
    {
        _text = text ?? throw new ArgumentNullException(nameof(text));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => CreateGridTool.Descriptor;

    /// <inheritdoc />
    protected override JsonTypeInfo<CreateGridRequest> RequestTypeInfo => ContractsJsonContext.Default.CreateGridRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<WriteResult<CreateGridResult>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseWriteResultCreateGridResult;

    /// <inheritdoc />
    protected override UnitsInfo? Units => UnitsInfo.MetresProject;

    /// <inheritdoc />
    protected override WritePlan Plan(WriteContext<CreateGridRequest> context)
    {
        Document document = context.Document.Document;
        ValidatedGrid spec = ValidateRequest(document, context.Request);

        string summary = spec.Polyline is { } polyline
            ? "Create 1 multi-segment grid of " + (polyline.Count - 1).ToString(CultureInfo.InvariantCulture) + " segments."
            : spec.IsArc
                ? "Create 1 curved (arc) grid line."
                : "Create 1 straight grid line.";

        return new WritePlan(
            CreateCount: spec.Polyline is { } segments ? segments.Count - 1 : 1,
            ModifyCount: 0,
            DeleteCount: 0,
            DeletedKinds: DeletedElementKinds.None,
            Summary: summary);
    }

    /// <inheritdoc />
    protected override CreateGridResult Apply(WriteContext<CreateGridRequest> context)
    {
        Document document = context.Document.Document;
        ValidatedGrid spec = ValidateRequest(document, context.Request);
        Transform internalToProject = Transform.CreateTranslation(-spec.ProjectBaseFeet);

        if (spec.Polyline is not null)
        {
            return CreateMultiSegment(context, spec, internalToProject);
        }

        return context.Transaction("BIMproxy: create grid", () =>
        {
            Grid grid;
            try
            {
                if (spec.IsArc)
                {
                    Arc arc = Arc.Create(
                        spec.CenterInternal!,
                        spec.RadiusFeet,
                        spec.StartAngleRad,
                        spec.EndAngleRad,
                        XYZ.BasisX,
                        XYZ.BasisY);
                    grid = Grid.Create(document, arc);
                }
                else
                {
                    Line line = Line.CreateBound(spec.StartInternal!, spec.EndInternal!);
                    grid = Grid.Create(document, line);
                }

                grid.Name = spec.Name;
                SetExtents(grid, spec);
            }
            catch (Autodesk.Revit.Exceptions.ArgumentException ex)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "Revit refused the requested grid name or geometry.",
                    "Ensure the grid name is unique and valid, and that the line or arc satisfies Revit's curve tolerances.",
                    ex);
            }

            context.RecordCreated(grid);
            ModelText gridName = _text.Create(grid.Name, DataClass.Technical);
            context.RecordChange(grid.Id, "name", null, ParameterData.FromText(gridName));

            // Grid.Curve is read after a regeneration so the new grid has its geometry.
            document.Regenerate();
            Curve curve = grid.Curve ?? throw new BimproxyException(
                ErrorCodes.RevitFailure,
                "Revit created the grid but returned no curve for it.",
                "Retry once; if it fails again, create the grid in Revit and report the problem.");
            double lengthMetres = Quantities.RoundLength(UnitUtils.ConvertFromInternalUnits(curve.Length, UnitTypeId.Meters));
            var gridInfo = new GridInfo(
                RevitElements.ToRef(grid),
                gridName,
                grid.IsCurved,
                lengthMetres,
                Bottom: ExtentMetres(grid, spec.ProjectBaseFeet, top: false),
                Top: ExtentMetres(grid, spec.ProjectBaseFeet, top: true));

            CurveSummary curveSummary = BuildCurveSummary(curve, internalToProject);
            return new CreateGridResult(gridInfo, curveSummary);
        });
    }

    private CreateGridResult CreateMultiSegment(WriteContext<CreateGridRequest> context, ValidatedGrid spec, Transform internalToProject)
    {
        Document document = context.Document.Document;
        IReadOnlyList<XYZ> vertices = spec.Polyline!;

        return context.Transaction("BIMproxy: create multi-segment grid", () =>
        {
            MultiSegmentGrid chain;
            List<Grid> grids;
            SketchPlane sketch;
            try
            {
                var loop = new CurveLoop();
                for (int i = 0; i + 1 < vertices.Count; i++)
                {
                    loop.Append(Line.CreateBound(vertices[i], vertices[i + 1]));
                }

                if (!MultiSegmentGrid.IsValidCurveLoop(loop))
                {
                    throw new BimproxyException(
                        ErrorCodes.InvalidArguments,
                        "Revit refuses this line of segments as a multi-segment grid.",
                        "Use straight segments that follow each other without crossing.");
                }

                sketch = SketchPlane.Create(document, Plane.CreateByNormalAndOrigin(XYZ.BasisZ, new XYZ(0, 0, spec.ProjectBaseFeet.Z)));
                ElementId chainId = MultiSegmentGrid.Create(document, document.GetDefaultElementTypeId(ElementTypeGroup.GridType), loop, sketch.Id);
                chain = (MultiSegmentGrid)document.GetElement(chainId);
                chain.Text = spec.Name;

                // The segments exist only after a regeneration.
                document.Regenerate();
                grids = chain.GetGridIds().Select(id => (Grid)document.GetElement(id)).OrderBy(g => RevitElements.ToInt64(g.Id)).ToList();
                foreach (Grid grid in grids)
                {
                    SetExtents(grid, spec);
                }
            }
            catch (Autodesk.Revit.Exceptions.ArgumentException ex)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "Revit refused the requested grid name or geometry.",
                    "Ensure the grid name is unique and valid, and that the segments satisfy Revit's curve tolerances.",
                    ex);
            }

            context.RecordCreated(sketch);
            context.RecordCreated(chain);
            if (grids.Count == 0)
            {
                throw new BimproxyException(
                    ErrorCodes.RevitFailure,
                    "Revit created the multi-segment grid but returned no segments for it.",
                    "Retry once; if it fails again, create the grid in Revit and report the problem.");
            }

            ModelText name = _text.Create(spec.Name, DataClass.Technical);
            context.RecordChange(chain.Id, "name", null, ParameterData.FromText(name));
            document.Regenerate();

            var infos = new List<GridInfo>(grids.Count);
            foreach (Grid grid in grids)
            {
                context.RecordCreated(grid);
                infos.Add(new GridInfo(
                    RevitElements.ToRef(grid),
                    name,
                    IsCurved: false,
                    Quantities.RoundLength(UnitUtils.ConvertFromInternalUnits(grid.Curve.Length, UnitTypeId.Meters)),
                    RevitElements.ToInt64(chain.Id),
                    ExtentMetres(grid, spec.ProjectBaseFeet, top: false),
                    ExtentMetres(grid, spec.ProjectBaseFeet, top: true)));
            }

            Point3D[] points = vertices.Select(v => ResolvedCoordinateFrame.FeetToRoundedMetres(internalToProject.OfPoint(v))).ToArray();
            return new CreateGridResult(infos[0], new CurveSummary(CurveKinds.Polyline, Points: points), infos);
        });
    }

    private static void SetExtents(Grid grid, ValidatedGrid spec)
    {
        if (spec.BottomFeet is not { } bottom || spec.TopFeet is not { } top)
        {
            return;
        }

        try
        {
            grid.SetVerticalExtents(bottom, top);
        }
        catch (Exception ex) when (ex is Autodesk.Revit.Exceptions.ArgumentException or Autodesk.Revit.Exceptions.ArgumentOutOfRangeException or Autodesk.Revit.Exceptions.InvalidOperationException)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Revit refused these 3D extents.",
                "Pass 'bottom' below 'top', each within 9000 m of the project origin.",
                ex);
        }
    }

    internal static double? ExtentMetres(Grid grid, XYZ projectBaseFeet, bool top)
    {
        if (grid.IsCurved)
        {
            return null;
        }

        Outline extents = grid.GetExtents();
        double feet = (top ? extents.MaximumPoint.Z : extents.MinimumPoint.Z) - projectBaseFeet.Z;
        return Quantities.RoundLength(UnitUtils.ConvertFromInternalUnits(feet, UnitTypeId.Meters));
    }

    private static CurveSummary BuildCurveSummary(Curve curve, Transform internalToProject)
    {
        if (curve is Arc arc)
        {
            Point3D center = ResolvedCoordinateFrame.FeetToRoundedMetres(internalToProject.OfPoint(arc.Center));
            double radius = Quantities.RoundLength(UnitUtils.ConvertFromInternalUnits(arc.Radius, UnitTypeId.Meters));
            Point3D start = ResolvedCoordinateFrame.FeetToRoundedMetres(internalToProject.OfPoint(arc.GetEndPoint(0)));
            Point3D end = ResolvedCoordinateFrame.FeetToRoundedMetres(internalToProject.OfPoint(arc.GetEndPoint(1)));
            return new CurveSummary(CurveKinds.Arc, Center: center, Radius: radius, Start: start, End: end);
        }

        Point3D p0 = ResolvedCoordinateFrame.FeetToRoundedMetres(internalToProject.OfPoint(curve.GetEndPoint(0)));
        Point3D p1 = ResolvedCoordinateFrame.FeetToRoundedMetres(internalToProject.OfPoint(curve.GetEndPoint(1)));
        return new CurveSummary(CurveKinds.Line, Points: [p0, p1]);
    }

    private static ValidatedGrid ValidateRequest(Document document, CreateGridRequest request)
    {
        string name = request.Name?.Trim() ?? string.Empty;
        if (name.Length == 0)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'name' must not be empty.",
                "Provide a non-empty, unique grid name (for example 'B' or '2').");
        }

        EnsureUniqueGridName(document, name);

        bool hasStart = request.Start is not null;
        bool hasEnd = request.End is not null;
        bool hasArc = request.Arc is not null;
        bool hasPoints = request.Points is not null;

        if (hasPoints && (hasStart || hasEnd || hasArc))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'points' (multi-segment grid) cannot be combined with 'start', 'end' or 'arc'.",
                "Pass 'points' alone for a multi-segment grid.");
        }

        if (!hasPoints && (hasStart || hasEnd) && hasArc)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Specify either 'start' and 'end' for a straight grid, or 'arc' for a curved grid, not both.",
                "Omit 'arc' when passing 'start'/'end', or omit 'start' and 'end' when passing 'arc'.");
        }

        if (!hasPoints && !hasArc && (!hasStart || !hasEnd))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Grid geometry is incomplete.",
                "Provide both 'start' and 'end' [x, y] in metres for a straight grid, or 'arc' (center, radius, startAngle, endAngle) for a curved grid.");
        }

        XYZ projectBaseFeet = BasePoint.GetProjectBasePoint(document)?.Position ?? XYZ.Zero;
        double shortCurveToleranceFeet = document.Application.ShortCurveTolerance;
        (double? bottomFeet, double? topFeet) = ValidateExtents(request, projectBaseFeet);

        if (hasPoints)
        {
            IReadOnlyList<Point2D> vertices = AnnotationRules.ValidatePolyline(
                request.Points,
                closed: false,
                UnitUtils.ConvertFromInternalUnits(shortCurveToleranceFeet, UnitTypeId.Meters));
            if (vertices.Count is < 3 or > MaxPolylineVertices)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "'points' needs 3 to 32 vertices.",
                    "Use 'start' and 'end' for a single straight grid.");
            }

            XYZ[] polyline = vertices
                .Select(v => new XYZ(
                    projectBaseFeet.X + UnitUtils.ConvertToInternalUnits(v.X, UnitTypeId.Meters),
                    projectBaseFeet.Y + UnitUtils.ConvertToInternalUnits(v.Y, UnitTypeId.Meters),
                    projectBaseFeet.Z))
                .ToArray();
            return new ValidatedGrid(name, false, projectBaseFeet, null, null, null, 0.0, 0.0, 0.0, polyline, bottomFeet, topFeet);
        }

        if (hasArc)
        {
            GridArcInput arc = request.Arc!;
            (double cx, double cy) = ValidatePoint2D(arc.Center, "arc.center");

            if (!CoordinateFrameTransform.IsFinite(arc.Radius) || arc.Radius <= 0.0)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "'arc.radius' must be a finite positive number in metres.",
                    "Pass a positive radius in metres (strictly greater than 0 and below 9144 m).");
            }

            double radiusFeet = UnitUtils.ConvertToInternalUnits(arc.Radius, UnitTypeId.Meters);
            if (radiusFeet <= shortCurveToleranceFeet || radiusFeet >= MaxArcRadiusFeet)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "'arc.radius' is outside Revit's supported arc radius range.",
                    "Pass a radius greater than Revit's short-curve tolerance and strictly below 30000 ft (~9144 m).");
            }

            if (!CoordinateFrameTransform.IsFinite(arc.StartAngle) || !CoordinateFrameTransform.IsFinite(arc.EndAngle))
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "'arc.startAngle' and 'arc.endAngle' must be finite angles in degrees.",
                    "Pass finite startAngle and endAngle in degrees counterclockwise from project +X.");
            }

            double sweepDegrees = arc.EndAngle - arc.StartAngle;
            if (sweepDegrees <= 0.0)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "'arc.startAngle' must be strictly less than 'arc.endAngle'.",
                    "Pass endAngle > startAngle in degrees counterclockwise from project +X.");
            }

            if (sweepDegrees >= MaxArcSweepDegrees)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "Arc sweep (endAngle - startAngle) must be strictly less than 360 degrees.",
                    "Revit curved grids require an open bounded arc (sweep strictly less than 360 degrees).");
            }

            double startRad = arc.StartAngle * DegreesToRadians;
            double endRad = arc.EndAngle * DegreesToRadians;
            double arcLengthFeet = radiusFeet * (endRad - startRad);
            if (arcLengthFeet <= shortCurveToleranceFeet)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "Arc length is below Revit's minimum curve length tolerance.",
                    "Increase the arc radius or angle sweep and retry.");
            }

            XYZ centerInternal = new(
                projectBaseFeet.X + UnitUtils.ConvertToInternalUnits(cx, UnitTypeId.Meters),
                projectBaseFeet.Y + UnitUtils.ConvertToInternalUnits(cy, UnitTypeId.Meters),
                projectBaseFeet.Z);

            return new ValidatedGrid(
                Name: name,
                IsArc: true,
                ProjectBaseFeet: projectBaseFeet,
                StartInternal: null,
                EndInternal: null,
                CenterInternal: centerInternal,
                RadiusFeet: radiusFeet,
                StartAngleRad: startRad,
                EndAngleRad: endRad,
                Polyline: null,
                BottomFeet: bottomFeet,
                TopFeet: topFeet);
        }

        (double x1, double y1) = ValidatePoint2D(request.Start, "start");
        (double x2, double y2) = ValidatePoint2D(request.End, "end");

        XYZ startInternal = new(
            projectBaseFeet.X + UnitUtils.ConvertToInternalUnits(x1, UnitTypeId.Meters),
            projectBaseFeet.Y + UnitUtils.ConvertToInternalUnits(y1, UnitTypeId.Meters),
            projectBaseFeet.Z);
        XYZ endInternal = new(
            projectBaseFeet.X + UnitUtils.ConvertToInternalUnits(x2, UnitTypeId.Meters),
            projectBaseFeet.Y + UnitUtils.ConvertToInternalUnits(y2, UnitTypeId.Meters),
            projectBaseFeet.Z);

        if (startInternal.DistanceTo(endInternal) <= shortCurveToleranceFeet)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Grid line is too short: 'start' and 'end' are identical or below Revit's minimum curve length tolerance.",
                "Provide distinct 'start' and 'end' points separated by more than Revit's short-curve tolerance.");
        }

        return new ValidatedGrid(
            Name: name,
            IsArc: false,
            ProjectBaseFeet: projectBaseFeet,
            StartInternal: startInternal,
            EndInternal: endInternal,
            CenterInternal: null,
            RadiusFeet: 0.0,
            StartAngleRad: 0.0,
            EndAngleRad: 0.0,
            Polyline: null,
            BottomFeet: bottomFeet,
            TopFeet: topFeet);
    }

    private static (double? Bottom, double? Top) ValidateExtents(CreateGridRequest request, XYZ projectBaseFeet)
    {
        if (request.Bottom is null && request.Top is null)
        {
            return (null, null);
        }

        if (request.Bottom is not { } bottom || request.Top is not { } top
            || !CoordinateFrameTransform.IsFinite(bottom) || !CoordinateFrameTransform.IsFinite(top) || bottom >= top)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'bottom' and 'top' go together and 'bottom' must be below 'top'.",
                "Pass both, in metres in the project frame, for example bottom -1 and top 12.");
        }

        if (request.Arc is not null)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "A curved grid has no 3D extents.", "Omit 'bottom' and 'top' for an arc grid.");
        }

        return (
            projectBaseFeet.Z + UnitUtils.ConvertToInternalUnits(bottom, UnitTypeId.Meters),
            projectBaseFeet.Z + UnitUtils.ConvertToInternalUnits(top, UnitTypeId.Meters));
    }

    private static (double X, double Y) ValidatePoint2D(IReadOnlyList<double>? coords, string fieldName)
    {
        if (coords is null || coords.Count != 2)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'" + fieldName + "' must be a 2-element array [x, y] in metres.",
                "Pass exactly two finite numbers [x, y] in metres in the project coordinate frame.");
        }

        double x = coords[0];
        double y = coords[1];
        if (!CoordinateFrameTransform.IsFinite(x) || !CoordinateFrameTransform.IsFinite(y))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'" + fieldName + "' coordinates must be finite numbers.",
                "Pass finite [x, y] coordinates in metres in the project coordinate frame.");
        }

        return (x, y);
    }

    internal static void EnsureUniqueGridName(Document document, string name)
    {
        using var collector = new FilteredElementCollector(document);
        bool exists = collector
            .OfClass(typeof(Grid))
            .Cast<Grid>()
            .Any(existing => string.Equals(existing.Name, name, StringComparison.OrdinalIgnoreCase));

        if (exists)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "A grid with this name already exists in the document.",
                "Choose a unique grid name (inspect existing grids with list_grids) and retry.");
        }
    }

    private sealed record ValidatedGrid(
        string Name,
        bool IsArc,
        XYZ ProjectBaseFeet,
        XYZ? StartInternal,
        XYZ? EndInternal,
        XYZ? CenterInternal,
        double RadiusFeet,
        double StartAngleRad,
        double EndAngleRad,
        IReadOnlyList<XYZ>? Polyline,
        double? BottomFeet,
        double? TopFeet);
}
