// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Responses;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Privacy;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.Commands.Analysis;
using BIMproxy.Revit.Compatibility;

namespace BIMproxy.Revit.Commands.Elements;

/// <summary>
/// Cuts of one element by others (<c>modify_elements</c> operations <c>cut</c> and <c>uncut</c>): a solid-solid cut, the cut of a void
/// family instance, or the excavation of a toposolid by a floor or a foundation. Undo is <see cref="UndoOperationKind.CutGeometry"/>.
/// </summary>
internal static class ElementCutSupport
{
    /// <summary>Inverse action: remove the solid-solid cut.</summary>
    public const int RemoveSolidCut = 0;

    /// <summary>Inverse action: add the solid-solid cut again.</summary>
    public const int AddSolidCut = 1;

    /// <summary>Inverse action: remove the cut by a void instance.</summary>
    public const int RemoveVoidCut = 2;

    /// <summary>Inverse action: cut by the void instance again.</summary>
    public const int AddVoidCut = 3;

    /// <summary>Inverse action: remove the excavation of a toposolid.</summary>
    public const int RemoveExcavation = 4;

    /// <summary>Inverse action: excavate the toposolid again.</summary>
    public const int Excavate = 5;

    private const int MaxNamedRefusals = 10;
    private const double VolumeEpsilonCubicFeet = 1e-6;

    /// <summary>The API that cuts a pair.</summary>
    internal enum Method
    {
        /// <summary><c>SolidSolidCutUtils</c>.</summary>
        Solid,

        /// <summary><c>InstanceVoidCutUtils</c>.</summary>
        Void,

        /// <summary><c>Toposolid.ExcavateBy</c> (Revit 2025 and later).</summary>
        Excavation,
    }

    /// <summary>One pair to change: the element cut, its cutter and the API.</summary>
    internal sealed record Pair(Element Cut, Element Cutter, Method Method);

    /// <summary>
    /// Checks every pair (first id cut by each other id) with the <c>Can...</c> member of the API that applies and returns the pairs
    /// to change. A pair Revit refuses is named by its two ids and a reason code; a pair already in the wanted state is left out.
    /// </summary>
    public static IReadOnlyList<Pair> Plan(IReadOnlyList<Element> elements, bool cut)
    {
        Element target = elements[0];
        var pairs = new List<Pair>();
        var refused = new List<string>();
        foreach (Element cutter in elements.Skip(1))
        {
            string? reason = Classify(target, cutter, cut, out Method method, out bool inWantedState);
            if (reason is not null)
            {
                refused.Add(Id(target) + " by " + Id(cutter) + " (" + reason + ")");
            }
            else if (!inWantedState)
            {
                pairs.Add(new Pair(target, cutter, method));
            }
        }

        if (refused.Count > 0)
        {
            string named = string.Join(", ", refused.Take(MaxNamedRefusals)) + (refused.Count > MaxNamedRefusals ? ", ..." : string.Empty);
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                string.Format(CultureInfo.InvariantCulture, "Revit refuses to {0} {1} pair(s): {2}.", cut ? "cut" : "uncut", refused.Count, named),
                "Nothing was changed. Pass first the element to cut, then only elements that can cut it: solids and void families (generic models, structural elements), "
                + "or a floor or a foundation for a toposolid. Reasons: not_appropriate, opposite_cut_exists, cannot_be_cut_with_void, cannot_excavate.",
                ErrorDetails.Technical(("pairs", string.Join(";", refused))));
        }

        if (pairs.Count == 0)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                cut ? "The first element is already cut by all the others, so there is nothing to change." : "The first element is not cut by any of the others, so there is nothing to change.",
                "Pass first the element to " + (cut ? "cut" : "uncut") + ", then the elements that " + (cut ? "should cut" : "cut") + " it.");
        }

        return pairs;
    }

    /// <summary>Gets the volume of an element from its solids, in cubic feet.</summary>
    public static double Volume(Element element)
    {
        using Options options = AnalysisSupport.CreateOptions();
        return AnalysisSupport.GetSolids(element, options).Sum(static s => s.Volume);
    }

    /// <summary>Gets whether a volume dropped by more than the numeric noise.</summary>
    public static bool Dropped(double before, double after) => after < before - VolumeEpsilonCubicFeet;

    /// <summary>Cuts a pair and returns the inverse action.</summary>
    public static int Add(Document document, Pair pair)
    {
        switch (pair.Method)
        {
            case Method.Void:
                InstanceVoidCutUtils.AddInstanceVoidCut(document, pair.Cut, pair.Cutter);
                return RemoveVoidCut;
            case Method.Excavation:
                ToposolidCompatibility.ExcavateBy((Toposolid)pair.Cut, pair.Cutter.Id);
                return RemoveExcavation;
            default:
                SolidSolidCutUtils.AddCutBetweenSolids(document, pair.Cut, pair.Cutter);
                return RemoveSolidCut;
        }
    }

    /// <summary>Removes the cut of a pair and returns the inverse action.</summary>
    public static int Remove(Document document, Pair pair)
    {
        switch (pair.Method)
        {
            case Method.Void:
                InstanceVoidCutUtils.RemoveInstanceVoidCut(document, pair.Cut, pair.Cutter);
                return AddVoidCut;
            case Method.Excavation:
                ToposolidCompatibility.RemoveExcavationBy((Toposolid)pair.Cut, pair.Cutter.Id);
                return Excavate;
            default:
                SolidSolidCutUtils.RemoveCutBetweenSolids(document, pair.Cut, pair.Cutter);
                return AddSolidCut;
        }
    }

    /// <summary>Builds the undo operations of one changed pair: the inverse on the element cut.</summary>
    public static IEnumerable<UndoOperation> UndoOperations(Pair pair, int inverseAction)
    {
        yield return new UndoOperation(
            RevitElements.ToInt64(pair.Cut.Id),
            pair.Cut.UniqueId,
            UndoOperationKind.CutGeometry,
            ValueKind: UndoValueKind.WholeNumber,
            IntValue: inverseAction,
            ElementIdValue: RevitElements.ToInt64(pair.Cutter.Id));
        yield return new UndoOperation(RevitElements.ToInt64(pair.Cutter.Id), pair.Cutter.UniqueId, UndoOperationKind.CutGeometry);
    }

    /// <summary>Applies the inverse of a recorded cut change.</summary>
    public static void Undo(Document document, Element cut, Element cutter, int action)
    {
        switch (action)
        {
            case RemoveSolidCut:
                if (SolidSolidCutUtils.CutExistsBetweenElements(cut, cutter, out _))
                {
                    SolidSolidCutUtils.RemoveCutBetweenSolids(document, cut, cutter);
                }

                break;
            case AddSolidCut:
                if (!SolidSolidCutUtils.CutExistsBetweenElements(cut, cutter, out _))
                {
                    SolidSolidCutUtils.AddCutBetweenSolids(document, cut, cutter);
                }

                break;
            case RemoveVoidCut:
                if (InstanceVoidCutUtils.InstanceVoidCutExists(cut, cutter))
                {
                    InstanceVoidCutUtils.RemoveInstanceVoidCut(document, cut, cutter);
                }

                break;
            case AddVoidCut:
                if (!InstanceVoidCutUtils.InstanceVoidCutExists(cut, cutter))
                {
                    InstanceVoidCutUtils.AddInstanceVoidCut(document, cut, cutter);
                }

                break;
            case RemoveExcavation:
                if (cut is Toposolid removed)
                {
                    ToposolidCompatibility.RemoveExcavationBy(removed, cutter.Id);
                }

                break;
            case Excavate:
                if (cut is Toposolid excavated)
                {
                    ToposolidCompatibility.ExcavateBy(excavated, cutter.Id);
                }

                break;
        }
    }

    // Returns the refusal code of the pair, or null. 'inWantedState' is true when there is nothing to do for the pair.
    private static string? Classify(Element target, Element cutter, bool cut, out Method method, out bool inWantedState)
    {
        inWantedState = false;
        if (target is Toposolid toposolid)
        {
            method = Method.Excavation;
            if (!ToposolidCompatibility.CanBeExcavatedBy(toposolid, cutter.Id))
            {
                return "cannot_excavate";
            }

            // Revit does not say whether a toposolid is excavated by an element: the volume decides, after the call.
            return null;
        }

        if (cutter is FamilyInstance && InstanceVoidCutUtils.IsVoidInstanceCuttingElement(cutter))
        {
            method = Method.Void;
            if (!InstanceVoidCutUtils.CanBeCutWithVoid(target))
            {
                return "cannot_be_cut_with_void";
            }

            inWantedState = InstanceVoidCutUtils.InstanceVoidCutExists(target, cutter) == !cut;
            return null;
        }

        method = Method.Solid;
        if (cut)
        {
            if (SolidSolidCutUtils.CanElementCutElement(cutter, target, out CutFailureReason reason))
            {
                return null;
            }

            switch (reason)
            {
                case CutFailureReason.CutAlreadyExists:
                    inWantedState = true;
                    return null;
                case CutFailureReason.OppositeCutExists:
                    return "opposite_cut_exists";
                default:
                    return "not_appropriate";
            }
        }

        bool exists = SolidSolidCutUtils.CutExistsBetweenElements(target, cutter, out bool targetCutsCutter);
        inWantedState = !exists || targetCutsCutter;
        return null;
    }

    private static string Id(Element element) => RevitElements.ToInt64(element.Id).ToString(CultureInfo.InvariantCulture);
}
