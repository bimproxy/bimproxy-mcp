// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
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

    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    /// <param name="text">Model text factory.</param>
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

        string summary = spec.IsArc
            ? "Create 1 curved (arc) grid line."
            : "Create 1 straight grid line.";

        return new WritePlan(
            CreateCount: 1,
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

        return context.Transaction("BIMproxy: create grid", () =>
        {
            Grid grid;
            try
            {
                if (spec.IsArc)
                {
                    // Arc.Create(XYZ, double, double, double, XYZ, XYZ): since Revit 2014; horizontal plane aligned with Project North (+X/+Y).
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
                    // Line.CreateBound: since Revit 2014; horizontal plane at Z = projectBaseFeet.Z.
                    Line line = Line.CreateBound(spec.StartInternal!, spec.EndInternal!);
                    grid = Grid.Create(document, line);
                }

                grid.Name = spec.Name;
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
                lengthMetres);

            CurveSummary curveSummary = BuildCurveSummary(curve, internalToProject);
            return new CreateGridResult(gridInfo, curveSummary);
        });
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

        if ((hasStart || hasEnd) && hasArc)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Specify either 'start' and 'end' for a straight grid, or 'arc' for a curved grid, not both.",
                "Omit 'arc' when passing 'start'/'end', or omit 'start' and 'end' when passing 'arc'.");
        }

        if (!hasArc && (!hasStart || !hasEnd))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Grid geometry is incomplete.",
                "Provide both 'start' and 'end' [x, y] in metres for a straight grid, or 'arc' (center, radius, startAngle, endAngle) for a curved grid.");
        }

        XYZ projectBaseFeet = BasePoint.GetProjectBasePoint(document)?.Position ?? XYZ.Zero;
        double shortCurveToleranceFeet = document.Application.ShortCurveTolerance;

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
                EndAngleRad: endRad);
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
            EndAngleRad: 0.0);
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

    private static void EnsureUniqueGridName(Document document, string name)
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
        double EndAngleRad);
}
