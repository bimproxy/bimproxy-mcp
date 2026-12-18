// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Tools.Architecture;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Geometry;
using BIMproxy.Core.Privacy;
using BIMproxy.Revit.Commands.Analysis;

namespace BIMproxy.Revit.Geometry;

/// <summary>Which edges of a host a kind of sweep can follow.</summary>
internal enum EdgeRule
{
    /// <summary>Straight or arc edges that are not vertical (gutter, fascia).</summary>
    NonVertical,

    /// <summary>Straight or arc edges in a horizontal plane (slab edge).</summary>
    Horizontal,
}

/// <summary>An edge of the geometry of a host, with the reference a sweep is hosted on.</summary>
/// <param name="Edge">The Revit edge</param>
/// <param name="Curve">Its curve, in internal feet</param>
/// <param name="Start">Its first end, in internal feet</param>
/// <param name="End">Its second end, in internal feet</param>
internal sealed record HostEdge(Edge Edge, Curve Curve, XYZ Start, XYZ End);

/// <summary>
/// Finds the edge of a host (roof or floor) closest to a point: the candidates are read once from the solids of the host, in
/// internal feet, and a point is given in the project frame in metres. Nothing here depends on a name.
/// </summary>
internal sealed class EdgeFinder
{
    private const double DuplicateMetres = 0.001;

    private readonly List<HostEdge> _candidates;
    private readonly Transform _projectToInternal;
    private readonly Transform _internalToProject;

    /// <summary>Initializes a new instance and reads the candidate edges of <paramref name="host"/>.</summary>
    public EdgeFinder(Element host, EdgeRule rule, ResolvedCoordinateFrame project)
    {
        _internalToProject = project.InternalToFrame;
        _projectToInternal = project.InternalToFrame.Inverse;
        _candidates = Read(host, rule);
    }

    /// <summary>Gets the edges a sweep can follow.</summary>
    public IReadOnlyList<HostEdge> Candidates => _candidates;

    /// <summary>
    /// Returns the candidate closest to <paramref name="nearProject"/> (project metres), within 0.3 m. Refuses with the three
    /// closest edges and their ends when none is that close, or when two are at the same distance within 1 mm.
    /// </summary>
    /// <param name="nearProject">The point [x, y, z] in project metres</param>
    /// <param name="label">What the point belongs to, for the message (for example <c>edges[2]</c>)</param>
    public HostEdge Find(double[] nearProject, string label)
    {
        XYZ near = _projectToInternal.OfPoint(new XYZ(RevitUnits.ToFeet(nearProject[0]), RevitUnits.ToFeet(nearProject[1]), RevitUnits.ToFeet(nearProject[2])));
        double[] distances = [.. _candidates.Select(c => DistanceMetres(c.Curve, near))];
        EdgeChoice choice = HostedSweepRules.ChooseEdge(distances, HostedSweepLimits.NearToleranceMetres, HostedSweepLimits.TieMetres);
        if (choice.Reason is null)
        {
            return _candidates[choice.Index];
        }

        string message = choice.Reason == EdgeChoice.Ambiguous
            ? label + ".near is as close to two edges (within 1 mm): the choice would be a guess."
            : label + ".near has no usable edge of the host within 0.3 m.";
        var details = new List<(string Key, string Value)> { ("candidates", _candidates.Count.ToString(CultureInfo.InvariantCulture)) };
        for (int i = 0; i < choice.Closest.Count; i++)
        {
            HostEdge edge = _candidates[choice.Closest[i]];
            details.Add((
                "closest" + (i + 1).ToString(CultureInfo.InvariantCulture),
                string.Format(
                    CultureInfo.InvariantCulture,
                    "from {0} to {1}, {2:0.###} m from the point",
                    Format(ToProject(edge.Start)),
                    Format(ToProject(edge.End)),
                    distances[choice.Closest[i]])));
        }

        throw new BimproxyException(
            ErrorCodes.InvalidArguments,
            message,
            "Move 'near' closer to the edge (a point on it is best); the closest edges and their ends are in the details.",
            ErrorDetails.Technical(details.ToArray()));
    }

    /// <summary>Converts a point of the model (feet) to project metres, rounded for a response.</summary>
    public double[] ToProject(XYZ internalPoint)
    {
        XYZ p = _internalToProject.OfPoint(internalPoint);
        return [RevitUnits.ToRoundedMetres(p.X), RevitUnits.ToRoundedMetres(p.Y), RevitUnits.ToRoundedMetres(p.Z)];
    }

    private static string Format(double[] point) =>
        "[" + string.Join(", ", point.Select(c => c.ToString("0.###", CultureInfo.InvariantCulture))) + "]";

    private static double DistanceMetres(Curve curve, XYZ point)
    {
        IntersectionResult? projected = curve.Project(point);
        return projected is null ? double.MaxValue : RevitUnits.ToMetres(projected.Distance);
    }

    private static List<HostEdge> Read(Element host, EdgeRule rule)
    {
        // References are only computed when asked for.
        using var options = new Options { ComputeReferences = true, DetailLevel = ViewDetailLevel.Fine, IncludeNonVisibleObjects = false };
        var edges = new List<HostEdge>();
        foreach (Solid solid in AnalysisSupport.GetSolids(host, options))
        {
            foreach (Edge edge in solid.Edges)
            {
                if (edge.Reference is null || edge.AsCurve() is not { } curve || !Accepts(curve, rule))
                {
                    continue;
                }

                XYZ start = curve.GetEndPoint(0);
                XYZ end = curve.GetEndPoint(1);
                if (!edges.Any(e => Same(e, start, end)))
                {
                    edges.Add(new HostEdge(edge, curve, start, end));
                }
            }
        }

        return edges;
    }

    // The same edge seen from two solids or two faces is one candidate.
    private static bool Same(HostEdge edge, XYZ start, XYZ end)
    {
        double tolerance = RevitUnits.ToFeet(DuplicateMetres);
        return (edge.Start.DistanceTo(start) <= tolerance && edge.End.DistanceTo(end) <= tolerance)
            || (edge.Start.DistanceTo(end) <= tolerance && edge.End.DistanceTo(start) <= tolerance);
    }

    private static bool Accepts(Curve curve, EdgeRule rule)
    {
        switch (curve)
        {
            case Line line:
                double slope = Math.Abs(line.Direction.Z);
                return rule == EdgeRule.Horizontal ? slope < 1e-4 : slope < 1 - 1e-4;
            case Arc arc:
                return rule == EdgeRule.NonVertical || Math.Abs(arc.Normal.Z) > 1 - 1e-6;
            default:
                // A sweep is hosted on a planar line or arc.
                return false;
        }
    }
}
