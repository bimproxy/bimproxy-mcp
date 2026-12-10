// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Model;
using BIMproxy.Core.Geometry.References;
using BIMproxy.Core.Privacy;

namespace BIMproxy.Revit.Geometry;

/// <summary>
/// Turns the geometric references of a write request into coordinates, once, before <c>Plan</c> (ADR 0033). The model is read
/// only when the request holds a reference, and the grids only once whatever the number of references.
/// </summary>
internal static class PointReferenceResolver
{
    // The resolved list of each call, read when the response is built (the handlers are singletons and hold no call state).
    private static readonly ConditionalWeakTable<object, IReadOnlyList<ResolvedReference>> Calls = new();

    /// <summary>Resolves the references of a request.</summary>
    /// <typeparam name="TRequest">Request type.</typeparam>
    /// <param name="request">The request, after the alias rehydration.</param>
    /// <param name="typeInfo">Metadata of the request.</param>
    /// <param name="document">The host document.</param>
    /// <param name="egress">Egress filter of the project (alias table).</param>
    /// <param name="call">The object that identifies the call, to find the list again with <see cref="ResolvedOf"/>.</param>
    /// <returns>The request with coordinates only.</returns>
    public static TRequest Resolve<TRequest>(TRequest request, JsonTypeInfo<TRequest> typeInfo, Document document, EgressFilter egress, object call)
    {
        DocumentReferenceSource? source = null;
        PointReferenceSolver? solver = null;
        TRequest result = PointReferenceWalker.Resolve(
            request,
            typeInfo,
            reference =>
            {
                source ??= new DocumentReferenceSource(document);
                solver ??= new PointReferenceSolver(source, name => AliasRehydrator.RehydrateText(name, egress), LevelOf(request));
                return solver.Resolve(reference);
            },
            out IReadOnlyList<ResolvedReference>? resolved);
        if (resolved is not null)
        {
            Calls.Remove(call);
            Calls.Add(call, resolved);
        }

        return result;
    }

    /// <summary>Gets the references resolved for a call.</summary>
    /// <param name="call">The object given to <see cref="Resolve{TRequest}"/>.</param>
    /// <returns>The list for the response, or null when the call had no reference.</returns>
    public static IReadOnlyList<ResolvedReference>? ResolvedOf(object call) =>
        Calls.TryGetValue(call, out IReadOnlyList<ResolvedReference>? list) ? list : null;

    private static long? LevelOf<TRequest>(TRequest request)
    {
        foreach (string name in new[] { "BaseLevelId", "LevelId" })
        {
            if (typeof(TRequest).GetProperty(name)?.GetValue(request) is long id)
            {
                return id;
            }
        }

        return null;
    }

    /// <summary>The model seen by the solver, in project metres; each part is read once.</summary>
    private sealed class DocumentReferenceSource : IReferenceSource
    {
        private readonly Document _document;
        private readonly Lazy<Transform> _toProject;
        private IReadOnlyList<GridEntry>? _grids;

        public DocumentReferenceSource(Document document)
        {
            _document = document;
            _toProject = new Lazy<Transform>(() => CoordinateFrameResolver.Resolve(document, CoordinateFrames.Project).InternalToFrame);
        }

        public IReadOnlyList<GridEntry> Grids()
        {
            if (_grids is not null)
            {
                return _grids;
            }

            using var collector = new FilteredElementCollector(_document);
            var grids = new List<GridEntry>();
            foreach (Grid grid in collector.OfClass(typeof(Grid)).Cast<Grid>().OrderBy(g => g.Name, StringComparer.Ordinal))
            {
                // A grid of a multi-segment grid is straight on its own but is not one line: refused like an arc.
                bool curved = grid.IsCurved
                    || grid.Curve is not Line
                    || MultiSegmentGrid.GetMultiSegementGridId(grid) != ElementId.InvalidElementId;
                grids.Add(new GridEntry(grid.Name, curved, curved ? null : ToPlanLine((Line)grid.Curve)));
            }

            _grids = grids;
            return grids;
        }

        public WallLookup GetWall(long elementId, out PlanLine line)
        {
            line = default;
            if (elementId <= 0 || _document.GetElement(new ElementId(elementId)) is not { } element)
            {
                return WallLookup.NotFound;
            }

            if (element is not Wall wall)
            {
                return WallLookup.NotAWall;
            }

            if (wall.Location is not LocationCurve { Curve: Line straight })
            {
                return WallLookup.NotStraight;
            }

            line = ToPlanLine(straight);
            return WallLookup.Ok;
        }

        public IReadOnlyList<PlanXY> WallEnds(long? levelId)
        {
            using var collector = new FilteredElementCollector(_document);
            var ends = new List<PlanXY>();
            foreach (Wall wall in collector.OfClass(typeof(Wall)).Cast<Wall>())
            {
                if (levelId is { } level && wall.LevelId != new ElementId(level))
                {
                    continue;
                }

                if (wall.Location is LocationCurve { Curve: Line straight })
                {
                    PlanLine line = ToPlanLine(straight);
                    ends.Add(new PlanXY(line.X1, line.Y1));
                    ends.Add(new PlanXY(line.X2, line.Y2));
                }
            }

            return ends;
        }

        // Exact: the two ends go through the same transform as every point written by the tools, and nothing is rounded.
        private PlanLine ToPlanLine(Line line)
        {
            XYZ a = _toProject.Value.OfPoint(line.GetEndPoint(0));
            XYZ b = _toProject.Value.OfPoint(line.GetEndPoint(1));
            return new PlanLine(
                UnitUtils.ConvertFromInternalUnits(a.X, UnitTypeId.Meters),
                UnitUtils.ConvertFromInternalUnits(a.Y, UnitTypeId.Meters),
                UnitUtils.ConvertFromInternalUnits(b.X, UnitTypeId.Meters),
                UnitUtils.ConvertFromInternalUnits(b.Y, UnitTypeId.Meters));
        }
    }
}
