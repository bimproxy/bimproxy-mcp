// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Tools.Families;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Layers;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.Geometry;

namespace BIMproxy.Revit.Commands.Families;

/// <summary>Reads and edits the vertical regions of a wall type: split, merge and assign to a layer.</summary>
internal static class TypeRegionSupport
{
    // Grid coordinates are internal feet: a line this close to a region edge would not split it.
    private const double EdgeTolerance = 1e-6;

    /// <summary>Gets a value indicating whether the structure has regions beyond one per layer.</summary>
    public static bool HasRegions(CompoundStructure structure) => !structure.IsVerticallyHomogeneous();

    /// <summary>Reads the regions of a vertically compound structure.</summary>
    public static List<TypeRegion> ReadRegions(CompoundStructure structure)
    {
        var regions = new List<TypeRegion>();
        foreach (int id in structure.GetRegionIds().OrderBy(i => i))
        {
            BoundingBoxUV envelope = structure.GetRegionEnvelope(id);
            regions.Add(new TypeRegion(
                id,
                structure.GetLayerAssociatedToRegion(id),
                RevitUnits.ToRoundedMetres(envelope.Min.U),
                RevitUnits.ToRoundedMetres(envelope.Max.U),
                RevitUnits.ToRoundedMetres(envelope.Min.V),
                RevitUnits.ToRoundedMetres(envelope.Max.V),
                structure.IsRectangularRegion(id)));
        }

        return regions;
    }

    /// <summary>Reads the boundaries between the regions.</summary>
    public static List<TypeSegment> ReadSegments(CompoundStructure structure)
    {
        var segments = new List<TypeSegment>();
        foreach (int id in structure.GetSegmentIds().OrderBy(i => i))
        {
            segments.Add(new TypeSegment(
                id,
                structure.GetSegmentOrientation(id) == RectangularGridSegmentOrientation.Horizontal ? "horizontal" : "vertical",
                RevitUnits.ToRoundedMetres(structure.GetSegmentCoordinate(id)),
                structure.GetAdjacentRegions(id).OrderBy(i => i).ToList()));
        }

        return segments;
    }

    /// <summary>Applies the edits to <paramref name="structure"/> and returns the inverse steps, in the order of the edits.</summary>
    public static List<RegionStep> Apply(CompoundStructure structure, IReadOnlyList<RegionOp> ops)
    {
        if (!structure.CanSplitAndMergeRegionsBeUsed())
        {
            throw Invalid("Revit cannot split or merge the regions of this type.", "A type with a variable thickness layer keeps its regions: unset the variable layer in Revit (Edit Assembly) first.");
        }

        var steps = new List<RegionStep>();
        foreach (RegionOp op in ops)
        {
            switch (op.Action)
            {
                case "split":
                    steps.Add(Split(structure, op));
                    break;
                case "merge":
                    steps.Add(Merge(structure, op));
                    break;
                default:
                    steps.Add(Assign(structure, op));
                    break;
            }
        }

        return steps;
    }

    /// <summary>Applies the inverse steps of an earlier edit, last first.</summary>
    public static void Restore(CompoundStructure structure, IReadOnlyList<RegionStep> steps)
    {
        for (int i = steps.Count - 1; i >= 0; i--)
        {
            RegionStep step = steps[i];
            RectangularGridSegmentOrientation orientation = Orientation(step.Horizontal);
            switch (step.Kind)
            {
                case RegionSet.Unsplit:
                    {
                        int first = Find(structure, step.AU, step.AV);
                        int second = Find(structure, step.BU, step.BV);
                        int segment = structure.GetSegmentIds().FirstOrDefault(id =>
                            structure.GetSegmentOrientation(id) == orientation
                            && structure.GetAdjacentRegions(id) is { } adjacent
                            && adjacent.Contains(first)
                            && adjacent.Contains(second));
                        if (first < 0 || second < 0 || structure.MergeRegionsAdjacentToSegment(segment, step.LayerA) < 0)
                        {
                            throw new BimproxyException(ErrorCodes.UndoConflict, "The regions the edit changed are not there any more.", UndoConflictEvaluator.CtrlZHint);
                        }

                        break;
                    }

                case RegionSet.Resplit:
                    {
                        _ = structure.SplitRegion(new UV(step.LineU, step.LineV), orientation);
                        structure.AssociateRegionWithLayer(Find(structure, step.AU, step.AV), step.LayerA);
                        structure.AssociateRegionWithLayer(Find(structure, step.BU, step.BV), step.LayerB);
                        break;
                    }

                default:
                    structure.AssociateRegionWithLayer(Find(structure, step.AU, step.AV), step.LayerA);
                    break;
            }
        }
    }

    private static RegionStep Split(CompoundStructure structure, RegionOp op)
    {
        int region = op.RegionId ?? OfLayer(structure, op.Layer!.Value, op.Horizontal, op.At);
        RequireRectangular(structure, region);
        BoundingBoxUV envelope = structure.GetRegionEnvelope(region);
        double low = op.Horizontal ? envelope.Min.V : envelope.Min.U;
        double high = op.Horizontal ? envelope.Max.V : envelope.Max.U;
        if (op.At <= low + EdgeTolerance || op.At >= high - EdgeTolerance)
        {
            throw Invalid(
                "The split line is not inside the region " + region.ToString(CultureInfo.InvariantCulture) + ".",
                "'at' must lie between the edges of the region as list_types 'regions' gives them.");
        }

        UV centre = Centre(envelope);
        RectangularGridSegmentOrientation orientation = Orientation(op.Horizontal);
        int layer = structure.GetLayerAssociatedToRegion(region);
        int created = structure.SplitRegion(op.Horizontal ? new UV(centre.U, op.At) : new UV(op.At, centre.V), orientation, out int segment);
        if (structure.GetSegmentOrientation(segment) != orientation)
        {
            throw Invalid("Revit split the region along the other direction.", "Report this: the split direction is not what Revit did.");
        }

        UV first = Centre(structure.GetRegionEnvelope(region));
        UV second = Centre(structure.GetRegionEnvelope(created));
        return new RegionStep(RegionSet.Unsplit, op.Horizontal, layer, layer, 0, 0, first.U, first.V, second.U, second.V);
    }

    private static RegionStep Merge(CompoundStructure structure, RegionOp op)
    {
        int segment = op.SegmentId!.Value;
        int layer = RequireLayer(structure, op.Layer!.Value);
        if (!structure.IsValidSegmentId(segment) || structure.GetAdjacentRegions(segment) is not { Count: 2 } adjacent)
        {
            throw Invalid("The segment " + segment.ToString(CultureInfo.InvariantCulture) + " does not lie between two regions.", "Use a segment id of list_types 'segments' with two regions.");
        }

        int firstRegion = adjacent[0];
        int secondRegion = adjacent[1];
        RequireRectangular(structure, firstRegion);
        RequireRectangular(structure, secondRegion);
        bool horizontal = structure.GetSegmentOrientation(segment) == RectangularGridSegmentOrientation.Horizontal;
        double coordinate = structure.GetSegmentCoordinate(segment);
        int firstLayer = structure.GetLayerAssociatedToRegion(firstRegion);
        int secondLayer = structure.GetLayerAssociatedToRegion(secondRegion);
        UV first = Centre(structure.GetRegionEnvelope(firstRegion));
        UV second = Centre(structure.GetRegionEnvelope(secondRegion));
        if (structure.MergeRegionsAdjacentToSegment(segment, layer) < 0)
        {
            throw Invalid("Revit refused the merge: the result would not be a valid region.", "Merge two regions that together form a rectangle.");
        }

        return new RegionStep(
            RegionSet.Resplit,
            horizontal,
            firstLayer,
            secondLayer,
            horizontal ? first.U : coordinate,
            horizontal ? coordinate : first.V,
            first.U,
            first.V,
            second.U,
            second.V);
    }

    private static RegionStep Assign(CompoundStructure structure, RegionOp op)
    {
        int region = op.RegionId!.Value;
        int layer = RequireLayer(structure, op.Layer!.Value);
        RequireRectangular(structure, region);
        int previous = structure.GetLayerAssociatedToRegion(region);
        UV centre = Centre(structure.GetRegionEnvelope(region));
        structure.AssociateRegionWithLayer(region, layer);
        return new RegionStep(RegionSet.Reassign, false, previous, previous, 0, 0, centre.U, centre.V, 0, 0);
    }

    private static int OfLayer(CompoundStructure structure, int layer, bool horizontal, double at)
    {
        RequireLayer(structure, layer);
        List<int> holding = structure.GetRegionsAssociatedToLayer(layer)
            .Where(id =>
            {
                BoundingBoxUV envelope = structure.GetRegionEnvelope(id);
                return at > (horizontal ? envelope.Min.V : envelope.Min.U) && at < (horizontal ? envelope.Max.V : envelope.Max.U);
            })
            .ToList();
        if (holding.Count != 1)
        {
            throw Invalid(
                holding.Count == 0
                    ? "No region of layer " + layer.ToString(CultureInfo.InvariantCulture) + " holds that line."
                    : "Several regions of layer " + layer.ToString(CultureInfo.InvariantCulture) + " hold that line.",
                "Give 'regionId' from list_types 'regions', and 'at' inside it.");
        }

        return holding[0];
    }

    private static int Find(CompoundStructure structure, double u, double v) =>
        structure.FindEnclosingRegionAndSegments(new UV(u, v), RectangularGridSegmentOrientation.Horizontal, out _, out _);

    private static UV Centre(BoundingBoxUV envelope) => new((envelope.Min.U + envelope.Max.U) / 2, (envelope.Min.V + envelope.Max.V) / 2);

    private static RectangularGridSegmentOrientation Orientation(bool horizontal) =>
        horizontal ? RectangularGridSegmentOrientation.Horizontal : RectangularGridSegmentOrientation.Vertical;

    private static int RequireLayer(CompoundStructure structure, int layer)
    {
        if (layer >= structure.LayerCount)
        {
            throw Invalid(
                "Layer " + layer.ToString(CultureInfo.InvariantCulture) + " is out of range (0 to " + (structure.LayerCount - 1).ToString(CultureInfo.InvariantCulture) + ").",
                "Count layers from 0 at the exterior.");
        }

        return layer;
    }

    private static void RequireRectangular(CompoundStructure structure, int region)
    {
        if (!structure.IsValidRegionId(region))
        {
            throw Invalid("The region " + region.ToString(CultureInfo.InvariantCulture) + " does not exist in this type.", "Use a region id of list_types 'regions'; ids change after a split or a merge.");
        }

        if (!structure.IsRectangularRegion(region))
        {
            throw Invalid("The region " + region.ToString(CultureInfo.InvariantCulture) + " is not rectangular.", "Edit it in Revit (Edit Assembly).");
        }
    }

    private static BimproxyException Invalid(string message, string hint) => new(ErrorCodes.InvalidArguments, message, hint);
}
