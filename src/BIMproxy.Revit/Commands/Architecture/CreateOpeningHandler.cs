// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Globalization;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Architecture;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Geometry;
using BIMproxy.Core.Privacy;
using BIMproxy.Revit.Commands.Walls;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Geometry;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Architecture;

/// <summary>Handler for <c>create_opening</c> (architecture, Write): wall, shaft, vertical and face openings.</summary>
public sealed class CreateOpeningHandler : RevitWriteHandler<CreateOpeningRequest, CreateOpeningResult>
{
    /// <summary>Initializes a new instance.</summary>
    public CreateOpeningHandler(ToolHandlerServices services)
        : base(services)
    {
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => OpeningTools.CreateOpening;

    /// <inheritdoc />
    protected override JsonTypeInfo<CreateOpeningRequest> RequestTypeInfo => ContractsJsonContext.Default.CreateOpeningRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<WriteResult<CreateOpeningResult>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseWriteResultCreateOpeningResult;

    /// <inheritdoc />
    protected override UnitsInfo? Units => UnitsInfo.MetresProject;

    /// <inheritdoc />
    protected override WritePlan Plan(WriteContext<CreateOpeningRequest> context)
    {
        Validated validated = Validate(context.Document.Document, context.Request);
        return new WritePlan(1, 0, 0, DeletedElementKinds.None, "Create 1 " + validated.Kind.Replace('_', ' ') + " opening.");
    }

    /// <inheritdoc />
    protected override CreateOpeningResult Apply(WriteContext<CreateOpeningRequest> context)
    {
        Document document = context.Document.Document;
        Validated validated = Validate(document, context.Request);

        Element opening = context.Transaction("BIMproxy: create opening", () =>
        {
            try
            {
                return validated.Kind switch
                {
                    OpeningKinds.Wall => document.Create.NewOpening((Wall)validated.Host!, validated.Start!, validated.End!),
                    OpeningKinds.Shaft => document.Create.NewOpening(validated.Bottom!, validated.Top!, validated.Profile!),
                    _ => document.Create.NewOpening(validated.Host!, validated.Profile!, validated.Kind == OpeningKinds.ByFace),
                };
            }
            catch (Exception ex) when (ex is Autodesk.Revit.Exceptions.ArgumentException or Autodesk.Revit.Exceptions.InvalidOperationException)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "Revit cannot cut this opening.",
                    "Check that the profile lies over the host and is a simple closed shape, and that the host accepts openings.",
                    ex);
            }
        });

        context.RecordCreated(opening);
        return new CreateOpeningResult(validated.Kind, RevitElements.ToRef(opening), validated.Host is null ? null : RevitElements.ToRef(validated.Host));
    }

    private static Validated Validate(Document document, CreateOpeningRequest request)
    {
        WallOpeningRectangle? rectangle = OpeningRules.Check(request);
        double minMetres = UnitUtils.ConvertFromInternalUnits(document.Application.ShortCurveTolerance, UnitTypeId.Meters);
        Transform projectToInternal = CoordinateFrameResolver.Resolve(document, CoordinateFrames.Project).InternalToFrame.Inverse;

        switch (request.Kind)
        {
            case OpeningKinds.Wall:
                return ValidateWall(document, request, rectangle!, minMetres);

            case OpeningKinds.Shaft:
                Level bottom = WallSupport.ResolveLevel(document, request.BottomLevelId!.Value, "bottomLevelId");
                Level top = WallSupport.ResolveLevel(document, request.TopLevelId!.Value, "topLevelId");
                if (top.Elevation <= bottom.Elevation)
                {
                    throw new BimproxyException(ErrorCodes.InvalidArguments, "'topLevelId' is not above 'bottomLevelId'.", "Swap the two levels, or pick a higher top level.");
                }

                return new Validated(request.Kind, null, bottom, top, ProfileOf(request, minMetres, projectToInternal, bottom.Elevation), null, null);

            default:
                Element host = ResolveHost(document, request.HostId!.Value);
                BoundingBoxXYZ box = host.get_BoundingBox(null) ?? throw new BimproxyException(ErrorCodes.InvalidArguments, "The host has no geometry.", "Pick a floor, roof or ceiling that is in the model.");
                double elevation = (box.Min.Z + box.Max.Z) / 2;
                return new Validated(request.Kind, host, null, null, ProfileOf(request, minMetres, projectToInternal, elevation), null, null);
        }
    }

    private static Validated ValidateWall(Document document, CreateOpeningRequest request, WallOpeningRectangle rectangle, double minMetres)
    {
        if (document.GetElement(new ElementId(request.HostId!.Value)) is not Wall wall)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'hostId' is not a wall of this document.",
                "Pass the id of a wall (query_elements on walls).",
                ErrorDetails.Technical(("hostId", request.HostId.Value.ToString(CultureInfo.InvariantCulture))));
        }

        if (wall.Location is not LocationCurve { Curve: Line line })
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "The wall is curved: a rectangular opening needs a straight wall.", "Use a straight wall, or edit the wall profile with edit_sketch.");
        }

        BoundingBoxXYZ box = wall.get_BoundingBox(null) ?? throw new BimproxyException(ErrorCodes.InvalidArguments, "The wall has no geometry.", "Pick a wall that is in the model.");
        double lengthMetres = UnitUtils.ConvertFromInternalUnits(line.Length, UnitTypeId.Meters);
        double heightMetres = UnitUtils.ConvertFromInternalUnits(box.Max.Z - box.Min.Z, UnitTypeId.Meters);
        OpeningRules.CheckInsideWall(rectangle, lengthMetres, heightMetres, minMetres);

        XYZ origin = line.GetEndPoint(0);
        XYZ direction = line.Direction;
        XYZ At(double along, double above) => new(
            origin.X + (direction.X * UnitUtils.ConvertToInternalUnits(along, UnitTypeId.Meters)),
            origin.Y + (direction.Y * UnitUtils.ConvertToInternalUnits(along, UnitTypeId.Meters)),
            box.Min.Z + UnitUtils.ConvertToInternalUnits(above, UnitTypeId.Meters));

        return new Validated(request.Kind, wall, null, null, null, At(rectangle.From, rectangle.Bottom), At(Math.Min(rectangle.To, lengthMetres), rectangle.Top));
    }

    private static Element ResolveHost(Document document, long id)
    {
        Element? host = document.GetElement(new ElementId(id));
        if (host is not (Floor or RoofBase or Ceiling))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'hostId' is not a floor, a roof or a ceiling.",
                "Pass the id of the floor, roof or ceiling to cut (query_elements); for a wall use kind 'wall'.",
                ErrorDetails.Technical(("hostId", id.ToString(CultureInfo.InvariantCulture))));
        }

        return host;
    }

    private static CurveArray ProfileOf(CreateOpeningRequest request, double minMetres, Transform projectToInternal, double elevationFeet)
    {
        OutlineSupport.Loop loop = OutlineSupport.FromPoints(request.Profile!, null, minMetres, projectToInternal, elevationFeet, "profile");
        var curves = new CurveArray();
        foreach (Curve curve in loop.Curves)
        {
            curves.Append(curve);
        }

        return curves;
    }

    private sealed record Validated(string Kind, Element? Host, Level? Bottom, Level? Top, CurveArray? Profile, XYZ? Start, XYZ? End);
}
