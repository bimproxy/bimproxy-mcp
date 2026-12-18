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
using BIMproxy.Contracts.Tools.Architecture;
using BIMproxy.Core.Content;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Geometry;
using BIMproxy.Revit.Commands.Walls;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Geometry;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Architecture;

/// <summary>
/// Handler for <c>create_roof</c> (architecture, Write): a footprint roof with a slope per edge, or an extrusion roof drawn from a
/// profile in a vertical plane.
/// </summary>
public sealed class CreateRoofHandler : OutlineHostHandler<CreateRoofRequest>
{
    private const string NotApplied = "value_not_applied";

    // Faces read back: more than a roof of this size is cut by the extractor anyway.
    private const int FacesRead = 100;

    /// <summary>Initializes a new instance.</summary>
    public CreateRoofHandler(ToolHandlerServices services, ModelTextFactory text)
        : base(services, text)
    {
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => HostTools.CreateRoof;

    /// <inheritdoc />
    protected override JsonTypeInfo<CreateRoofRequest> RequestTypeInfo => ContractsJsonContext.Default.CreateRoofRequest;

    /// <inheritdoc />
    protected override string Noun => "roof";

    /// <inheritdoc />
    protected override ElementTypeGroup DefaultTypeGroup => ElementTypeGroup.RoofType;

    /// <inheritdoc />
    protected override string CategoryId => "OST_Roofs";

    /// <inheritdoc />
    protected override BuiltInParameter OffsetParameter => BuiltInParameter.ROOF_LEVEL_OFFSET_PARAM;

    /// <inheritdoc />
    protected override bool IsAcceptedType(ElementType type) => type is RoofType;

    /// <inheritdoc />
    protected override double OffsetMetres(CreateRoofRequest request) => request.Offset ?? 0;

    /// <inheritdoc />
    protected override WritePlan Plan(WriteContext<CreateRoofRequest> context)
    {
        RoofRules.CheckKindArguments(context.Request);
        if (!RoofRules.IsExtrusion(context.Request.Kind))
        {
            return base.Plan(context);
        }

        Extrusion extrusion = ValidateExtrusion(context.Document.Document, context.Request);
        return new WritePlan(
            CreateCount: 2,
            ModifyCount: 0,
            DeleteCount: 0,
            DeletedKinds: DeletedElementKinds.None,
            Summary: string.Format(CultureInfo.InvariantCulture, "Create 1 roof by extrusion of a profile of {0} segments, with its reference plane.", extrusion.Edges.Count));
    }

    /// <inheritdoc />
    protected override OutlineHostResult Apply(WriteContext<CreateRoofRequest> context)
    {
        RoofRules.CheckKindArguments(context.Request);
        return RoofRules.IsExtrusion(context.Request.Kind) ? ApplyExtrusion(context) : base.Apply(context);
    }

    /// <inheritdoc />
    protected override void ValidateRequest(CreateRoofRequest request, int outerEdgeCount) =>
        _ = RoofRules.PlanEdges(request.Edges, outerEdgeCount, request.SlopeDegrees);

    /// <inheritdoc />
    protected override (IReadOnlyList<int> Edges, double? Degrees)? ReadSlope(Element created, IReadOnlyList<Curve> outer)
    {
        if (created is not FootPrintRoof roof)
        {
            return null;
        }

        // The edges Revit holds, found again by the middle of each curve of the outer loop.
        List<HeldEdge> held = HeldEdges(roof);
        var sloped = new List<int>();
        var ratios = new HashSet<double>();
        for (int i = 0; i < outer.Count; i++)
        {
            XYZ middle = outer[i].Evaluate(0.5, true);
            HeldEdge? match = held.OrderBy(h => PlanDistance(h.Middle, middle)).Cast<HeldEdge?>().FirstOrDefault();
            if (match is { Defines: true, Ratio: > 1e-9 })
            {
                sloped.Add(i + 1);
                ratios.Add(Math.Round(match.Value.Ratio, 9));
            }
        }

        // SlopeAngle is a rise over run ratio, not an angle; two different slopes have no single angle.
        return (sloped, ratios.Count switch
        {
            0 => (double?)0,
            1 => Math.Round(RoofRules.FromRatio(ratios.First()), 3),
            _ => null,
        });
    }

    /// <inheritdoc />
    protected override Element Create(Document document, IReadOnlyList<IReadOnlyList<Curve>> loops, Level level, ElementType type, CreateRoofRequest request) =>
        Create(document, loops, outerReversed: false, level, type, request);

    /// <inheritdoc />
    protected override Element Create(Document document, IReadOnlyList<IReadOnlyList<Curve>> loops, bool outerReversed, Level level, ElementType type, CreateRoofRequest request)
    {
        int outerCount = loops[0].Count;
        IReadOnlyList<RoofEdgePlan> plan = RoofRules.PlanEdges(request.Edges, outerCount, request.SlopeDegrees);

        // The outer loop may run the other way from the request: its curve index follows the segment number.
        Dictionary<int, RoofEdgePlan> byCurve = plan.ToDictionary(p => outerReversed ? outerCount - p.Segment : p.Segment - 1);

        // One array holds every loop, the outer one first: the others are the holes.
        var footprint = new CurveArray();
        var middles = new List<(XYZ Middle, int OuterIndex)>();
        for (int l = 0; l < loops.Count; l++)
        {
            for (int c = 0; c < loops[l].Count; c++)
            {
                footprint.Append(loops[l][c]);
                middles.Add((loops[l][c].Evaluate(0.5, true), l == 0 ? c : -1));
            }
        }

        // The mapping array must exist before the call.
        var edges = new ModelCurveArray();
        FootPrintRoof roof = document.Create.NewFootPrintRoof(footprint, level, (RoofType)type, out edges);

        // Each model curve is matched to its input curve by its middle: Revit does not promise the order.
        foreach (ModelCurve edge in edges)
        {
            XYZ middle = edge.GeometryCurve.Evaluate(0.5, true);
            int outerIndex = middles.OrderBy(m => PlanDistance(m.Middle, middle)).First().OuterIndex;
            if (outerIndex < 0)
            {
                roof.set_DefinesSlope(edge, false);
            }
            else if (byCurve.TryGetValue(outerIndex, out RoofEdgePlan? edgePlan))
            {
                roof.set_DefinesSlope(edge, true);
                roof.set_SlopeAngle(edge, RoofRules.ToRatio(edgePlan.SlopeDegrees));
                if (edgePlan.OverhangMetres is { } overhang)
                {
                    SetOverhang(roof, edge, edgePlan.Segment, overhang);
                }
            }
            else
            {
                // No slope asked (a flat roof): Revit's default is a slope on every edge.
                roof.set_DefinesSlope(edge, false);
            }
        }

        return roof;
    }

    /// <inheritdoc />
    protected override IReadOnlyList<RoofFaceResult>? Verify(WriteContext<CreateRoofRequest> context, Element created)
    {
        IReadOnlyList<RoofFaceResult> faces = ReadTopFaces(context.Document.Document, created);
        if (created is not FootPrintRoof roof)
        {
            return faces;
        }

        // What was asked against what the sketch holds, then what the sketch holds against the faces.
        List<HeldEdge> held = HeldEdges(roof).Where(h => h.Defines && h.Ratio > 1e-9).ToList();
        var asked = new List<double>();
        if (context.Request.Edges is { } named)
        {
            asked.AddRange(named.Select(e => e.SlopeDegrees ?? context.Request.SlopeDegrees ?? 0));
        }
        else if (context.Request.SlopeDegrees is > 0 and { } root)
        {
            asked.Add(root);
        }

        AddNotObtained(context, "the sketch of the roof", asked, held.Select(h => RoofRules.FromRatio(h.Ratio)));
        AddNotObtained(context, "the top faces of the roof", held.Where(h => h.Straight).Select(h => RoofRules.FromRatio(h.Ratio)), faces.Select(f => f.SlopeDegrees));
        return faces;
    }

    private static void AddNotObtained(WriteContext<CreateRoofRequest> context, string where, IEnumerable<double> asked, IEnumerable<double> got)
    {
        List<double> read = got.ToList();
        foreach (double missing in RoofRules.SlopesNotObtained(asked, read))
        {
            context.Warn(
                NotApplied,
                string.Format(
                    CultureInfo.InvariantCulture,
                    "slopeDegrees: a slope of {0} degrees was asked and {1} has none ({2}).",
                    missing,
                    where,
                    read.Count == 0 ? "no slope" : string.Join(", ", read.Select(g => Math.Round(g, 2).ToString(CultureInfo.InvariantCulture)).Distinct())));
        }
    }

    private static void SetOverhang(FootPrintRoof roof, ModelCurve edge, int segment, double metres)
    {
        try
        {
            roof.set_Overhang(edge, WallSupport.MetresToFeet(metres));
        }
        catch (Autodesk.Revit.Exceptions.InvalidOperationException ex)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Revit takes an overhang only on a roof drawn by picking walls (segment " + segment.ToString(CultureInfo.InvariantCulture) + ").",
                "Leave 'overhang' out and move the edge of the outline by the overhang instead.",
                ex);
        }
    }

    private static List<HeldEdge> HeldEdges(FootPrintRoof roof)
    {
        var held = new List<HeldEdge>();
        foreach (ModelCurveArray profile in roof.GetProfiles())
        {
            foreach (ModelCurve edge in profile)
            {
                Curve curve = edge.GeometryCurve;
                // Revit refuses to read the slope of an edge that does not define one.
                bool defines = roof.get_DefinesSlope(edge);
                held.Add(new HeldEdge(curve.Evaluate(0.5, true), defines, defines ? roof.get_SlopeAngle(edge) : 0, curve is Line));
            }
        }

        return held;
    }

    private static double PlanDistance(XYZ a, XYZ b) => Math.Sqrt(Math.Pow(a.X - b.X, 2) + Math.Pow(a.Y - b.Y, 2));

    private static IReadOnlyList<RoofFaceResult> ReadTopFaces(Document document, Element roof)
    {
        FaceReading? reading = ElementFaceExtractor.Read(roof, CoordinateFrameResolver.Resolve(document, CoordinateFrames.Project), FacesRead);
        return reading is null ? [] : RoofRules.TopFaces(reading.Faces);
    }

    private OutlineHostResult ApplyExtrusion(WriteContext<CreateRoofRequest> context)
    {
        Document document = context.Document.Document;
        Extrusion plan = ValidateExtrusion(document, context.Request);

        XYZ At(Point2D p) => plan.Origin + (plan.Direction * WallSupport.MetresToFeet(p.X)) + (XYZ.BasisZ * WallSupport.MetresToFeet(p.Y));
        var profile = new CurveArray();
        foreach (OutlineEdge edge in plan.Edges)
        {
            if (edge.Arc is { } arc)
            {
                (double mx, double my) = arc.MidPoint;
                profile.Append(Arc.Create(At(edge.Start), At(edge.End), At(new Point2D(mx, my))));
            }
            else
            {
                profile.Append(Line.CreateBound(At(edge.Start), At(edge.End)));
            }
        }

        (ExtrusionRoof roof, ReferencePlane plane) = context.Transaction("BIMproxy: create roof", () =>
        {
            try
            {
                // The view only matters for drafting views and sheets; a plan of the level is passed.
                using var plans = new FilteredElementCollector(document);
                View? view = plans.OfClass(typeof(ViewPlan)).Cast<ViewPlan>().FirstOrDefault(v => !v.IsTemplate && v.GenLevel?.Id == plan.Level.Id);
                ReferencePlane created = document.Create.NewReferencePlane(plan.Origin, plan.Origin + (plan.Direction * plan.LengthFeet), XYZ.BasisZ, view);
                document.Regenerate();

                // The extent is asked to the left of the line: it is turned when Revit's normal points to the right.
                XYZ left = new(-plan.Direction.Y, plan.Direction.X, 0);
                double sign = created.GetPlane().Normal.DotProduct(left) < 0 ? -1 : 1;
                double from = sign > 0 ? plan.From : -plan.To;
                double to = sign > 0 ? plan.To : -plan.From;
                ExtrusionRoof extruded = document.Create.NewExtrusionRoof(profile, created, plan.Level, plan.Type, WallSupport.MetresToFeet(from), WallSupport.MetresToFeet(to));
                document.Regenerate();
                return (extruded, created);
            }
            catch (Exception ex) when (ex is Autodesk.Revit.Exceptions.ArgumentException or Autodesk.Revit.Exceptions.InvalidOperationException)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "Revit refused to create the roof from this profile.",
                    "Check that the profile is one open chain with no vertical segment and no crossing, and that the type fits.",
                    ex);
            }
        });

        context.RecordCreated(roof);
        context.RecordCreated(plane);

        IReadOnlyList<RoofFaceResult> faces = ReadTopFaces(document, roof);
        IEnumerable<double> asked = plan.Edges.Where(e => e.Arc is null).Select(RoofRules.SegmentSlopeDegrees).Where(s => s < 89.5);
        AddNotObtained(context, "the top faces of the roof", asked, faces.Select(f => f.SlopeDegrees));
        (double? area, double? perimeter) = Measures(roof);

        return new OutlineHostResult(
            Element: RevitElements.ToRef(roof),
            Type: RevitElements.ToRef(plan.Type),
            TypeName: Text.Create(plan.Type.Name, DataClass.Technical),
            Level: RevitElements.ToRef(plan.Level),
            Offset: 0,
            Area: area,
            EdgeCount: plan.Edges.Count,
            SlopeDegrees: null,
            Perimeter: perimeter,
            SlopeEdges: null,
            TopFaces: faces);
    }

    private Extrusion ValidateExtrusion(Document document, CreateRoofRequest request)
    {
        Level level = WallSupport.ResolveLevel(document, request.LevelId, "levelId");
        var type = (RoofType)ResolveType(document, request.TypeId);
        double minMetres = UnitUtils.ConvertFromInternalUnits(document.Application.ShortCurveTolerance, UnitTypeId.Meters);

        _ = RoofRules.ReadLine(request.Line, minMetres);
        IReadOnlyList<OutlineEdge> edges = OutlineValidator.ValidateChain(request.Profile, request.Arcs, minMetres);
        (double from, double to) = RoofRules.ReadExtent(request.Start!.Value, request.End!.Value, minMetres);

        // The line in internal feet, at the elevation of the level: the plane of the profile is vertical through it.
        Transform projectToInternal = CoordinateFrameResolver.Resolve(document, CoordinateFrames.Project).InternalToFrame.Inverse;
        XYZ Internal(IReadOnlyList<double> p)
        {
            XYZ xy = projectToInternal.OfPoint(new XYZ(WallSupport.MetresToFeet(p[0]), WallSupport.MetresToFeet(p[1]), 0));
            return new XYZ(xy.X, xy.Y, level.Elevation);
        }

        XYZ origin = Internal(request.Line![0]);
        XYZ end = Internal(request.Line[1]);
        double length = origin.DistanceTo(end);
        return new Extrusion(level, type, origin, (end - origin) / length, length, edges, from, to);
    }

    private sealed record Extrusion(Level Level, RoofType Type, XYZ Origin, XYZ Direction, double LengthFeet, IReadOnlyList<OutlineEdge> Edges, double From, double To);

    private readonly record struct HeldEdge(XYZ Middle, bool Defines, double Ratio, bool Straight);
}
