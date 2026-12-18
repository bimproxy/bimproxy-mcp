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
using BIMproxy.Core.Privacy;
using BIMproxy.Revit.Commands.Analysis;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Geometry;
using BIMproxy.Revit.Tools;
using ModelText = BIMproxy.Contracts.Model.ModelText;

namespace BIMproxy.Revit.Commands.Architecture;

/// <summary>
/// Handler for <c>create_hosted_sweep</c> (architecture, Write): a gutter or fascia on roof edges, a slab edge on floor edges, a
/// sweep or reveal on a wall. Edges are found by a point and by geometry, never by a name.
/// </summary>
public sealed class CreateHostedSweepHandler : RevitWriteHandler<CreateHostedSweepRequest, HostedSweepResult>
{
    private const string NotApplied = "value_not_applied";
    private const double LengthToleranceMetres = 0.0005;
    private const double AngleToleranceDegrees = 0.01;

    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    public CreateHostedSweepHandler(ToolHandlerServices services, ModelTextFactory text)
        : base(services)
    {
        _text = text ?? throw new ArgumentNullException(nameof(text));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => HostedSweepTools.CreateHostedSweep;

    /// <inheritdoc />
    protected override JsonTypeInfo<CreateHostedSweepRequest> RequestTypeInfo => ContractsJsonContext.Default.CreateHostedSweepRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<WriteResult<HostedSweepResult>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseWriteResultHostedSweepResult;

    /// <inheritdoc />
    protected override UnitsInfo? Units => UnitsInfo.MetresProject;

    /// <inheritdoc />
    protected override WritePlan Plan(WriteContext<CreateHostedSweepRequest> context)
    {
        Validated v = Validate(context.Document.Document, context.Request);
        int pieces = v.Wall is not null ? 1 : v.Runs.Count;
        return new WritePlan(
            pieces,
            0,
            0,
            DeletedElementKinds.None,
            string.Format(CultureInfo.InvariantCulture, "Create {0} {1} element(s).", pieces, context.Request.Kind));
    }

    /// <inheritdoc />
    protected override HostedSweepResult Apply(WriteContext<CreateHostedSweepRequest> context)
    {
        Document document = context.Document.Document;
        CreateHostedSweepRequest request = context.Request;
        Validated v = Validate(document, request);

        List<(Element Sweep, IReadOnlyList<HostEdge> Edges)> made = context.Transaction("BIMproxy: create " + request.Kind, () =>
        {
            var created = new List<(Element, IReadOnlyList<HostEdge>)>();
            if (v.Wall is { } wall)
            {
                created.Add((CreateWallSweep(v, wall, request), []));
            }
            else
            {
                foreach (IReadOnlyList<HostEdge> run in v.Runs)
                {
                    created.Add((CreateHosted(document, v, run), run));
                }
            }

            document.Regenerate();
            if (v.Wall is null)
            {
                foreach ((Element sweep, IReadOnlyList<HostEdge> edges) in created)
                {
                    SetPlacement(context, (HostedSweep)sweep, request);
                    document.Regenerate();

                    // Revit may answer without raising and leave an element with no length: nothing is kept then.
                    if (((HostedSweep)sweep).Length < document.Application.ShortCurveTolerance)
                    {
                        throw Refused(v, edges, null);
                    }
                }
            }

            return created;
        });

        foreach ((Element sweep, _) in made)
        {
            context.RecordCreated(sweep);
        }

        return v.Wall is { } plan ? ReadWall(context, v, made[0].Sweep, plan, request) : ReadHosted(context, v, made);
    }

    private static WallSweep CreateWallSweep(Validated v, WallSweepPlan plan, CreateHostedSweepRequest request)
    {
        bool reveal = request.Kind == HostedSweepKinds.Reveal;
        var info = new WallSweepInfo(reveal ? WallSweepType.Reveal : WallSweepType.Sweep, plan.Vertical)
        {
            DistanceMeasuredFrom = DistanceMeasuredFrom.Base,
            Distance = WallDistance(v.Host, plan),
        };
        if (request.HorizontalOffset is { } offset)
        {
            info.WallOffset = RevitUnits.ToFeet(offset);
        }

        if (request.Flip == true)
        {
            info.IsProfileFlipped = true;
        }

        try
        {
            return WallSweep.Create((Wall)v.Host, v.Type.Id, info);
        }
        catch (Exception ex) when (ex is Autodesk.Revit.Exceptions.ArgumentException or Autodesk.Revit.Exceptions.InvalidOperationException)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Revit refused to place the " + (reveal ? "reveal" : "sweep") + " on this wall.",
                "Check that the wall is a basic wall (not a curtain or stacked wall) and that the type has a profile.",
                ex);
        }
    }

    // A vertical sweep is placed by the parameter of the wall's location curve: feet along a line, radians along an arc.
    private static double WallDistance(Element wall, WallSweepPlan plan)
    {
        double feet = RevitUnits.ToFeet(plan.Metres);
        if (!plan.Vertical)
        {
            return feet;
        }

        Curve curve = ((LocationCurve)wall.Location).Curve;
        return curve.GetEndParameter(0) + (curve is Arc arc ? feet / arc.Radius : feet);
    }

    private static Element CreateHosted(Document document, Validated v, IReadOnlyList<HostEdge> run)
    {
        var references = new ReferenceArray();
        foreach (HostEdge edge in run)
        {
            references.Append(edge.Edge.Reference);
        }

        Element? created;
        try
        {
            created = v.Request.Kind switch
            {
                HostedSweepKinds.Gutter => document.Create.NewGutter((Autodesk.Revit.DB.Architecture.GutterType)v.Type, references),
                HostedSweepKinds.Fascia => document.Create.NewFascia((Autodesk.Revit.DB.Architecture.FasciaType)v.Type, references),
                _ => document.Create.NewSlabEdge((SlabEdgeType)v.Type, references),
            };
        }
        catch (Exception ex) when (ex is Autodesk.Revit.Exceptions.ArgumentException or Autodesk.Revit.Exceptions.InvalidOperationException)
        {
            throw Refused(v, run, ex);
        }

        return created ?? throw Refused(v, run, null);
    }

    private static BimproxyException Refused(Validated v, IReadOnlyList<HostEdge> run, Exception? inner)
    {
        string message = "Revit does not accept " + (run.Count == 1 ? "this edge" : "this run of edges") + " of the host for a " + v.Request.Kind.Replace('_', ' ') + ".";
        string hint = v.Request.Kind == HostedSweepKinds.SlabEdge
            ? "A slab edge follows the horizontal edges of a floor: pick another edge with 'near'."
            : "Pick another edge of the roof with 'near' (the eave edges are the usual ones); Revit refuses some edges, a valley among them when it is not on the roof outline.";
        return inner is null
            ? new BimproxyException(ErrorCodes.InvalidArguments, message, hint)
            : new BimproxyException(ErrorCodes.InvalidArguments, message, hint, inner);
    }

    private static void SetPlacement(WriteContext<CreateHostedSweepRequest> context, HostedSweep sweep, CreateHostedSweepRequest request)
    {
        // Revit raises when it cannot take a value: the element stays and the value is reported, as for any value not applied.
        if (request.Flip == true)
        {
            Try(context, "flip", () => sweep.HorizontalFlip());
        }

        if (request.HorizontalOffset is { } horizontal)
        {
            Try(context, "horizontalOffset", () => sweep.HorizontalOffset = RevitUnits.ToFeet(horizontal));
        }

        if (request.VerticalOffset is { } vertical)
        {
            Try(context, "verticalOffset", () => sweep.VerticalOffset = RevitUnits.ToFeet(vertical));
        }

        if (request.Angle is { } angle)
        {
            Try(context, "angle", () => sweep.Angle = angle * Math.PI / 180);
        }
    }

    private static void Try(WriteContext<CreateHostedSweepRequest> context, string name, Action set)
    {
        try
        {
            set();
        }
        catch (Exception ex) when (ex is Autodesk.Revit.Exceptions.ArgumentException or Autodesk.Revit.Exceptions.InvalidOperationException)
        {
            context.Warn(NotApplied, name + ": Revit did not take the value (" + ex.GetType().Name + ").");
        }
    }

    private HostedSweepResult ReadHosted(WriteContext<CreateHostedSweepRequest> context, Validated v, List<(Element Sweep, IReadOnlyList<HostEdge> Edges)> made)
    {
        CreateHostedSweepRequest request = context.Request;
        var pieces = new List<HostedSweepPiece>(made.Count);
        double total = 0;
        foreach ((Element element, IReadOnlyList<HostEdge> edges) in made)
        {
            var sweep = (HostedSweep)element;
            double length = RevitUnits.ToMetres(sweep.Length);
            total += length;
            pieces.Add(new HostedSweepPiece(RevitElements.ToRef(sweep), Math.Round(length, 3), [.. EdgeResults(v, edges)]));
            Compare(context, "horizontalOffset", request.HorizontalOffset, RevitUnits.ToMetres(sweep.HorizontalOffset), LengthToleranceMetres);
            Compare(context, "verticalOffset", request.VerticalOffset, RevitUnits.ToMetres(sweep.VerticalOffset), LengthToleranceMetres);
            Compare(context, "angle", request.Angle, sweep.Angle * 180 / Math.PI, AngleToleranceDegrees);
            if (request.Flip == true && !sweep.HorizontalFlipped)
            {
                context.Warn(NotApplied, "flip: Revit holds the profile not flipped.");
            }
        }

        var first = (HostedSweep)made[0].Sweep;
        return new HostedSweepResult(
            request.Kind,
            RevitElements.ToRef(v.Type),
            _text.Create(v.Type.Name, DataClass.Technical),
            ProfileName(context.Document.Document, v.Type, request.Kind),
            pieces,
            Math.Round(total, 3),
            Math.Round(RevitUnits.ToMetres(first.VerticalOffset), 4),
            Math.Round(RevitUnits.ToMetres(first.HorizontalOffset), 4),
            Math.Round(first.Angle * 180 / Math.PI, 3),
            first.HorizontalFlipped);
    }

    private HostedSweepResult ReadWall(WriteContext<CreateHostedSweepRequest> context, Validated v, Element element, WallSweepPlan plan, CreateHostedSweepRequest request)
    {
        var sweep = (WallSweep)element;
        WallSweepInfo held = sweep.GetWallSweepInfo();
        double wanted = WallDistance(v.Host, plan);
        if (Math.Abs(held.Distance - wanted) > RevitUnits.ToFeet(LengthToleranceMetres))
        {
            context.Warn(
                NotApplied,
                string.Format(
                    CultureInfo.InvariantCulture,
                    "{0}: Revit holds {1} m, {2} asked.",
                    plan.Vertical ? "distance" : "elevation",
                    Math.Round(RevitUnits.ToMetres(held.Distance), 4),
                    plan.Metres));
        }

        Compare(context, "horizontalOffset", request.HorizontalOffset, RevitUnits.ToMetres(held.WallOffset), LengthToleranceMetres);
        if (request.Flip == true && !held.IsProfileFlipped)
        {
            context.Warn(NotApplied, "flip: Revit holds the profile not flipped.");
        }

        // A reveal is a cut: it may have no solid of its own, and then it runs the height of the wall (vertical) or its length.
        double measured = LongestEdgeMetres(sweep);
        double length = Math.Round(measured > 0 ? measured : WallExtentMetres((Wall)v.Host, plan.Vertical), 3);
        return new HostedSweepResult(
            request.Kind,
            RevitElements.ToRef(v.Type),
            _text.Create(v.Type.Name, DataClass.Technical),
            ProfileName(context.Document.Document, v.Type, request.Kind),
            [new HostedSweepPiece(RevitElements.ToRef(sweep), length, [])],
            length,
            null,
            Math.Round(RevitUnits.ToMetres(held.WallOffset), 4),
            null,
            held.IsProfileFlipped);
    }

    private static void Compare(WriteContext<CreateHostedSweepRequest> context, string name, double? asked, double held, double tolerance)
    {
        if (asked is { } value && Math.Abs(value - held) > tolerance)
        {
            context.Warn(
                NotApplied,
                string.Format(CultureInfo.InvariantCulture, "{0}: {1} asked, Revit holds {2}.", name, value, Math.Round(held, 4)));
        }
    }

    private static IEnumerable<HostedSweepEdgeResult> EdgeResults(Validated v, IReadOnlyList<HostEdge> edges) =>
        edges.Select(e => new HostedSweepEdgeResult(v.Finder!.ToProject(e.Start), v.Finder.ToProject(e.End)));

    // The length of the sweep along its path: the longest edge of its solids (a sweep has no length of its own to read).
    private static double LongestEdgeMetres(Element sweep)
    {
        using var options = new Options { ComputeReferences = false, DetailLevel = ViewDetailLevel.Fine, IncludeNonVisibleObjects = false };
        double longest = 0;
        foreach (Solid solid in AnalysisSupport.GetSolids(sweep, options))
        {
            foreach (Edge edge in solid.Edges)
            {
                longest = Math.Max(longest, edge.ApproximateLength);
            }
        }

        return RevitUnits.ToMetres(longest);
    }

    private static double WallExtentMetres(Wall wall, bool vertical)
    {
        if (!vertical)
        {
            return wall.Location is LocationCurve location ? RevitUnits.ToMetres(location.Curve.Length) : 0;
        }

        return wall.get_BoundingBox(null) is { } box ? RevitUnits.ToMetres(box.Max.Z - box.Min.Z) : 0;
    }

    private ModelText? ProfileName(Document document, ElementType type, string kind)
    {
        BuiltInParameter parameter = kind switch
        {
            HostedSweepKinds.Gutter => BuiltInParameter.GUTTER_PROFILE_PARAM,
            HostedSweepKinds.Fascia => BuiltInParameter.FASCIA_PROFILE_PARAM,
            HostedSweepKinds.SlabEdge => BuiltInParameter.SLAB_EDGE_PROFILE_PARAM,
            HostedSweepKinds.Reveal => BuiltInParameter.REVEAL_PROFILE_PARAM,
            _ => BuiltInParameter.WALL_SWEEP_PROFILE_PARAM,
        };

        Parameter? profile = type.get_Parameter(parameter);
        if (profile is null)
        {
            return null;
        }

        string? name = profile.AsValueString();
        if (string.IsNullOrWhiteSpace(name) && profile.AsElementId() is { } id && id != ElementId.InvalidElementId)
        {
            name = document.GetElement(id)?.Name;
        }

        return string.IsNullOrWhiteSpace(name) ? null : _text.Create(name, DataClass.Technical);
    }

    private static Validated Validate(Document document, CreateHostedSweepRequest request)
    {
        WallSweepPlan? wallPlan = HostedSweepRules.Check(request, out IReadOnlyList<double[]> points);
        HostedSweepHost hostKind = HostedSweepRules.HostOf(request.Kind);
        Element host = ResolveHost(document, request, hostKind);
        ElementType type = ResolveType(document, request);

        if (hostKind == HostedSweepHost.Wall)
        {
            CheckWall(host, wallPlan!);
            return new Validated(request, host, type, null, [], wallPlan);
        }

        var finder = new EdgeFinder(host, request.Kind == HostedSweepKinds.SlabEdge ? EdgeRule.Horizontal : EdgeRule.NonVertical, CoordinateFrameResolver.Resolve(document, CoordinateFrames.Project));
        var chosen = new List<HostEdge>(points.Count);
        for (int i = 0; i < points.Count; i++)
        {
            HostEdge edge = finder.Find(points[i], "edges[" + i.ToString(CultureInfo.InvariantCulture) + "]");

            // Two points on the same edge name it once.
            if (!chosen.Contains(edge))
            {
                chosen.Add(edge);
            }
        }

        var ends = chosen.Select(e => (finder.ToProject(e.Start), finder.ToProject(e.End))).ToList();
        IReadOnlyList<IReadOnlyList<(int Edge, bool Reversed)>> runs = HostedSweepRules.Runs(ends, HostedSweepLimits.TieMetres * 2);
        List<IReadOnlyList<HostEdge>> ordered = [.. runs.Select(r => (IReadOnlyList<HostEdge>)[.. r.Select(e => chosen[e.Edge])])];
        return new Validated(request, host, type, finder, ordered, null);
    }

    private static Element ResolveHost(Document document, CreateHostedSweepRequest request, HostedSweepHost hostKind)
    {
        Element? host = request.HostId > 0 ? document.GetElement(new ElementId(request.HostId)) : null;
        bool fits = hostKind switch
        {
            HostedSweepHost.Roof => host is RoofBase,
            HostedSweepHost.Floor => host is Floor,
            _ => host is Wall,
        };

        if (!fits)
        {
            string noun = hostKind switch
            {
                HostedSweepHost.Roof => "roof",
                HostedSweepHost.Floor => "floor",
                _ => "wall",
            };
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'hostId' is not a " + noun + " of this document, which a " + request.Kind.Replace('_', ' ') + " needs.",
                "Get the id with query_elements, category " + (hostKind == HostedSweepHost.Roof ? "OST_Roofs" : hostKind == HostedSweepHost.Floor ? "OST_Floors" : "OST_Walls") + ".",
                ErrorDetails.Technical(("hostId", request.HostId.ToString(CultureInfo.InvariantCulture))));
        }

        return host!;
    }

    private static ElementType ResolveType(Document document, CreateHostedSweepRequest request)
    {
        ElementType? type = request.TypeId > 0 ? document.GetElement(new ElementId(request.TypeId)) as ElementType : null;
        (bool fits, string category) = request.Kind switch
        {
            HostedSweepKinds.Gutter => (type is Autodesk.Revit.DB.Architecture.GutterType, "OST_Gutter"),
            HostedSweepKinds.Fascia => (type is Autodesk.Revit.DB.Architecture.FasciaType, "OST_Fascia"),
            HostedSweepKinds.SlabEdge => (type is SlabEdgeType, "OST_EdgeSlab"),
            HostedSweepKinds.Reveal => (type?.Category?.BuiltInCategory == BuiltInCategory.OST_Reveals, "OST_Reveals"),
            _ => (type?.Category?.BuiltInCategory == BuiltInCategory.OST_Cornices, "OST_Cornices"),
        };

        return fits
            ? type!
            : throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'typeId' is not a type of a " + request.Kind.Replace('_', ' ') + " in this document.",
                "Call list_types with category '" + category + "'.",
                ErrorDetails.Technical(("typeId", request.TypeId.ToString(CultureInfo.InvariantCulture))));
    }

    private static void CheckWall(Element host, WallSweepPlan plan)
    {
        var wall = (Wall)host;
        if (!WallSweep.WallAllowsWallSweep(wall))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "This wall cannot host a sweep or a reveal (curtain walls and stacked walls cannot).",
                "Use a basic wall.");
        }

        if (plan.Vertical)
        {
            if (wall.Location is not LocationCurve { Curve: Line or Arc } location)
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "A vertical sweep needs a wall on a straight or arc line.", "Use a horizontal sweep ('elevation') on this wall.");
            }

            double length = RevitUnits.ToMetres(location.Curve.Length);
            if (plan.Metres > length)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    string.Format(CultureInfo.InvariantCulture, "'distance' is {0} m but the wall is {1} m long.", plan.Metres, Math.Round(length, 3)),
                    "Give a distance from the wall start within its length.");
            }

            return;
        }

        if (wall.get_BoundingBox(null) is { } box && plan.Metres > RevitUnits.ToMetres(box.Max.Z - box.Min.Z) + 0.001)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                string.Format(CultureInfo.InvariantCulture, "'elevation' is {0} m but the wall is {1} m high.", plan.Metres, Math.Round(RevitUnits.ToMetres(box.Max.Z - box.Min.Z), 3)),
                "Give an elevation above the wall base within its height.");
        }
    }

    private sealed record Validated(
        CreateHostedSweepRequest Request,
        Element Host,
        ElementType Type,
        EdgeFinder? Finder,
        IReadOnlyList<IReadOnlyList<HostEdge>> Runs,
        WallSweepPlan? Wall);
}
