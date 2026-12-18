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
using BIMproxy.Core.Errors;
using BIMproxy.Core.Geometry;
using BIMproxy.Core.Privacy;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Geometry;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Annotation;

/// <summary>Handler for <c>create_dimension</c> (annotation, Write): linear dimension between walls, grids.</summary>
public sealed class CreateDimensionHandler : RevitWriteHandler<CreateDimensionRequest, CreateDimensionResult>
{
    private const string Linear = "linear";
    private const string Radial = "radial";
    private const string Diameter = "diameter";
    private const string Angular = "angular";
    private const string ArcLength = "arc_length";
    private const string SpotElevation = "spot_elevation";
    private const string SpotCoordinate = "spot_coordinate";
    private const string Edges = "edges";
    private const string Centre = "centre";

    /// <summary>Initializes a new instance.</summary>
    public CreateDimensionHandler(ToolHandlerServices services)
        : base(services)
    {
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => AnnotationTools.CreateDimension;

    /// <inheritdoc />
    protected override JsonTypeInfo<CreateDimensionRequest> RequestTypeInfo => ContractsJsonContext.Default.CreateDimensionRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<WriteResult<CreateDimensionResult>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseWriteResultCreateDimensionResult;

    /// <inheritdoc />
    protected override WritePlan Plan(WriteContext<CreateDimensionRequest> context)
    {
        _ = Validate(context.Document.Document, context.Request);
        return new WritePlan(1, 0, 0, DeletedElementKinds.None, string.Format(CultureInfo.InvariantCulture, "Dimension {0} elements.", context.Request.Ids.Count));
    }

    /// <inheritdoc />
    protected override CreateDimensionResult Apply(WriteContext<CreateDimensionRequest> context)
    {
        Document document = context.Document.Document;
        Prepared prepared = Validate(document, context.Request);

        Element created = prepared.Kind switch
        {
            Angular => CreateAngular(context, document, prepared),
            ArcLength => CreateArcLength(context, document, prepared),
            SpotElevation or SpotCoordinate => CreateSpot(context, document, prepared),
            _ => prepared.ArcReference is not null ? CreateRadial(context, document, prepared) : CreateLinear(context, document, prepared),
        };

        context.RecordCreated(created);
        var values = new List<double>();
        if (created is SpotDimension spot)
        {
            XYZ at = CoordinateFrameResolver.Resolve(document, CoordinateFrames.Project).InternalToFrame.OfPoint(spot.Origin);
            if (prepared.Kind == SpotCoordinate)
            {
                values.Add(Metres(at.X));
                values.Add(Metres(at.Y));
            }

            values.Add(Metres(at.Z));
        }
        else if (created is Dimension dimension)
        {
            if (dimension.NumberOfSegments == 0)
            {
                values.Add(Measured(prepared, dimension.Value ?? 0));
            }
            else
            {
                foreach (DimensionSegment segment in dimension.Segments)
                {
                    values.Add(Measured(prepared, segment.Value ?? 0));
                }
            }
        }

        return new CreateDimensionResult(RevitElements.ToRef(created), values, prepared.OrderedIds);
    }

    private static double Measured(Prepared prepared, double value) =>
        prepared.Kind == Angular ? Math.Round(value * 180 / Math.PI, 4) : Metres(value);

    private static AngularDimension CreateAngular(WriteContext<CreateDimensionRequest> context, Document document, Prepared prepared) =>
        context.Transaction("BIMproxy: create dimension", () =>
        {
            AngularPlan plan = prepared.AngularPlan!;
            try
            {
                ElementId typeId = document.GetDefaultElementTypeId(ElementTypeGroup.AngularDimensionType);
                DimensionType? type = document.GetElement(typeId) as DimensionType
                    ?? new FilteredElementCollector(document).OfClass(typeof(DimensionType)).Cast<DimensionType>().FirstOrDefault(t => t.StyleType == DimensionStyleType.Angular)
                    ?? throw new BimproxyException(ErrorCodes.InvalidArguments, "The document has no angular dimension type.", "Create one in Revit (Annotate > Dimension types).");
                return AngularDimension.Create(document, prepared.View, plan.Arc, [plan.First.Reference, plan.Second.Reference], type)
                    ?? throw new BimproxyException(ErrorCodes.RevitFailure, "Revit did not create the dimension.", "Check that the two elements are visible in the view.");
            }
            catch (Autodesk.Revit.Exceptions.ArgumentException ex)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "Revit refused the angular dimension (the elements are not visible in the view, or not usable as the two sides of the angle).",
                    "Pass two non-parallel walls, grids or lines visible in the plan, and a 'through' point inside the angle.",
                    ex);
            }
        });

    private static Element CreateArcLength(WriteContext<CreateDimensionRequest> context, Document document, Prepared prepared) =>
        context.Transaction("BIMproxy: create dimension", () =>
        {
            ArcLengthPlan plan = prepared.ArcLengthPlan!;
            try
            {
                return DimensionCompatibility.CreateArcLength(document, prepared.View, plan.Arc, plan.Target.Reference, [plan.Target.Start!, plan.Target.End!])
                    ?? throw new BimproxyException(ErrorCodes.RevitFailure, "Revit did not create the dimension.", "Check that the arc is visible in the view.");
            }
            catch (Autodesk.Revit.Exceptions.ArgumentException ex)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "Revit refused the arc length dimension (the arc is not visible in this view).",
                    "Pass a curved wall, curved grid or arc that is visible in the view.",
                    ex);
            }
        });

    private static SpotDimension CreateSpot(WriteContext<CreateDimensionRequest> context, Document document, Prepared prepared) =>
        context.Transaction("BIMproxy: create dimension", () =>
        {
            SpotPlan plan = prepared.SpotPlan!;
            XYZ end = plan.Target.Point + plan.LabelOffset;
            XYZ bend = plan.Target.Point + (plan.LabelOffset * 0.5);
            try
            {
                return (prepared.Kind == SpotElevation
                    ? document.Create.NewSpotElevation(prepared.View, plan.Target.Reference, plan.Target.Point, bend, end, plan.Target.Point, plan.Leader)
                    : document.Create.NewSpotCoordinate(prepared.View, plan.Target.Reference, plan.Target.Point, bend, end, plan.Target.Point, plan.Leader))
                    ?? throw new BimproxyException(ErrorCodes.RevitFailure, "Revit did not create the spot dimension.", "Check that the element is visible in the view.");
            }
            catch (Autodesk.Revit.Exceptions.ArgumentException ex)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "Revit refused the spot dimension (the element is not visible in the view, or the point is not on its face).",
                    "Pass a point of a floor, roof, ceiling or other face visible in the view.",
                    ex);
            }
        });

    private static Element CreateRadial(WriteContext<CreateDimensionRequest> context, Document document, Prepared prepared) =>
        context.Transaction("BIMproxy: create dimension", () =>
        {
            try
            {
                return DimensionCompatibility.CreateRadial(document, prepared.View, prepared.ArcReference!, prepared.IsDiameter)
                    ?? throw new BimproxyException(ErrorCodes.RevitFailure, "Revit did not create the dimension.", "Check that the arc is visible in the view.");
            }
            catch (Autodesk.Revit.Exceptions.ArgumentException ex)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "Revit refused the radial dimension (the reference is not an arc visible in this view).",
                    "Pass a curved wall, curved grid or arc that is visible in the view.",
                    ex);
            }
        });

    private static Dimension CreateLinear(WriteContext<CreateDimensionRequest> context, Document document, Prepared prepared)
    {
        View view = prepared.View;
        Transform projectToInternal = CoordinateFrameResolver.Resolve(document, CoordinateFrames.Project).InternalToFrame.Inverse;
        XYZ through;
        XYZ normal;
        if (view is ViewPlan plan)
        {
            XYZ point = projectToInternal.OfPoint(new XYZ(Feet(context.Request.Through!.X), Feet(context.Request.Through.Y), 0));
            through = new XYZ(point.X, point.Y, plan.GenLevel?.Elevation ?? 0);
            normal = prepared.Targets[0].Measure;
        }
        else
        {
            // Section or elevation: the line lies in the view plane, runs along its horizontal direction.
            XYZ point = context.Request.Through is { } t
                ? projectToInternal.OfPoint(new XYZ(Feet(t.X), Feet(t.Y), 0))
                : view.Origin;
            double z = projectToInternal.OfPoint(new XYZ(0, 0, Feet(context.Request.Elevation!.Value))).Z;
            XYZ onHeight = new XYZ(point.X, point.Y, z);
            through = onHeight - (view.ViewDirection * (onHeight - view.Origin).DotProduct(view.ViewDirection));
            normal = view.RightDirection;
        }

        double[] offsets = prepared.Targets.Select(t => (t.Anchor - through).DotProduct(normal)).ToArray();
        double margin = prepared.Targets.Max(t => t.Margin);
        Line line = Line.CreateBound(through + (normal * (offsets.Min() - margin)), through + (normal * (offsets.Max() + margin)));

        return context.Transaction("BIMproxy: create dimension", () =>
        {
            var references = new ReferenceArray();
            foreach (Reference reference in prepared.Targets.SelectMany(t => t.References))
            {
                references.Append(reference);
            }

            try
            {
                return document.Create.NewDimension(view, line, references)
                    ?? throw new BimproxyException(ErrorCodes.RevitFailure, "Revit did not create the dimension.", "Check that the elements are visible in the view.");
            }
            catch (Autodesk.Revit.Exceptions.ArgumentException ex)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "Revit refused the dimension (elements not visible in the view, or references not measurable).",
                    "Dimension elements that are visible in the view and measured in the same direction.",
                    ex);
            }
        });
    }

    private static Prepared Validate(Document document, CreateDimensionRequest request)
    {
        if (request.ViewId <= 0 || document.GetElement(new ElementId(request.ViewId)) is not View view || view.IsTemplate || view is not (ViewPlan or ViewSection))
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'viewId' must be a plan, section or elevation view.", "Call list_views and pick a FloorPlan, CeilingPlan, Section or Elevation view.");
        }

        string kind = request.Kind ?? Linear;
        if (kind is not (Linear or Radial or Diameter or Angular or ArcLength or SpotElevation or SpotCoordinate))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'kind' is not supported.",
                "Use linear, radial, diameter, angular, arc_length, spot_elevation or spot_coordinate.");
        }

        if (request.Ids is null)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "Pass the ids of the elements to dimension.", "For example {\"ids\": [wall1, wall2], \"through\": {\"x\": 5, \"y\": 6}}.");
        }

        if (kind is Angular)
        {
            return PrepareAngular(document, view, request);
        }

        if (kind is ArcLength)
        {
            return PrepareArcLength(document, view, request);
        }

        if (kind is SpotElevation or SpotCoordinate)
        {
            return PrepareSpot(document, view, request, kind);
        }

        if (kind is Radial or Diameter)
        {
            if (request.Ids.Count != 1)
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "Radial and diameter dimensions take exactly one id.", "Pass the id of one curved wall, curved grid or arc.");
            }

            DimensionCompatibility.EnsureRadialSupported();
            long arcId = request.Ids[0];
            Element? arcElement = arcId > 0 ? document.GetElement(new ElementId(arcId)) : null;
            return new Prepared(view, [], DimensionTargets.ArcReference(view, arcElement, arcId), kind == Diameter) { OrderedIds = [arcId], Kind = kind };
        }

        if (request.Ids.Count < (request.Anchor == Edges ? 1 : 2) || request.Ids.Count > 20)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "Pass 2 to 20 ids (1 to 20 with anchor 'edges').", "For example {\"ids\": [wall1, wall2], \"through\": {\"x\": 5, \"y\": 6}}.");
        }

        if (request.Anchor is not null and not (Centre or Edges))
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'anchor' is not supported.", "Use centre or edges.");
        }

        if (view is ViewPlan)
        {
            if (request.Through is null)
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "A plan dimension needs a 'through' point.", "For example {\"through\": {\"x\": 5, \"y\": 6}}.");
            }
        }
        else if (request.Elevation is null)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "A section or elevation dimension needs an 'elevation'.", "Pass the height of the dimension line in metres, for example {\"elevation\": 1.5}.");
        }

        bool edges = request.Anchor == Edges;
        var targets = new List<DimensionTarget>(request.Ids.Count);
        foreach (long id in request.Ids)
        {
            Element? element = id > 0 ? document.GetElement(new ElementId(id)) : null;
            DimensionTarget target = DimensionTargets.Resolve(view, element, id, edges) with { Id = id };

            // In a plan the elements must be parallel to the first one.
            XYZ expected = view is ViewPlan ? (targets.Count > 0 ? targets[0].Measure : target.Measure) : view.RightDirection;
            if (!DimensionTargets.AreParallel(expected, target.Measure, view is not ViewPlan))
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    view is ViewPlan ? "The elements are not parallel." : "The element is not parallel to the view (it cannot be measured along it).",
                    view is ViewPlan ? "Dimension parallel walls or grids only." : "Use a view that faces the element, or dimension elements perpendicular to the view's horizontal direction.",
                    ErrorDetails.Technical(("id", id.ToString(CultureInfo.InvariantCulture))));
            }

            targets.Add(target);
        }

        if (targets.Sum(t => t.References.Count) < 2)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "A dimension needs at least two references.", "Pass two or more elements, or one door, window or opening with anchor 'edges'.");
        }

        // The chain follows the positions along the dimension line, not the order of the ids.
        XYZ along = view is ViewPlan ? targets[0].Measure : view.RightDirection;
        List<DimensionTarget> ordered = DimensionChainOrder.ByPosition(targets, t => t.Anchor.DotProduct(along));
        return new Prepared(view, ordered, null, false) { OrderedIds = ordered.Select(t => t.Id).ToList(), Kind = Linear };
    }

    private static void RequireIds(CreateDimensionRequest request, int count, string kind)
    {
        if (request.Ids is null || request.Ids.Count != count)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                string.Format(CultureInfo.InvariantCulture, "A {0} dimension takes exactly {1} id(s).", kind, count),
                "Pass the ids of the element(s) to dimension.");
        }
    }

    private static XYZ InternalPoint(Document document, PlanPoint point, string argument)
    {
        if (point is null || double.IsNaN(point.X) || double.IsInfinity(point.X) || double.IsNaN(point.Y) || double.IsInfinity(point.Y))
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'" + argument + "' must be a finite point [x, y] in metres.", "For example [5.0, 3.0].");
        }

        Transform projectToInternal = CoordinateFrameResolver.Resolve(document, CoordinateFrames.Project).InternalToFrame.Inverse;
        return projectToInternal.OfPoint(new XYZ(Feet(point.X), Feet(point.Y), 0));
    }

    private static Prepared PrepareAngular(Document document, View view, CreateDimensionRequest request)
    {
        RequireIds(request, 2, Angular);
        if (view is not ViewPlan plan)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "An angular dimension is drawn in a plan view.", "Pass the id of a floor plan or ceiling plan.");
        }

        if (request.Through is null)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "An angular dimension needs a 'through' point.", "Pass a point of the dimension arc, inside the angle, for example [2, 2].");
        }

        long[] ids = [.. request.Ids];
        LineTarget first = DimensionTargets.PlanLine(document.GetElement(new ElementId(ids[0])), ids[0]);
        LineTarget second = DimensionTargets.PlanLine(document.GetElement(new ElementId(ids[1])), ids[1]);
        double z = plan.GenLevel?.Elevation ?? first.Point.Z;
        XYZ through = InternalPoint(document, request.Through, "through");

        // Planar math: where the two lines meet, and the two rays that frame the point 'through'.
        double cross = Cross(first.Direction, second.Direction);
        if (Math.Abs(cross) < 1e-3)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "The two elements are parallel.", "An angle needs two elements that cross.");
        }

        double along = Cross(second.Point - first.Point, second.Direction) / cross;
        var centre = new XYZ(first.Point.X + (first.Direction.X * along), first.Point.Y + (first.Direction.Y * along), z);
        XYZ toPoint = new(through.X - centre.X, through.Y - centre.Y, 0);
        double a = Cross(toPoint, second.Direction) / cross;
        double b = Cross(first.Direction, toPoint) / cross;
        double radius = toPoint.GetLength();
        if (radius < Feet(0.05) || Math.Abs(a) < 1e-6 || Math.Abs(b) < 1e-6)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'through' is too close to the corner or lies on one of the two elements.",
                "Pass a point inside the angle, a few centimetres or more from the corner.");
        }

        double start = Math.Atan2(Math.Sign(a) * first.Direction.Y, Math.Sign(a) * first.Direction.X);
        double delta = Math.Atan2(Math.Sign(b) * second.Direction.Y, Math.Sign(b) * second.Direction.X) - start;
        delta = Math.Atan2(Math.Sin(delta), Math.Cos(delta));
        double from = delta >= 0 ? start : start + delta;
        Arc arc = Arc.Create(centre, radius, from, from + Math.Abs(delta), XYZ.BasisX, XYZ.BasisY);
        return new Prepared(view, [], null, false) { OrderedIds = ids, Kind = Angular, AngularPlan = new AngularPlan(first, second, arc) };
    }

    private static Prepared PrepareArcLength(Document document, View view, CreateDimensionRequest request)
    {
        RequireIds(request, 1, ArcLength);
        DimensionCompatibility.EnsureArcLengthSupported();
        double gap = request.Distance ?? 0.5;
        if (double.IsNaN(gap) || double.IsInfinity(gap) || gap <= 0 || gap > 50)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'distance' must be between 0 and 50 metres.", "Pass for example 0.5.");
        }

        long id = request.Ids[0];
        ArcTarget target = DimensionTargets.ArcWithEnds(view, id > 0 ? document.GetElement(new ElementId(id)) : null, id);
        Arc measured = target.Arc;
        XYZ centre = measured.Center;
        XYZ x = (measured.GetEndPoint(0) - centre).Normalize();
        XYZ y = measured.Normal.CrossProduct(x);
        double sweep = measured.Length / measured.Radius;

        // The arc runs counter-clockwise about its normal; flip the axis when this one does not.
        XYZ middle = centre + (measured.Radius * ((Math.Cos(sweep / 2) * x) + (Math.Sin(sweep / 2) * y)));
        if (middle.DistanceTo(measured.Evaluate(0.5, normalized: true)) > Feet(0.001))
        {
            y = -y;
        }

        Arc annotation = Arc.Create(centre, measured.Radius + Feet(gap), 0, sweep, x, y);
        return new Prepared(view, [], null, false) { OrderedIds = [id], Kind = ArcLength, ArcLengthPlan = new ArcLengthPlan(target, annotation) };
    }

    private static Prepared PrepareSpot(Document document, View view, CreateDimensionRequest request, string kind)
    {
        RequireIds(request, 1, kind);
        if (request.Through is null)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "A spot dimension needs a 'through' point.", "Pass the point [x, y] of the element to measure.");
        }

        long id = request.Ids[0];
        XYZ at = InternalPoint(document, request.Through, "through");
        SpotTarget target = DimensionTargets.SpotReference(view, id > 0 ? document.GetElement(new ElementId(id)) : null, id, at.X, at.Y);
        PlanPoint offset = request.Offset ?? new PlanPoint(0.5, 0.5);
        if (double.IsNaN(offset.X) || double.IsInfinity(offset.X) || double.IsNaN(offset.Y) || double.IsInfinity(offset.Y))
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'offset' must be a finite [dx, dy] in metres.", "For example [0.5, 0.5].");
        }

        XYZ label = (view.RightDirection * Feet(offset.X)) + (view.UpDirection * Feet(offset.Y));
        return new Prepared(view, [], null, false) { OrderedIds = [id], Kind = kind, SpotPlan = new SpotPlan(target, label, request.Leader ?? false) };
    }

    private static double Cross(XYZ a, XYZ b) => (a.X * b.Y) - (a.Y * b.X);

    private static double Feet(double metres) => RevitUnits.ToFeet(metres);

    private static double Metres(double feet) => RevitUnits.ToRoundedMetres(feet);

    private sealed record AngularPlan(LineTarget First, LineTarget Second, Arc Arc);

    private sealed record ArcLengthPlan(ArcTarget Target, Arc Arc);

    private sealed record SpotPlan(SpotTarget Target, XYZ LabelOffset, bool Leader);

    private sealed record Prepared(View View, List<DimensionTarget> Targets, Reference? ArcReference, bool IsDiameter)
    {
        public IReadOnlyList<long> OrderedIds { get; init; } = [];

        public string Kind { get; init; } = Linear;

        public AngularPlan? AngularPlan { get; init; }

        public ArcLengthPlan? ArcLengthPlan { get; init; }

        public SpotPlan? SpotPlan { get; init; }
    }
}
