// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Tools.Elements;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Privacy;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Elements;

/// <summary>Align of a face of elements on a face, a reference plane or a level, with an optional lock.</summary>
internal static class AlignFaceSupport
{
    private const double ToleranceFeet = 1e-6;

    /// <summary>Face names of <c>alignFace</c> and <c>alignToFace</c>.</summary>
    internal static readonly string[] Faces = ["exterior", "interior", "top", "bottom"];

    /// <summary>What the operation was asked to do.</summary>
    internal sealed record Plan(View View, Element Target, string? TargetFace, string Face, bool Lock);

    /// <summary>Checks the arguments of the operation.</summary>
    internal static Plan Prepare(Document document, long? viewId, long? targetId, string? targetFace, string? face, bool? lockAlignment, IReadOnlyList<Element> elements)
    {
        View view = (viewId is { } id && id > 0 ? document.GetElement(new ElementId(id)) : null) as View
            ?? throw new BimproxyException(ErrorCodes.InvalidArguments, "'targetViewId' is required for align_face: the view where the faces are seen.", "Pass a plan view for walls, a section or elevation for floors and roofs (list_views).");
        if (view.IsTemplate || view.ViewType is ViewType.Schedule or ViewType.DrawingSheet)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'targetViewId' must be a view that shows model geometry.", "Pass a plan, section, elevation or 3D view.");
        }

        if (face is null || !Faces.Contains(face))
        {
            throw FaceNameError("alignFace");
        }

        if (targetFace is not null && !Faces.Contains(targetFace))
        {
            throw FaceNameError("alignToFace");
        }

        Element target = (targetId is { } t && t > 0 ? document.GetElement(new ElementId(t)) : null)
            ?? throw new BimproxyException(ErrorCodes.InvalidArguments, "'alignToId' is required for align_face.", "Pass a reference plane, a level, or a wall, floor, roof or ceiling.");
        if (elements.Any(e => e.Id == target.Id))
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "Keep the target of the alignment out of 'ids'.", "Pass the element to move in 'ids' and the target in 'alignToId'.");
        }

        if (target is not (ReferencePlane or Level) && targetFace is null)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'alignToFace' is required when the target is a model element.", "Pass exterior, interior, top or bottom.");
        }

        foreach (Element element in elements)
        {
            if (element is not HostObject)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "align_face works on walls, floors, roofs and ceilings.",
                    "Use operation 'align' for other elements.",
                    ErrorDetails.Technical(("id", RevitElements.ToInt64(element.Id).ToString(CultureInfo.InvariantCulture))));
            }
        }

        return new Plan(view, target, targetFace, face, lockAlignment ?? true);
    }

    /// <summary>Moves each element so its face lies on the target, then locks the alignment.</summary>
    internal static List<Element> Apply(WriteContext<ModifyElementsRequest> context, Plan plan, IReadOnlyList<Element> elements)
    {
        Document document = context.Document.Document;
        var changed = new List<Element>();
        foreach (Element element in elements)
        {
            (Reference targetRef, XYZ origin, XYZ normal) = Target(plan);
            (Reference faceRef, PlanarFace face) = ElementFace(element, plan.Face);
            if (Math.Abs(face.FaceNormal.DotProduct(normal)) < 1 - 1e-6)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "The two faces are not parallel.",
                    "Align faces that face the same direction, or an element face on a reference plane parallel to it.",
                    ErrorDetails.Technical(("id", RevitElements.ToInt64(element.Id).ToString(CultureInfo.InvariantCulture))));
            }

            double distance = (origin - face.Origin).DotProduct(normal);
            XYZ shift = XYZ.Zero;
            if (Math.Abs(distance) > ToleranceFeet)
            {
                shift = normal.Multiply(distance);
                ElementTransformUtils.MoveElement(document, element.Id, shift);
                document.Regenerate();
                (faceRef, _) = ElementFace(element, plan.Face);
                (targetRef, _, _) = Target(plan);
            }

            long dimensionId = -1;
            if (plan.Lock)
            {
                dimensionId = RevitElements.ToInt64(document.Create.NewAlignment(plan.View, targetRef, faceRef).Id);
            }

            context.RecordUndoOperation(new UndoOperation(
                RevitElements.ToInt64(element.Id),
                element.UniqueId,
                UndoOperationKind.RestoreAlignment,
                ElementIdValue: dimensionId,
                PointA: [-shift.X, -shift.Y, -shift.Z]));

            changed.Add(element);
        }

        return changed;
    }

    /// <summary>Deletes the alignment the call made, then moves the element back.</summary>
    internal static void Undo(Document document, Element element, UndoOperation operation)
    {
        if (operation.ElementIdValue is { } dimensionId && dimensionId > 0 && document.GetElement(new ElementId(dimensionId)) is not null)
        {
            _ = document.Delete(new ElementId(dimensionId));
        }

        if (operation.PointA is { Length: 3 } v && (Math.Abs(v[0]) > 0 || Math.Abs(v[1]) > 0 || Math.Abs(v[2]) > 0))
        {
            ElementTransformUtils.MoveElement(document, element.Id, new XYZ(v[0], v[1], v[2]));
        }
    }

    private static BimproxyException FaceNameError(string name) => new(
        ErrorCodes.InvalidArguments,
        string.Format(CultureInfo.InvariantCulture, "'{0}' must be exterior, interior, top or bottom.", name),
        "Walls have exterior and interior faces; floors, roofs and ceilings top and bottom.");

    private static (Reference Reference, XYZ Origin, XYZ Normal) Target(Plan plan)
    {
        switch (plan.Target)
        {
            case ReferencePlane plane:
                Plane geometry = plane.GetPlane();
                return (plane.GetReference(), geometry.Origin, geometry.Normal);
            case Level level:
                return (level.GetPlaneReference(), new XYZ(0, 0, level.Elevation), XYZ.BasisZ);
            default:
                (Reference reference, PlanarFace face) = ElementFace(plan.Target, plan.TargetFace!);
                return (reference, face.Origin, face.FaceNormal);
        }
    }

    private static (Reference Reference, PlanarFace Face) ElementFace(Element element, string name)
    {
        if (element is not HostObject host)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "The element has no wall, floor, roof or ceiling faces.", "Pass a wall, floor, roof or ceiling.");
        }

        IList<Reference> references = name switch
        {
            "exterior" => HostObjectUtils.GetSideFaces(host, ShellLayerType.Exterior),
            "interior" => HostObjectUtils.GetSideFaces(host, ShellLayerType.Interior),
            "top" => HostObjectUtils.GetTopFaces(host),
            _ => HostObjectUtils.GetBottomFaces(host),
        };

        if (references.Count == 1 && element.GetGeometryObjectFromReference(references[0]) is PlanarFace face)
        {
            return (references[0], face);
        }

        throw new BimproxyException(
            ErrorCodes.InvalidArguments,
            "The element has no single flat face there.",
            "Pick an element with a flat face, for example a straight wall or a flat floor.",
            ErrorDetails.Technical(("id", RevitElements.ToInt64(element.Id).ToString(CultureInfo.InvariantCulture)), ("face", name)));
    }
}
