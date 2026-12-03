// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using Autodesk.Revit.DB;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.Compatibility;

namespace BIMproxy.Revit.Commands.Elements;

/// <summary>
/// Undo of joins between two elements (UndoOperationKind.JoinGeometry): the join, unjoin and switch of
/// <c>modify_elements</c> each record the inverse action for the pair.
/// </summary>
internal static class ElementJoinSupport
{
    /// <summary>Inverse action: join the pair.</summary>
    public const int Join = 0;

    /// <summary>Inverse action: unjoin the pair.</summary>
    public const int Unjoin = 1;

    /// <summary>Inverse action: switch the join order of the pair.</summary>
    public const int Switch = 2;

    /// <summary>Inverse action: join the pair so that the first element cuts the second.</summary>
    public const int JoinFirstCuts = 3;

    /// <summary>Inverse action: join the pair so that the first element is cut by the second.</summary>
    public const int JoinFirstIsCut = 4;

    /// <summary>Builds the undo operations of one changed pair: the inverse on the first element, a marker on the other.</summary>
    /// <param name="first">First element of the pair.</param>
    /// <param name="other">Other element of the pair.</param>
    /// <param name="inverseAction">Inverse action (see the constants).</param>
    public static IEnumerable<UndoOperation> UndoOperations(Element first, Element other, int inverseAction)
    {
        yield return new UndoOperation(
            RevitElements.ToInt64(first.Id),
            first.UniqueId,
            UndoOperationKind.JoinGeometry,
            ValueKind: UndoValueKind.WholeNumber,
            IntValue: inverseAction,
            ElementIdValue: RevitElements.ToInt64(other.Id));
        yield return new UndoOperation(RevitElements.ToInt64(other.Id), other.UniqueId, UndoOperationKind.JoinGeometry);
    }

    /// <summary>Applies the inverse of a recorded join change.</summary>
    /// <param name="document">Document.</param>
    /// <param name="first">First element of the pair.</param>
    /// <param name="other">Other element of the pair.</param>
    /// <param name="action">Inverse action (see the constants).</param>
    public static void Undo(Document document, Element first, Element other, int action)
    {
        // JoinGeometryUtils.AreElementsJoined, JoinGeometry, UnjoinGeometry, SwitchJoinOrder, IsCuttingElementInJoin: since Revit 2014.
        bool joined = JoinGeometryUtils.AreElementsJoined(document, first, other);
        switch (action)
        {
            case Unjoin:
                if (joined)
                {
                    JoinGeometryUtils.UnjoinGeometry(document, first, other);
                }

                break;
            case Switch:
                if (joined)
                {
                    JoinGeometryUtils.SwitchJoinOrder(document, first, other);
                }

                break;
            case Join:
            case JoinFirstCuts:
            case JoinFirstIsCut:
                if (!joined)
                {
                    JoinGeometryUtils.JoinGeometry(document, first, other);
                }

                if (action != Join && JoinGeometryUtils.IsCuttingElementInJoin(document, first, other) != (action == JoinFirstCuts))
                {
                    JoinGeometryUtils.SwitchJoinOrder(document, first, other);
                }

                break;
        }
    }
}
