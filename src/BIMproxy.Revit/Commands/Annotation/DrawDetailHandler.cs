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
using BIMproxy.Revit.Commands.Walls;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Geometry;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Annotation;

/// <summary>Handler for <c>draw_detail</c> (annotation, Write): detail lines, filled regions and revision clouds.</summary>
public sealed class DrawDetailHandler : RevitWriteHandler<DrawDetailRequest, DrawDetailResult>
{
    private const string LineKind = "line";
    private const string FilledRegionKind = "filled_region";
    private const string RevisionCloudKind = "revision_cloud";

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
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
        int count = validated.Kind == LineKind ? SegmentCount(validated) : 1;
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
        View view = validated.View;
        List<XYZ> points = validated.Points.Select(p => ToViewPoint(document, view, p)).ToList();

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
                            // Line.CreateBound: since Revit 2014. Creation.Document.NewDetailCurve: since Revit 2011.
                            DetailCurve curve = document.Create.NewDetailCurve(view, Line.CreateBound(points[i], points[(i + 1) % points.Count]));
                            if (validated.LineStyle is { } style)
                            {
                                curve.LineStyle = style;
                            }

                            lines.Add(curve);
                        }

                        return lines;

                    case FilledRegionKind:
                        // FilledRegion.Create (view-specific): since Revit 2012. CurveLoop.Create: since Revit 2013.
                        return [FilledRegion.Create(document, validated.TypeId!, view.Id, [CurveLoop.Create(ClosedCurves(points))])];

                    default:
                        // RevisionCloud.Create: since Revit 2015.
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

    private static int SegmentCount(Validated validated) =>
        validated.Closed ? validated.Points.Count : validated.Points.Count - 1;

    private static List<Curve> ClosedCurves(List<XYZ> points)
    {
        var curves = new List<Curve>(points.Count);
        for (int i = 0; i < points.Count; i++)
        {
            curves.Add(Line.CreateBound(points[i], points[(i + 1) % points.Count]));
        }

        return curves;
    }

    private static XYZ ToViewPoint(Document document, View view, Point2D point)
    {
        double x = WallSupport.MetresToFeet(point.X);
        double y = WallSupport.MetresToFeet(point.Y);
        if (view is ViewPlan)
        {
            XYZ internalPoint = CoordinateFrameResolver.Resolve(document, CoordinateFrames.Project).InternalToFrame.Inverse.OfPoint(new XYZ(x, y, 0));
            return new XYZ(internalPoint.X, internalPoint.Y, view.GenLevel?.Elevation ?? view.Origin.Z);
        }

        return view.Origin + (view.RightDirection * x) + (view.UpDirection * y);
    }

    private static Validated Validate(Document document, DrawDetailRequest request)
    {
        string kind = request.Kind;
        if (kind is not (LineKind or FilledRegionKind or RevisionCloudKind))
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'kind' is not supported.", "Use line, filled_region or revision_cloud.");
        }

        if (request.ViewId <= 0 || document.GetElement(new ElementId(request.ViewId)) is not View view || view.IsTemplate || !AcceptsDetail(view, kind == RevisionCloudKind))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                kind == RevisionCloudKind
                    ? "'viewId' must be a plan, section, elevation, drafting or legend view, or a sheet."
                    : "'viewId' must be a plan, section, elevation, drafting or legend view.",
                "Call list_views (or list_sheets for a revision cloud on a sheet) and pick a view that accepts detail items.");
        }

        // FilledRegion.IsValidFilledRegionTypeId: since Revit 2012. Application.ShortCurveTolerance: since Revit 2014.
        double tolerance = UnitUtils.ConvertFromInternalUnits(document.Application.ShortCurveTolerance, UnitTypeId.Meters);
        bool closed = kind != LineKind || request.Closed == true;
        IReadOnlyList<Point2D> points = AnnotationRules.ValidatePolyline(request.Points, closed, tolerance);

        switch (kind)
        {
            case LineKind:
                return new Validated(kind, view, points, closed, ResolveLineStyle(document, request.LineStyle), null, null);

            case FilledRegionKind:
                return new Validated(kind, view, points, closed, null, ResolveRegionType(document, request.TypeId), null);

            default:
                if (request.RevisionId is not > 0 || document.GetElement(new ElementId(request.RevisionId.Value)) is not Revision revision)
                {
                    throw new BimproxyException(ErrorCodes.InvalidArguments, "'revisionId' is required and must be a revision of this document.", "Call list_revisions, or create one with manage_revisions.");
                }

                if (revision.Issued)
                {
                    throw new BimproxyException(ErrorCodes.InvalidArguments, "This revision is issued: Revit refuses new clouds for it.", "Choose a revision that is not issued, or unlock it with manage_revisions (issued: false).");
                }

                return new Validated(kind, view, AnnotationRules.Clockwise(points), closed, null, null, revision.Id);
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

        // Categories.get_Item, Category.GetGraphicsStyle: since Revit 2011.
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
        View View,
        IReadOnlyList<Point2D> Points,
        bool Closed,
        GraphicsStyle? LineStyle,
        ElementId? TypeId,
        ElementId? RevisionId);
}
