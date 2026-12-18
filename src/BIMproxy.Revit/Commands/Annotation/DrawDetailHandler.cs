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
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Geometry;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Annotation;

/// <summary>Handler for <c>draw_detail</c> (annotation, Write): detail lines, filled regions, revision clouds and model lines.</summary>
public sealed class DrawDetailHandler : RevitWriteHandler<DrawDetailRequest, DrawDetailResult>
{
    private const string LineKind = "line";
    private const string FilledRegionKind = "filled_region";
    private const string RevisionCloudKind = "revision_cloud";
    private const string ModelLineKind = "model_line";

    /// <summary>Initializes a new instance.</summary>
    public DrawDetailHandler(ToolHandlerServices services)
        : base(services)
    {
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => DrawDetailTool.Descriptor;

    /// <inheritdoc />
    protected override JsonTypeInfo<DrawDetailRequest> RequestTypeInfo => ContractsJsonContext.Default.DrawDetailRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<WriteResult<DrawDetailResult>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseWriteResultDrawDetailResult;

    /// <inheritdoc />
    protected override WritePlan Plan(WriteContext<DrawDetailRequest> context)
    {
        Validated validated = Validate(context.Document.Document, context.Request);
        int count = validated.Kind is LineKind or ModelLineKind ? SegmentCount(validated) : 1;
        return new WritePlan(
            CreateCount: count,
            ModifyCount: 0,
            DeleteCount: 0,
            DeletedKinds: DeletedElementKinds.None,
            Summary: string.Format(CultureInfo.InvariantCulture, "Draw {0} ({1} element(s)).", validated.Kind, count));
    }

    /// <inheritdoc />
    protected override DrawDetailResult Apply(WriteContext<DrawDetailRequest> context)
    {
        Document document = context.Document.Document;
        Validated validated = Validate(document, context.Request);
        if (validated.Kind == ModelLineKind)
        {
            return DrawModelLines(context, validated);
        }

        View view = validated.View!;
        List<XYZ> points = validated.Points.Select(p => AnnotationSupport.ToViewPoint(document, view, p.X, p.Y)).ToList();

        List<Element> created = context.Transaction<List<Element>>("BIMproxy: draw detail", () =>
        {
            try
            {
                switch (validated.Kind)
                {
                    case LineKind:
                        var lines = new List<Element>();
                        int segments = SegmentCount(validated);
                        for (int i = 0; i < segments; i++)
                        {
                            DetailCurve curve = document.Create.NewDetailCurve(view, Line.CreateBound(points[i], points[(i + 1) % points.Count]));
                            if (validated.LineStyle is { } style)
                            {
                                curve.LineStyle = style;
                            }

                            lines.Add(curve);
                        }

                        return lines;

                    case FilledRegionKind:
                        return [FilledRegion.Create(document, validated.TypeId!, view.Id, [CurveLoop.Create(ClosedCurves(points))])];

                    default:
                        return [RevisionCloud.Create(document, view, validated.RevisionId!, ClosedCurves(points))];
                }
            }
            catch (Exception ex) when (ex is Autodesk.Revit.Exceptions.ArgumentException or Autodesk.Revit.Exceptions.InvalidOperationException)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "Revit cannot draw this shape in this view.",
                    "Check that the points make a valid shape (no self-intersection, not too small) and that the view accepts detail items.",
                    ex);
            }
        });

        foreach (Element element in created)
        {
            context.RecordCreated(element);
        }

        return new DrawDetailResult(validated.Kind, created.Select(RevitElements.ToRef).ToList());
    }

    private static DrawDetailResult DrawModelLines(WriteContext<DrawDetailRequest> context, Validated validated)
    {
        Document document = context.Document.Document;
        ModelLinePlan model = validated.Model!;
        Transform projectToInternal = CoordinateFrameResolver.Resolve(document, CoordinateFrames.Project).InternalToFrame.Inverse;
        List<XYZ> points = model.Points.Select(p => projectToInternal.OfPoint(ToFeet(p))).ToList();
        XYZ origin = projectToInternal.OfPoint(ToFeet(model.Origin));
        XYZ normal = projectToInternal.OfVector(new XYZ(model.Normal.X, model.Normal.Y, model.Normal.Z));

        (SketchPlane plane, List<Element> lines) = context.Transaction("BIMproxy: draw model lines", () =>
        {
            try
            {
                SketchPlane sketch = SketchPlane.Create(document, Plane.CreateByNormalAndOrigin(normal, origin));
                var created = new List<Element>();
                int segments = SegmentCount(validated);
                for (int i = 0; i < segments; i++)
                {
                    ModelCurve curve = document.Create.NewModelCurve(Line.CreateBound(points[i], points[(i + 1) % points.Count]), sketch);
                    if (validated.LineStyle is { } style)
                    {
                        curve.LineStyle = style;
                    }

                    created.Add(curve);
                }

                return (sketch, created);
            }
            catch (Exception ex) when (ex is Autodesk.Revit.Exceptions.ArgumentException or Autodesk.Revit.Exceptions.InvalidOperationException)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "Revit cannot draw these model lines.",
                    "Check that the points are in one plane and that no segment is shorter than a few millimetres.",
                    ex);
            }
        });

        context.RecordCreated(plane);
        foreach (Element line in lines)
        {
            context.RecordCreated(line);
        }

        return new DrawDetailResult(ModelLineKind, lines.Select(RevitElements.ToRef).ToList());
    }

    private static XYZ ToFeet(Point3D metres) => new(
        UnitUtils.ConvertToInternalUnits(metres.X, UnitTypeId.Meters),
        UnitUtils.ConvertToInternalUnits(metres.Y, UnitTypeId.Meters),
        UnitUtils.ConvertToInternalUnits(metres.Z, UnitTypeId.Meters));

    private static int SegmentCount(Validated validated)
    {
        int points = validated.Model?.Points.Count ?? validated.Points.Count;
        return validated.Closed ? points : points - 1;
    }

    private static List<Curve> ClosedCurves(List<XYZ> points)
    {
        var curves = new List<Curve>(points.Count);
        for (int i = 0; i < points.Count; i++)
        {
            curves.Add(Line.CreateBound(points[i], points[(i + 1) % points.Count]));
        }

        return curves;
    }

    private static Validated Validate(Document document, DrawDetailRequest request)
    {
        string kind = request.Kind;
        if (kind is not (LineKind or FilledRegionKind or RevisionCloudKind or ModelLineKind))
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'kind' is not supported.", "Use line, filled_region, revision_cloud or model_line.");
        }

        double tolerance = UnitUtils.ConvertFromInternalUnits(document.Application.ShortCurveTolerance, UnitTypeId.Meters);
        if (kind == ModelLineKind)
        {
            if (request.ViewId is not null)
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "'viewId' does not apply to 'model_line'.", "Model lines are in the model, not in a view: omit 'viewId'.");
            }

            bool modelClosed = request.Closed == true;
            ModelLinePlan model = ModelLineGeometry.Plan(request.Points, modelClosed, tolerance);
            return new Validated(kind, null, [], modelClosed, ResolveLineStyle(document, request.LineStyle), null, null, model);
        }

        if (request.ViewId is not > 0 || document.GetElement(new ElementId(request.ViewId.Value)) is not View view || view.IsTemplate || !AcceptsDetail(view, kind == RevisionCloudKind))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                kind == RevisionCloudKind
                    ? "'viewId' must be a plan, section, elevation, drafting or legend view, or a sheet."
                    : "'viewId' must be a plan, section, elevation, drafting or legend view.",
                "Call list_views (or list_sheets for a revision cloud on a sheet) and pick a view that accepts detail items.");
        }

        bool closed = kind != LineKind || request.Closed == true;
        IReadOnlyList<Point2D> points = AnnotationRules.ValidatePolyline(request.Points, closed, tolerance);

        switch (kind)
        {
            case LineKind:
                return new Validated(kind, view, points, closed, ResolveLineStyle(document, request.LineStyle), null, null, null);

            case FilledRegionKind:
                return new Validated(kind, view, points, closed, null, ResolveRegionType(document, request.TypeId), null, null);

            default:
                if (request.RevisionId is not > 0 || document.GetElement(new ElementId(request.RevisionId.Value)) is not Revision revision)
                {
                    throw new BimproxyException(ErrorCodes.InvalidArguments, "'revisionId' is required and must be a revision of this document.", "Call list_revisions, or create one with manage_revisions.");
                }

                if (revision.Issued)
                {
                    throw new BimproxyException(ErrorCodes.InvalidArguments, "This revision is issued: Revit refuses new clouds for it.", "Choose a revision that is not issued, or unlock it with manage_revisions (issued: false).");
                }

                return new Validated(kind, view, AnnotationRules.Clockwise(points), closed, null, null, revision.Id, null);
        }
    }

    private static bool AcceptsDetail(View view, bool allowSheet) => view.ViewType switch
    {
        ViewType.FloorPlan or ViewType.CeilingPlan or ViewType.EngineeringPlan or ViewType.AreaPlan
            or ViewType.Section or ViewType.Elevation or ViewType.Detail or ViewType.DraftingView or ViewType.Legend => true,
        ViewType.DrawingSheet => allowSheet,
        _ => false,
    };

    private static GraphicsStyle? ResolveLineStyle(Document document, string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        string wanted = name!.Trim();

        Category lines = document.Settings.Categories.get_Item(BuiltInCategory.OST_Lines);
        foreach (Category sub in lines.SubCategories)
        {
            if (string.Equals(sub.Name, wanted, StringComparison.OrdinalIgnoreCase) && sub.GetGraphicsStyle(GraphicsStyleType.Projection) is { } style)
            {
                return style;
            }
        }

        throw new BimproxyException(
            ErrorCodes.InvalidArguments,
            "'lineStyle' is not a line style of this document.",
            "Pass the name of a line style as shown in Manage > Object Styles > Lines, or omit it.");
    }

    private static ElementId ResolveRegionType(Document document, long? typeId)
    {
        if (typeId is { } id)
        {
            if (id <= 0 || !FilledRegion.IsValidFilledRegionTypeId(document, new ElementId(id)))
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "'typeId' is not a filled region type.", "Pass the id of a filled region type of this document, or omit it.");
            }

            return new ElementId(id);
        }

        using var collector = new FilteredElementCollector(document);
        return collector.OfClass(typeof(FilledRegionType)).Select(t => t.Id).OrderBy(RevitElements.ToInt64).FirstOrDefault()
            ?? throw new BimproxyException(ErrorCodes.InvalidArguments, "The model has no filled region type.", "Create a filled region type in Revit first.");
    }

    private sealed record Validated(
        string Kind,
        View? View,
        IReadOnlyList<Point2D> Points,
        bool Closed,
        GraphicsStyle? LineStyle,
        ElementId? TypeId,
        ElementId? RevisionId,
        ModelLinePlan? Model);
}
