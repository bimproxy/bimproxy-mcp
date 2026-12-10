// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Autodesk.Revit.DB;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.Compatibility;

namespace BIMproxy.Revit.Commands.Elements;

/// <summary>Moves, rotates and mirrors a set of elements together.</summary>
internal static class ElementTransformSupport
{
    /// <summary>Key of a move.</summary>
    public const string Move = "move";

    /// <summary>Key of a rotation.</summary>
    public const string Rotate = "rotate";

    /// <summary>Key of a mirror.</summary>
    public const string Mirror = "mirror";

    /// <summary>Builds the undo operations of a transform: the inverse on the first element, a marker on the others.</summary>
    public static IEnumerable<UndoOperation> UndoOperations(IReadOnlyList<Element> elements, string key, XYZ pointA, XYZ? pointB, double? angle)
    {
        string ids = string.Join(",", elements.Select(e => RevitElements.ToInt64(e.Id).ToString(CultureInfo.InvariantCulture)));
        for (int i = 0; i < elements.Count; i++)
        {
            Element element = elements[i];
            yield return i == 0
                ? new UndoOperation(
                    RevitElements.ToInt64(element.Id),
                    element.UniqueId,
                    UndoOperationKind.TransformElements,
                    ParameterKey: key,
                    StringValue: ids,
                    DoubleValue: angle,
                    PointA: [pointA.X, pointA.Y, pointA.Z],
                    PointB: pointB is null ? null : [pointB.X, pointB.Y, pointB.Z])
                : new UndoOperation(RevitElements.ToInt64(element.Id), element.UniqueId, UndoOperationKind.TransformElements);
        }
    }

    /// <summary>Vertical mirror plane through two points.</summary>
    public static Plane MirrorPlane(XYZ a, XYZ b)
    {
        XYZ along = new XYZ(b.X - a.X, b.Y - a.Y, 0).Normalize();
        XYZ normal = along.CrossProduct(XYZ.BasisZ).Normalize();

        return Plane.CreateByNormalAndOrigin(normal, new XYZ(a.X, a.Y, 0));
    }

    /// <summary>Vertical rotation axis through a point.</summary>
    public static Line VerticalAxis(XYZ center) => Line.CreateBound(new XYZ(center.X, center.Y, 0), new XYZ(center.X, center.Y, 1));

    /// <summary>Applies the inverse of a recorded transform.</summary>
    public static void Undo(Document document, UndoOperation operation)
    {
        if (operation.PointA is not { Length: 3 } a || string.IsNullOrEmpty(operation.StringValue))
        {
            return;
        }

        List<ElementId> ids = operation.StringValue!
            .Split(',')
            .Select(text => long.Parse(text, CultureInfo.InvariantCulture))
            .Select(id => new ElementId(id))
            .Where(id => document.GetElement(id) is not null)
            .ToList();
        if (ids.Count == 0)
        {
            return;
        }

        var pointA = new XYZ(a[0], a[1], a[2]);

        switch (operation.ParameterKey)
        {
            case Move:
                ElementTransformUtils.MoveElements(document, ids, pointA);
                break;
            case Rotate when operation.DoubleValue is { } angle:
                ElementTransformUtils.RotateElements(document, ids, VerticalAxis(pointA), angle);
                break;
            case Mirror when operation.PointB is { Length: 3 } b:
                _ = ElementTransformUtils.MirrorElements(document, ids, MirrorPlane(pointA, new XYZ(b[0], b[1], b[2])), false);
                break;
            default:
                throw new InvalidOperationException("Unknown element transform in the undo record.");
        }
    }
}
