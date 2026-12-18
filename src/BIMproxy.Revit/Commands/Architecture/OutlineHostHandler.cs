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
using BIMproxy.Contracts.Tools.Architecture;
using BIMproxy.Contracts.Tools.Walls;
using BIMproxy.Core.Content;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Geometry;
using BIMproxy.Core.Privacy;
using BIMproxy.Revit.Commands.Walls;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Geometry;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Architecture;

/// <summary>Base of the sketch-based host tools (<c>create_floor</c>, <c>create_ceiling</c>, <c>create_roof</c>)</summary>
public abstract class OutlineHostHandler<TRequest> : RevitWriteHandler<TRequest, OutlineHostResult>
    where TRequest : OutlineHostRequest
{
    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    protected OutlineHostHandler(ToolHandlerServices services, ModelTextFactory text)
        : base(services)
    {
        _text = text ?? throw new ArgumentNullException(nameof(text));
    }

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<WriteResult<OutlineHostResult>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseWriteResultOutlineHostResult;

    /// <inheritdoc />
    protected override UnitsInfo? Units => UnitsInfo.MetresProject;

    /// <summary>Gets the noun used in messages (floor, ceiling, roof).</summary>
    protected abstract string Noun { get; }

    /// <summary>Gets the type group of the default type.</summary>
    protected abstract ElementTypeGroup DefaultTypeGroup { get; }

    /// <summary>Gets the category of the accepted types, for error hints.</summary>
    protected abstract string CategoryId { get; }

    /// <summary>Returns whether <paramref name="type"/> is a type of this element.</summary>
    protected abstract bool IsAcceptedType(ElementType type);

    /// <summary>Gets the height offset from the level in metres.</summary>
    protected abstract double OffsetMetres(TRequest request);

    /// <summary>
    /// Reads the slope back from the element: the numbers (1 = first) of the edges of the outer loop that define a slope and
    /// their slope in degrees, or null for elements without slope.
    /// </summary>
    protected virtual (IReadOnlyList<int> Edges, double? Degrees)? ReadSlope(Element created, IReadOnlyList<Curve> outer) => null;

    /// <summary>Creates the element inside the transaction; <paramref name="loops"/> holds the outer loop (counter-clockwise) first, then the holes (clockwise).</summary>
    protected abstract Element Create(Document document, IReadOnlyList<IReadOnlyList<Curve>> loops, Level level, ElementType type, TRequest request);

    /// <summary>
    /// Creates the element when the outer loop was turned for the sketch (<paramref name="outerReversed"/>: its curves run the
    /// other way from the request). Calls the shorter overload by default.
    /// </summary>
    protected virtual Element Create(Document document, IReadOnlyList<IReadOnlyList<Curve>> loops, bool outerReversed, Level level, ElementType type, TRequest request) =>
        Create(document, loops, level, type, request);

    /// <summary>Checks the element Revit made against the request, adding warnings; returns the top faces read, or null for elements without any.</summary>
    protected virtual IReadOnlyList<RoofFaceResult>? Verify(WriteContext<TRequest> context, Element created) => null;

    /// <summary>Gets the parameter holding the offset from the level.</summary>
    protected abstract BuiltInParameter OffsetParameter { get; }

    /// <inheritdoc />
    protected override WritePlan Plan(WriteContext<TRequest> context)
    {
        Validated validated = Validate(context.Document.Document, context.Request);
        return new WritePlan(
            CreateCount: 1,
            ModifyCount: 0,
            DeleteCount: 0,
            DeletedKinds: DeletedElementKinds.None,
            Summary: string.Format(CultureInfo.InvariantCulture, "Create 1 {0} with {1} edges{2}.", Noun, validated.Loops[0].Count, validated.Loops.Count > 1 ? " and " + (validated.Loops.Count - 1).ToString(CultureInfo.InvariantCulture) + " hole(s)" : string.Empty));
    }

    /// <inheritdoc />
    protected override OutlineHostResult Apply(WriteContext<TRequest> context)
    {
        Document document = context.Document.Document;
        TRequest request = context.Request;
        Validated validated = Validate(document, request);
        double offsetFeet = WallSupport.MetresToFeet(OffsetMetres(request));

        Element created = context.Transaction("BIMproxy: create " + Noun, () =>
        {
            Element element;
            try
            {
                element = Create(document, validated.Loops, validated.OuterReversed, validated.Level, validated.Type, request);
            }
            catch (Exception ex) when (ex is Autodesk.Revit.Exceptions.ArgumentException or Autodesk.Revit.Exceptions.InvalidOperationException)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "Revit refused to create the " + Noun + " from this outline.",
                    "Check that the outline is one simple closed loop (no crossing, no duplicate point), that the holes are inside it and apart, and that the type fits.",
                    ex);
            }

            Parameter? offset = element.get_Parameter(OffsetParameter);
            if (offset is { IsReadOnly: false })
            {
                ParameterWrites.SetParameterOrThrow(offset, offsetFeet, "the offset of the new element");
            }

            document.Regenerate();
            return element;
        });

        context.RecordCreated(created);
        (double? area, double? perimeter) = Measures(created);
        (IReadOnlyList<int> Edges, double? Degrees)? slope = ReadSlope(created, validated.Loops[0]);
        IReadOnlyList<RoofFaceResult>? topFaces = Verify(context, created);

        return new OutlineHostResult(
            Element: RevitElements.ToRef(created),
            Type: RevitElements.ToRef(validated.Type),
            TypeName: _text.Create(validated.Type.Name, DataClass.Technical),
            Level: RevitElements.ToRef(validated.Level),
            Offset: WallSupport.FeetToRoundedMetres(offsetFeet),
            Area: area,
            EdgeCount: validated.Loops[0].Count,
            SlopeDegrees: slope?.Degrees,
            Perimeter: perimeter,
            SlopeEdges: slope is { } read ? InRequestOrder(read.Edges, validated) : null,
            TopFaces: topFaces);
    }

    /// <summary>Reads the area (m2) and the perimeter (m) Revit computed for an element; null when it gives none.</summary>
    protected static (double? Area, double? Perimeter) Measures(Element element)
    {
        double? areaFeet = element.get_Parameter(BuiltInParameter.HOST_AREA_COMPUTED)?.AsDouble();
        double? perimeterFeet = element.get_Parameter(BuiltInParameter.HOST_PERIMETER_COMPUTED)?.AsDouble();
        return (
            areaFeet is > 0 ? Math.Round(UnitUtils.ConvertFromInternalUnits(areaFeet.Value, UnitTypeId.SquareMeters), 3) : null,
            perimeterFeet is > 0 ? Math.Round(UnitUtils.ConvertFromInternalUnits(perimeterFeet.Value, UnitTypeId.Meters), 3) : null);
    }

    /// <summary>Gets the factory of model texts.</summary>
    protected ModelTextFactory Text => _text;

    /// <summary>
    /// Checks the arguments that depend on the kind of element, once the outer loop is known (<paramref name="outerEdgeCount"/> edges);
    /// throws <c>invalid_arguments</c>. Does nothing by default.
    /// </summary>
    protected virtual void ValidateRequest(TRequest request, int outerEdgeCount)
    {
    }

    // The outer loop may have been turned the other way for the sketch: its edges are numbered as the request has them.
    private static IReadOnlyList<int> InRequestOrder(IReadOnlyList<int> edges, Validated validated) =>
        validated.OuterReversed ? [.. edges.Select(e => validated.Loops[0].Count - e + 1).OrderBy(e => e)] : edges;

    private Validated Validate(Document document, TRequest request)
    {
        Level level = WallSupport.ResolveLevel(document, request.LevelId, "levelId");
        ElementType type = ResolveType(document, request.TypeId);
        bool hasOutline = request.Outline is { Count: > 0 };
        bool hasWalls = request.WallIds is { Count: > 0 };
        if (hasOutline == hasWalls)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Pass either 'outline' or 'wallIds'.",
                "For example {\"outline\": [[0,0],[10,0],[10,8],[0,8]], \"levelId\": 123}.");
        }

        if (hasWalls && request.Arcs is not null)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'arcs' goes with 'outline': the arc walls of 'wallIds' give their own curves.",
                "Pass the arcs with an 'outline', or pass 'wallIds' alone.");
        }

        if (request.Holes is { Count: > OutlineValidator.MaxHoles })
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'holes' accepts at most " + OutlineValidator.MaxHoles.ToString(CultureInfo.InvariantCulture) + " holes.",
                "Merge or drop holes, or split the element.");
        }

        double minSegmentMetres = UnitUtils.ConvertFromInternalUnits(document.Application.ShortCurveTolerance, UnitTypeId.Meters);
        Transform projectToInternal = CoordinateFrameResolver.Resolve(document, CoordinateFrames.Project).InternalToFrame.Inverse;
        OutlineSupport.Loop outer = hasOutline
            ? OutlineSupport.FromPoints(request.Outline!, request.Arcs, minSegmentMetres, projectToInternal, level.Elevation, "outline")
            : OutlineSupport.FromWalls(document, request.WallIds!, level.Elevation, minSegmentMetres);

        ValidateRequest(request, outer.Curves.Count);

        (IReadOnlyList<IReadOnlyList<Curve>> loops, bool outerReversed) = OutlineSupport.WithHoles(outer, request.Holes, minSegmentMetres, projectToInternal, level.Elevation);
        return new Validated(level, type, loops, outerReversed);
    }

    /// <summary>Finds the type asked for, or the default one of the element.</summary>
    protected ElementType ResolveType(Document document, long? typeId)
    {
        if (typeId is { } id)
        {
            if (id > 0 && document.GetElement(new ElementId(id)) is ElementType given && IsAcceptedType(given))
            {
                return given;
            }

            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'typeId' is not a " + Noun + " type of this document.",
                "Call list_types with category '" + CategoryId + "', or omit 'typeId' for the default type.",
                ErrorDetails.Technical(("typeId", id.ToString(CultureInfo.InvariantCulture))));
        }

        ElementId defaultId = document.GetDefaultElementTypeId(DefaultTypeGroup);
        if (document.GetElement(defaultId) is ElementType defaultType && IsAcceptedType(defaultType))
        {
            return defaultType;
        }

        using var collector = new FilteredElementCollector(document);
        return collector.WhereElementIsElementType().OfType<ElementType>().Where(IsAcceptedType).OrderBy(t => t.Name, StringComparer.Ordinal).FirstOrDefault()
            ?? throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "The model has no " + Noun + " type.",
                "Load or create a " + Noun + " type in Revit first.");
    }

    private sealed record Validated(Level Level, ElementType Type, IReadOnlyList<IReadOnlyList<Curve>> Loops, bool OuterReversed);
}

/// <summary>Builds closed outlines in internal coordinates from project points (with arcs) or from walls.</summary>
internal static class OutlineSupport
{
    /// <summary>A closed loop: its curves in internal coordinates and its polygon in project metres, both in the same order.</summary>
    /// <param name="Curves">Curves in internal feet, end to end, closed</param>
    /// <param name="Polygon">The loop in project metres, arcs tessellated</param>
    internal sealed record Loop(IReadOnlyList<Curve> Curves, IReadOnlyList<Point2D> Polygon);

    /// <summary>Builds a loop from points in project metres and arcs, validated first (closed, not self-crossing, arcs checked on a tessellation).</summary>
    public static Loop FromPoints(
        IReadOnlyList<IReadOnlyList<double>> points,
        IReadOnlyList<WallArcInput>? arcs,
        double minSegmentMetres,
        Transform projectToInternal,
        double elevationFeet,
        string parameterName)
    {
        IReadOnlyList<OutlineEdge> edges = OutlineValidator.ValidateLoop(points, arcs, minSegmentMetres, parameterName);

        XYZ ToInternal(double x, double y)
        {
            XYZ p = projectToInternal.OfPoint(new XYZ(WallSupport.MetresToFeet(x), WallSupport.MetresToFeet(y), 0));
            return new XYZ(p.X, p.Y, elevationFeet);
        }

        var curves = new List<Curve>(edges.Count);
        foreach (OutlineEdge edge in edges)
        {
            XYZ start = ToInternal(edge.Start.X, edge.Start.Y);
            XYZ end = ToInternal(edge.End.X, edge.End.Y);
            if (edge.Arc is { } arc)
            {
                (double mx, double my) = arc.MidPoint;
                curves.Add(Arc.Create(start, end, ToInternal(mx, my)));
            }
            else
            {
                curves.Add(Line.CreateBound(start, end));
            }
        }

        return new Loop(curves, OutlineValidator.ToPolygon(edges));
    }

    /// <summary>
    /// Turns the outer loop counter-clockwise and builds the holes (clockwise) around it, checked to lie inside it and apart.
    /// Returns the loops, the outer one first, and whether the outer loop was turned.
    /// </summary>
    public static (IReadOnlyList<IReadOnlyList<Curve>> Loops, bool OuterReversed) WithHoles(
        Loop outer,
        IReadOnlyList<OutlineHoleInput>? holes,
        double minSegmentMetres,
        Transform projectToInternal,
        double elevationFeet)
    {
        IReadOnlyList<Curve> outerCurves = Oriented(outer, counterclockwise: true);
        var loops = new List<IReadOnlyList<Curve>> { outerCurves };
        if (holes is { Count: > 0 })
        {
            var polygons = new List<IReadOnlyList<Point2D>>(holes.Count);
            for (int i = 0; i < holes.Count; i++)
            {
                OutlineHoleInput hole = holes[i] ?? throw new BimproxyException(ErrorCodes.InvalidArguments, "A hole of 'holes' is empty.", "Give each hole as {\"outline\": [[x, y], ...]}.");
                Loop loop = FromPoints(hole.Outline, hole.Arcs, minSegmentMetres, projectToInternal, elevationFeet, "holes[" + (i + 1).ToString(CultureInfo.InvariantCulture) + "].outline");
                polygons.Add(loop.Polygon);
                loops.Add(Oriented(loop, counterclockwise: false));
            }

            OutlineValidator.ValidateHoles(outer.Polygon, polygons, minSegmentMetres);
        }

        return (loops, !ReferenceEquals(outerCurves, outer.Curves));
    }

    /// <summary>Turns a loop the way the sketch wants it: the outer loop counter-clockwise, a hole clockwise, seen from above.</summary>
    public static IReadOnlyList<Curve> Oriented(Loop loop, bool counterclockwise)
    {
        if ((OutlineValidator.SignedArea(loop.Polygon) > 0) == counterclockwise)
        {
            return loop.Curves;
        }

        var reversed = new List<Curve>(loop.Curves.Count);
        for (int i = loop.Curves.Count - 1; i >= 0; i--)
        {
            reversed.Add(loop.Curves[i].CreateReversed());
        }

        return reversed;
    }

    /// <summary>
    /// Builds the loop from the location curves of walls that form one closed loop: straight and arc walls alike. The loop is
    /// checked not to cross itself on the tessellation of its curves.
    /// </summary>
    public static Loop FromWalls(Document document, IReadOnlyList<long> wallIds, double elevationFeet, double minSegmentMetres)
    {
        if (wallIds.Count < 3 || wallIds.Count > OutlineValidator.MaxPoints)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'wallIds' needs 3 to 200 walls.", "Pass the walls around the shape.");
        }

        var remaining = new List<Curve>(wallIds.Count);
        foreach (long id in wallIds.Distinct())
        {
            if (document.GetElement(new ElementId(id)) is not Wall { Location: LocationCurve { Curve: { } curve } })
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "An id of 'wallIds' is not a wall with a location line.",
                    "Use query_elements with category 'OST_Walls' to get the wall ids.",
                    ErrorDetails.Technical(("id", id.ToString(CultureInfo.InvariantCulture))));
            }

            // Moves the wall line to the outline elevation.
            remaining.Add(curve.CreateTransformed(Transform.CreateTranslation(new XYZ(0, 0, elevationFeet - curve.GetEndPoint(0).Z))));
        }

        double tolerance = WallSupport.MetresToFeet(0.01);
        var ordered = new List<Curve> { remaining[0] };
        remaining.RemoveAt(0);
        while (remaining.Count > 0)
        {
            XYZ end = ordered[ordered.Count - 1].GetEndPoint(1);
            int index = remaining.FindIndex(c => c.GetEndPoint(0).DistanceTo(end) < tolerance || c.GetEndPoint(1).DistanceTo(end) < tolerance);
            if (index < 0)
            {
                throw NotClosed();
            }

            Curve next = remaining[index];
            remaining.RemoveAt(index);

            ordered.Add(next.GetEndPoint(0).DistanceTo(end) < tolerance ? next : next.CreateReversed());
        }

        if (ordered[ordered.Count - 1].GetEndPoint(1).DistanceTo(ordered[0].GetEndPoint(0)) >= tolerance)
        {
            throw NotClosed();
        }

        // Project metres, for the crossing check and the holes.
        Transform internalToProject = CoordinateFrameResolver.Resolve(document, CoordinateFrames.Project).InternalToFrame;
        var polygon = new List<Point2D>();
        var edgeOfVertex = new List<int>();
        for (int i = 0; i < ordered.Count; i++)
        {
            IList<XYZ> points = ordered[i].Tessellate();
            for (int k = 0; k < points.Count - 1; k++)
            {
                XYZ p = internalToProject.OfPoint(points[k]);
                polygon.Add(new Point2D(RevitUnits.ToMetres(p.X), RevitUnits.ToMetres(p.Y)));
                edgeOfVertex.Add(i);
            }
        }

        OutlineValidator.ThrowIfSelfCrossing(polygon, edgeOfVertex, "wallIds");
        if (Math.Abs(OutlineValidator.SignedArea(polygon)) < minSegmentMetres * minSegmentMetres)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'wallIds' enclose no surface.", "Pass the walls around the shape.");
        }

        return new Loop(ordered, polygon);
    }

    private static BimproxyException NotClosed() =>
        new(
            ErrorCodes.InvalidArguments,
            "The walls of 'wallIds' do not form one closed loop (their location lines must meet end to end).",
            "Pass only the walls around the shape, or pass an 'outline' of points instead.");
}
