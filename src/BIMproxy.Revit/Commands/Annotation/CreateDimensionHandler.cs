// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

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

/// <summary>
/// Handler for <c>create_dimension</c> (annotation, Write): linear dimension between walls, grids, doors, windows and openings
/// in a plan, section or elevation, or radial/diameter dimension of an arc.
/// </summary>
public sealed class CreateDimensionHandler : RevitWriteHandler<CreateDimensionRequest, CreateDimensionResult>
{
    private const string Linear = "linear";
    private const string Radial = "radial";
    private const string Diameter = "diameter";
    private const string Edges = "edges";
    private const string Centre = "centre";

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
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

        Element created = prepared.ArcReference is not null
            ? CreateRadial(context, document, prepared)
            : CreateLinear(context, document, prepared);

        context.RecordCreated(created);
        var values = new List<double>();
        if (created is Dimension dimension)
        {
            if (dimension.NumberOfSegments == 0)
            {
                values.Add(Metres(dimension.Value ?? 0));
            }
            else
            {
                foreach (DimensionSegment segment in dimension.Segments)
                {
                    values.Add(Metres(segment.Value ?? 0));
                }
            }
        }

        return new CreateDimensionResult(RevitElements.ToRef(created), values, prepared.OrderedIds);
    }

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
            // Section or elevation: the line lies in the view plane, runs along its horizontal direction, at the requested height.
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
                // Creation.ItemFactoryBase.NewDimension(View, Line, ReferenceArray): since Revit 2013.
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
        if (kind is not (Linear or Radial or Diameter))
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'kind' is not supported.", "Use linear, radial or diameter.");
        }

        if (request.Ids is null)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "Pass the ids of the elements to dimension.", "For example {\"ids\": [wall1, wall2], \"through\": {\"x\": 5, \"y\": 6}}.");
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
            return new Prepared(view, [], DimensionTargets.ArcReference(view, arcElement, arcId), kind == Diameter) { OrderedIds = [arcId] };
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

            // In a plan the elements must be parallel to the first one; in a section or elevation they are measured along the view.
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
        return new Prepared(view, ordered, null, false) { OrderedIds = ordered.Select(t => t.Id).ToList() };
    }

    private static double Feet(double metres) => RevitUnits.ToFeet(metres);

    private static double Metres(double feet) => RevitUnits.ToRoundedMetres(feet);

    private sealed record Prepared(View View, List<DimensionTarget> Targets, Reference? ArcReference, bool IsDiameter)
    {
        public IReadOnlyList<long> OrderedIds { get; init; } = [];
    }
}
