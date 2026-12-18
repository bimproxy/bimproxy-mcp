// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Globalization;
using System.Linq;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Annotation;
using BIMproxy.Contracts.Tools.Architecture;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Geometry;
using BIMproxy.Core.Privacy;
using BIMproxy.Revit.Commands.Walls;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Geometry;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Architecture;

/// <summary>Handler for <c>create_reference_plane</c> (architecture, Write)</summary>
public sealed class CreateReferencePlaneHandler : RevitWriteHandler<CreateReferencePlaneRequest, CreateReferencePlaneResult>
{
    private const int MaxNameLength = 100;

    /// <summary>Initializes a new instance.</summary>
    public CreateReferencePlaneHandler(ToolHandlerServices services)
        : base(services)
    {
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => HostTools.CreateReferencePlane;

    /// <inheritdoc />
    protected override JsonTypeInfo<CreateReferencePlaneRequest> RequestTypeInfo => ContractsJsonContext.Default.CreateReferencePlaneRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<WriteResult<CreateReferencePlaneResult>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseWriteResultCreateReferencePlaneResult;

    /// <inheritdoc />
    protected override UnitsInfo? Units => UnitsInfo.MetresProject;

    /// <inheritdoc />
    protected override WritePlan Plan(WriteContext<CreateReferencePlaneRequest> context)
    {
        _ = Validate(context.Document.Document, context.Request);
        return new WritePlan(1, 0, 0, DeletedElementKinds.None, "Create 1 reference plane.");
    }

    /// <inheritdoc />
    protected override CreateReferencePlaneResult Apply(WriteContext<CreateReferencePlaneRequest> context)
    {
        Document document = context.Document.Document;
        (XYZ start, XYZ end, XYZ? third, View? view) = Validate(document, context.Request);
        string? name = string.IsNullOrWhiteSpace(context.Request.Name) ? null : context.Request.Name!.Trim();

        ReferencePlane plane = context.Transaction("BIMproxy: create reference plane", () =>
        {
            // The view only matters for drafting views and sheets; a plan of the level is passed.
            ReferencePlane created = third is null
                ? document.Create.NewReferencePlane(start, end, XYZ.BasisZ, view)
                : document.Create.NewReferencePlane2(start, end, third, view);
            if (name is not null)
            {
                created.Name = name;
            }

            return created;
        });

        context.RecordCreated(plane);
        return new CreateReferencePlaneResult(RevitElements.ToRef(plane), WallSupport.FeetToRoundedMetres(start.DistanceTo(end)));
    }

    private static (XYZ Start, XYZ End, XYZ? Third, View? View) Validate(Document document, CreateReferencePlaneRequest request)
    {
        Level level = WallSupport.ResolveLevel(document, request.LevelId, "levelId");
        Transform projectToInternal = CoordinateFrameResolver.Resolve(document, CoordinateFrames.Project).InternalToFrame.Inverse;
        XYZ start = ToInternal(projectToInternal, request.Start, level.Elevation);
        XYZ end = ToInternal(projectToInternal, request.End, level.Elevation);

        if (start.DistanceTo(end) < document.Application.ShortCurveTolerance)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'start' and 'end' are the same point.", "Pass two distinct points.");
        }

        XYZ? third = null;
        if (request.Third is { } thirdPoint)
        {
            if (thirdPoint.Count != 3 || thirdPoint.Any(v => double.IsNaN(v) || double.IsInfinity(v)))
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "'third' must be [x, y, h] with three finite numbers.", "x, y in project metres, h metres above the level.");
            }

            third = ToInternal(projectToInternal, new PlanPoint(thirdPoint[0], thirdPoint[1]), level.Elevation + WallSupport.MetresToFeet(thirdPoint[2]));
            double minMetres = UnitUtils.ConvertFromInternalUnits(document.Application.ShortCurveTolerance, UnitTypeId.Meters);
            if (ModelLineGeometry.DistanceToLine(ToMetres(third), ToMetres(start), ToMetres(end)) < minMetres)
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "'third' is on the line through 'start' and 'end'.", "Pass a third point off that line to give the plane its orientation.");
            }
        }

        if (request.Name is { } raw && !string.IsNullOrWhiteSpace(raw))
        {
            string name = raw.Trim();
            if (name.Length > MaxNameLength)
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "'name' is longer than 100 characters.", "Use a shorter name.");
            }

            using var planes = new FilteredElementCollector(document);
            if (planes.OfClass(typeof(ReferencePlane)).Any(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)))
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "A reference plane already has this name.",
                    "Choose another name, or omit 'name'.",
                    ErrorDetails.Technical(("levelId", request.LevelId.ToString(CultureInfo.InvariantCulture))));
            }
        }

        using var plans = new FilteredElementCollector(document);
        View? view = plans.OfClass(typeof(ViewPlan)).Cast<ViewPlan>().FirstOrDefault(v => !v.IsTemplate && v.GenLevel?.Id == level.Id);
        return (start, end, third, view);
    }

    private static Point3D ToMetres(XYZ feet) => ResolvedCoordinateFrame.FeetToMetres(feet);

    private static XYZ ToInternal(Transform projectToInternal, PlanPoint point, double elevationFeet)
    {
        XYZ xy = projectToInternal.OfPoint(new XYZ(WallSupport.MetresToFeet(point.X), WallSupport.MetresToFeet(point.Y), 0));
        return new XYZ(xy.X, xy.Y, elevationFeet);
    }
}
