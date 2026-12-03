// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Analysis;
using BIMproxy.Core.Analysis;
using BIMproxy.Core.Content;
using BIMproxy.Core.Errors;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Naming;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Analysis;

/// <summary>Handler for <c>measure</c> (analysis, Read): distance, centroid, area and volume, ray and point projection.</summary>
public sealed class MeasureHandler : RevitToolHandler<MeasureRequest, MeasureResult>
{
    private const int MaxSamplePoints = 1500;
    private const int MaxSegments = 3000;
    private const int DefaultMaxHits = 5;
    private const int MaxMaxHits = 50;

    private readonly ModelTextFactory _text;
    private readonly CategoryCatalog _categories;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    /// <param name="text">Model text factory.</param>
    /// <param name="categories">Category catalog.</param>
    public MeasureHandler(ToolHandlerServices services, ModelTextFactory text, CategoryCatalog categories)
        : base(services)
    {
        _text = text ?? throw new ArgumentNullException(nameof(text));
        _categories = categories ?? throw new ArgumentNullException(nameof(categories));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => AnalysisTools.Measure;

    /// <inheritdoc />
    protected override JsonTypeInfo<MeasureRequest> RequestTypeInfo => ContractsJsonContext.Default.MeasureRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<MeasureResult>> ResponseTypeInfo => ContractsJsonContext.Default.ToolResponseMeasureResult;

    /// <inheritdoc />
    protected override UnitsInfo? Units => UnitsInfo.MetresProject;

    /// <inheritdoc />
    protected override MeasureResult Execute(ToolCall<MeasureRequest> toolCall)
    {
        Document document = toolCall.Document.Document;
        MeasureRequest request = toolCall.Request;
        return request.Kind switch
        {
            MeasureKinds.Distance => Distance(document, request, toolCall.CancellationToken),
            MeasureKinds.BoxCentroid => PerElement(document, request, withSolids: false, toolCall),
            MeasureKinds.AreaVolume => PerElement(document, request, withSolids: true, toolCall),
            MeasureKinds.Ray => Ray(document, request, toolCall),
            MeasureKinds.ProjectPoint => ProjectPoint(document, request),
            _ => throw new BimproxyException(ErrorCodes.InvalidArguments, "Unknown 'kind'.", "Use distance, box_centroid, area_volume, ray or project_point."),
        };
    }

    private static MeasureResult Distance(Document document, MeasureRequest request, CancellationToken cancellationToken)
    {
        Transform projectToInternal = AnalysisSupport.ProjectToInternal(document);
        Transform internalToProject = AnalysisSupport.InternalToProject(document);
        int idCount = request.Ids?.Count ?? 0;
        int pointCount = request.Points?.Count ?? 0;

        if (idCount == 0 && pointCount == 2)
        {
            XYZ a = ToInternal(projectToInternal, request.Points![0], "points[0]");
            XYZ b = ToInternal(projectToInternal, request.Points[1], "points[1]");
            return PointDistance(internalToProject, a, b, "points");
        }

        if (idCount == 1 && pointCount == 1)
        {
            Element element = GetElements(document, request.Ids!, 1)[0];
            using Options options = AnalysisSupport.CreateOptions();
            XYZ point = ToInternal(projectToInternal, request.Points![0], "points[0]");
            (XYZ Point, double Distance, XYZ? Normal) closest = ClosestOnSolids(RequireSolids(element, options), point)
                ?? throw new BimproxyException(ErrorCodes.InvalidArguments, "No face of the element could be projected on.", "Use points, or an element with solid geometry.");
            return PointDistance(internalToProject, point, closest.Point, "face_projection");
        }

        if (idCount == 2 && pointCount == 0)
        {
            List<Element> pair = GetElements(document, request.Ids!, 2);
            if (pair.Count != 2)
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "'distance' needs two different elements.", "Pass two distinct ids.");
            }

            return ElementDistance(internalToProject, pair[0], pair[1], cancellationToken);
        }

        throw new BimproxyException(
            ErrorCodes.InvalidArguments,
            "'distance' needs 2 'ids', or 2 'points', or 1 id with 1 point.",
            "Points are [x, y, z] in metres, project coordinates.");
    }

    private static MeasureResult PointDistance(Transform internalToProject, XYZ from, XYZ to, string method) =>
        new(
            MeasureKinds.Distance,
            AnalysisSupport.Metres(from.DistanceTo(to)),
            AnalysisSupport.ToProject(internalToProject, from),
            AnalysisSupport.ToProject(internalToProject, to),
            null,
            method,
            null,
            null,
            null);

    private static MeasureResult ElementDistance(Transform internalToProject, Element first, Element second, CancellationToken cancellationToken)
    {
        using Options options = AnalysisSupport.CreateOptions();
        List<Solid> a = RequireSolids(first, options);
        List<Solid> b = RequireSolids(second, options);

        if (AnalysisSupport.GetBox(first) is { } boxA && AnalysisSupport.GetBox(second) is { } boxB && boxA.Overlaps(boxB)
            && TryIntersection(a, b) is { } common)
        {
            IReadOnlyList<double> at = AnalysisSupport.ToProject(internalToProject, common);
            return new MeasureResult(MeasureKinds.Distance, 0, at, at, true, "solid_intersection", null, null, null);
        }

        // Closest vertex-to-face pairs in both directions: exact for planar and box-like geometry, close for curved geometry.
        (XYZ From, XYZ To, double Distance)? best = null;
        foreach (XYZ sample in Samples(a))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (ClosestOnSolids(b, sample) is { } hit && (best is null || hit.Distance < best.Value.Distance))
            {
                best = (sample, hit.Point, hit.Distance);
            }
        }

        foreach (XYZ sample in Samples(b))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (ClosestOnSolids(a, sample) is { } hit && (best is null || hit.Distance < best.Value.Distance))
            {
                best = (hit.Point, sample, hit.Distance);
            }
        }

        // Closest points between the edges of both solids (skew edges meet inside their spans, not at a vertex).
        string method = "vertex_to_face";
        if (ClosestBetweenEdges(Segments(a), Segments(b), cancellationToken) is { } edges && (best is null || edges.Distance < best.Value.Distance))
        {
            best = edges;
            method = "edge_to_edge";
        }

        if (best is { } result)
        {
            return new MeasureResult(
                MeasureKinds.Distance,
                AnalysisSupport.Metres(result.Distance),
                AnalysisSupport.ToProject(internalToProject, result.From),
                AnalysisSupport.ToProject(internalToProject, result.To),
                false,
                method,
                null,
                null,
                null);
        }

        throw new BimproxyException(ErrorCodes.InvalidArguments, "The distance could not be computed from the solids of these elements.", "Measure between points instead.");
    }

    private static MeasureResult ProjectPoint(Document document, MeasureRequest request)
    {
        if ((request.Ids?.Count ?? 0) != 1 || (request.Points?.Count ?? 0) != 1)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'project_point' needs 1 id and 1 point.", "Pass one element id and one point [x, y, z] in metres.");
        }

        Transform internalToProject = AnalysisSupport.InternalToProject(document);
        Element element = GetElements(document, request.Ids, 1)[0];
        XYZ point = ToInternal(AnalysisSupport.ProjectToInternal(document), request.Points![0], "points[0]");
        using Options options = AnalysisSupport.CreateOptions();
        (XYZ Point, double Distance, XYZ? Normal) closest = ClosestOnSolids(RequireSolids(element, options), point)
            ?? throw new BimproxyException(ErrorCodes.InvalidArguments, "No face of the element could be projected on.", "Use an element with solid geometry.");
        return new MeasureResult(
            MeasureKinds.ProjectPoint,
            AnalysisSupport.Metres(closest.Distance),
            null,
            AnalysisSupport.ToProject(internalToProject, closest.Point),
            null,
            "face_projection",
            closest.Normal is { } n ? [Math.Round(n.X, 6), Math.Round(n.Y, 6), Math.Round(n.Z, 6)] : null,
            null,
            null);
    }

    private static MeasureResult PerElement(Document document, MeasureRequest request, bool withSolids, ToolCall<MeasureRequest> toolCall)
    {
        List<Element> elements = GetElements(document, request.Ids, AnalysisLimits.MaxMeasuredElements);
        Transform internalToProject = AnalysisSupport.InternalToProject(document);
        using Options options = AnalysisSupport.CreateOptions();
        var rows = new List<MeasuredElement>(elements.Count);
        foreach (Element element in elements)
        {
            toolCall.CancellationToken.ThrowIfCancellationRequested();
            List<Solid> solids = AnalysisSupport.GetSolids(element, options);
            if (withSolids)
            {
                rows.Add(new MeasuredElement(
                    RevitElements.ToRef(element),
                    null,
                    null,
                    null,
                    null,
                    solids.Count,
                    AnalysisSupport.CubicMetres(solids.Sum(s => s.Volume)),
                    AnalysisSupport.SquareMetres(solids.Sum(s => s.SurfaceArea)),
                    ReadArea(element),
                    ReadVolume(element)));
                continue;
            }

            BoundingBoxXYZ? box = element.get_BoundingBox(null);
            AnalysisBox? bounds = AnalysisSupport.GetBox(element);
            XYZ? centroid = AnalysisSupport.Centroid(solids);
            IReadOnlyList<double>? min = null;
            IReadOnlyList<double>? max = null;
            IReadOnlyList<double>? center = null;
            if (box is not null && bounds is { } b)
            {
                var lo = new XYZ(b.MinX, b.MinY, b.MinZ);
                var hi = new XYZ(b.MaxX, b.MaxY, b.MaxZ);
                min = AnalysisSupport.ToProject(internalToProject, lo);
                max = AnalysisSupport.ToProject(internalToProject, hi);
                center = AnalysisSupport.ToProject(internalToProject, (lo + hi) / 2);
            }

            rows.Add(new MeasuredElement(
                RevitElements.ToRef(element),
                min,
                max,
                center,
                centroid is null ? null : AnalysisSupport.ToProject(internalToProject, centroid),
                solids.Count,
                null,
                null,
                null,
                null));
        }

        return new MeasureResult(request.Kind, null, null, null, null, null, null, rows, null);
    }

    private MeasureResult Ray(Document document, MeasureRequest request, ToolCall<MeasureRequest> toolCall)
    {
        (double X, double Y, double Z) origin = AnalysisRules.ValidatePoint(request.Origin, "origin");
        (double X, double Y, double Z) direction = AnalysisRules.ValidatePoint(request.Direction, "direction");
        if (Math.Abs(direction.X) + Math.Abs(direction.Y) + Math.Abs(direction.Z) < 1e-9)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'direction' must not be zero.", "Give a direction such as [0, 0, -1].");
        }

        int maxHits = request.MaxHits ?? DefaultMaxHits;
        if (maxHits < 1 || maxHits > MaxMaxHits)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'maxHits' must be between 1 and 50.", "Use a smaller 'maxHits'.");
        }

        View3D view = ResolveView3D(document, request.ViewId, out bool chosen);
        if (!chosen)
        {
            toolCall.Warn(
                "ray_view_used",
                "No 'viewId' was given: the ray was cast in the 3D view with id " + RevitElements.ToInt64(view.Id) + (view.IsSectionBoxActive ? ", which has a section box" : string.Empty)
                + ". Hidden categories, hidden elements and the section box of that view change what the ray hits; pass 'viewId' to choose the view.");
        }
        ElementFilter filter = request.Categories is { Count: > 0 }
            ? new ElementMulticategoryFilter(request.Categories.Distinct().Select(_categories.ResolveOrThrow).ToList())
            : new ElementIsElementTypeFilter(true);

        Transform projectToInternal = AnalysisSupport.ProjectToInternal(document);
        Transform internalToProject = AnalysisSupport.InternalToProject(document);
        XYZ start = AnalysisSupport.ToInternal(projectToInternal, origin);
        XYZ vector = projectToInternal.OfVector(new XYZ(direction.X, direction.Y, direction.Z)).Normalize();

        // ReferenceIntersector: since Revit 2013. Find returns the references nearest first.
        var intersector = new ReferenceIntersector(filter, FindReferenceTarget.Element, view);
        var hits = new List<RayHit>();
        var seen = new HashSet<long>();
        foreach (ReferenceWithContext hit in intersector.Find(start, vector).OrderBy(h => h.Proximity))
        {
            Reference reference = hit.GetReference();
            Element? element = document.GetElement(reference.ElementId);
            if (element is null || element.Category is not { CategoryType: CategoryType.Model } category || !seen.Add(RevitElements.ToInt64(element.Id)))
            {
                continue;
            }

            hits.Add(new RayHit(
                RevitElements.ToRef(element),
                _text.Create(category.Name, DataClass.Technical),
                AnalysisSupport.Metres(hit.Proximity),
                AnalysisSupport.ToProject(internalToProject, reference.GlobalPoint)));
            if (hits.Count >= maxHits)
            {
                break;
            }
        }

        return new MeasureResult(MeasureKinds.Ray, null, null, null, null, null, null, null, hits);
    }

    private static View3D ResolveView3D(Document document, long? viewId, out bool chosen)
    {
        chosen = viewId is not null;
        if (viewId is { } id)
        {
            if (document.GetElement(new ElementId(id)) is View3D requested && !requested.IsTemplate && !requested.IsPerspective)
            {
                return requested;
            }

            throw new BimproxyException(ErrorCodes.InvalidArguments, "'viewId' is not an orthogonal 3D view.", "Use the id of a 3D view that is not a template and not perspective (list_views).");
        }

        using var collector = new FilteredElementCollector(document);
        // A view without section box sees the whole model: it is preferred.
        View3D? found = collector.OfClass(typeof(View3D)).Cast<View3D>()
            .Where(v => !v.IsTemplate && !v.IsPerspective)
            .OrderBy(v => v.IsSectionBoxActive ? 1 : 0)
            .ThenBy(v => RevitElements.ToInt64(v.Id))
            .FirstOrDefault();
        return found ?? throw new BimproxyException(ErrorCodes.InvalidArguments, "The document has no orthogonal 3D view for the ray.", "Create a 3D view first, then pass its 'viewId'.");
    }

    private static List<Element> GetElements(Document document, IReadOnlyList<long>? ids, int max)
    {
        if (ids is null || ids.Count == 0 || ids.Count > max)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, $"'ids' must hold between 1 and {max} element ids.", "Pass the 64-bit ElementIds to measure.");
        }

        var elements = new List<Element>(ids.Count);
        foreach (long id in ids.Distinct())
        {
            Element? element = id > 0 ? document.GetElement(new ElementId(id)) : null;
            if (element is null || element is ElementType)
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "An id is not a model element of this document.", "Verify the ids with query_elements.");
            }

            elements.Add(element);
        }

        return elements;
    }

    private static XYZ ToInternal(Transform projectToInternal, IReadOnlyList<double> point, string name) =>
        AnalysisSupport.ToInternal(projectToInternal, AnalysisRules.ValidatePoint(point, name));

    private static List<Solid> RequireSolids(Element element, Options options)
    {
        List<Solid> solids = AnalysisSupport.GetSolids(element, options);
        if (solids.Count == 0)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "An element has no solid geometry.", "Measure between points, or pick an element with a solid (wall, floor, column...).");
        }

        return solids;
    }

    private static XYZ? TryIntersection(List<Solid> first, List<Solid> second)
    {
        foreach (Solid a in first)
        {
            foreach (Solid b in second)
            {
                try
                {
                    Solid? common = BooleanOperationsUtils.ExecuteBooleanOperation(a, b, BooleanOperationsType.Intersect);
                    if (common is { Faces.Size: > 0 } && common.Volume > 1e-9)
                    {
                        return common.ComputeCentroid();
                    }
                }
                catch (Autodesk.Revit.Exceptions.InvalidOperationException)
                {
                    // Revit cannot intersect these two solids: fall back to the vertex-to-face distance.
                    continue;
                }
            }
        }

        return null;
    }

    private static List<(XYZ From, XYZ To)> Segments(List<Solid> solids)
    {
        var segments = new List<(XYZ From, XYZ To)>();
        foreach (Solid solid in solids)
        {
            foreach (Edge edge in solid.Edges)
            {
                IList<XYZ> points = edge.Tessellate();
                for (int i = 1; i < points.Count; i++)
                {
                    segments.Add((points[i - 1], points[i]));
                }
            }
        }

        if (segments.Count <= MaxSegments)
        {
            return segments;
        }

        double step = (double)segments.Count / MaxSegments;
        return Enumerable.Range(0, MaxSegments).Select(i => segments[(int)(i * step)]).ToList();
    }

    private static (XYZ From, XYZ To, double Distance)? ClosestBetweenEdges(List<(XYZ From, XYZ To)> first, List<(XYZ From, XYZ To)> second, CancellationToken cancellationToken)
    {
        (XYZ From, XYZ To, double Distance)? best = null;
        double bestDistance = double.MaxValue;
        foreach ((XYZ p1, XYZ q1) in first)
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach ((XYZ p2, XYZ q2) in second)
            {
                var result = SegmentGeometry.ClosestPoints((p1.X, p1.Y, p1.Z), (q1.X, q1.Y, q1.Z), (p2.X, p2.Y, p2.Z), (q2.X, q2.Y, q2.Z));
                if (result.Distance < bestDistance)
                {
                    bestDistance = result.Distance;
                    best = (new XYZ(result.OnFirst.X, result.OnFirst.Y, result.OnFirst.Z), new XYZ(result.OnSecond.X, result.OnSecond.Y, result.OnSecond.Z), result.Distance);
                }
            }
        }

        return best;
    }

    private static List<XYZ> Samples(List<Solid> solids)
    {
        var points = new List<XYZ>();
        foreach (Solid solid in solids)
        {
            foreach (Edge edge in solid.Edges)
            {
                points.AddRange(edge.Tessellate());
            }
        }

        if (points.Count <= MaxSamplePoints)
        {
            return points;
        }

        double step = (double)points.Count / MaxSamplePoints;
        return Enumerable.Range(0, MaxSamplePoints).Select(i => points[(int)(i * step)]).ToList();
    }

    private static (XYZ Point, double Distance, XYZ? Normal)? ClosestOnSolids(List<Solid> solids, XYZ point)
    {
        (XYZ Point, double Distance, XYZ? Normal)? best = null;
        foreach (Solid solid in solids)
        {
            foreach (Face face in solid.Faces)
            {
                // Face.Project: since Revit 2011; returns null when the nearest point is outside the face.
                IntersectionResult? result = face.Project(point);
                if (result is null || (best is not null && result.Distance >= best.Value.Distance))
                {
                    continue;
                }

                XYZ? normal = result.UVPoint is { } uv ? face.ComputeNormal(uv) : null;
                best = (result.XYZPoint, result.Distance, normal);
            }
        }

        return best;
    }

    private static double? ReadArea(Element element) =>
        ReadDouble(element, BuiltInParameter.HOST_AREA_COMPUTED, BuiltInParameter.ROOM_AREA) is { } v
            ? AnalysisSupport.SquareMetres(v)
            : null;

    private static double? ReadVolume(Element element) =>
        ReadDouble(element, BuiltInParameter.HOST_VOLUME_COMPUTED, BuiltInParameter.ROOM_VOLUME) is { } v
            ? AnalysisSupport.CubicMetres(v)
            : null;

    private static double? ReadDouble(Element element, params BuiltInParameter[] parameters)
    {
        foreach (BuiltInParameter id in parameters)
        {
            Parameter? parameter = element.get_Parameter(id);
            if (parameter is { HasValue: true, StorageType: StorageType.Double })
            {
                return parameter.AsDouble();
            }
        }

        return null;
    }
}
