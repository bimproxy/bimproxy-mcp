// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Elements;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Privacy;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.Commands.Walls;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Geometry;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Elements;

/// <summary>
/// <c>modify_elements</c> (core, Write): moves, copies, rotates, mirrors, pins, unpins or retypes up to 500 elements
/// together in one transaction, aligns each element on a coordinate, and joins, unjoins or switches the join order of the
/// first element with the others. Transforms are undone as one set (ElementTransformSupport), aligned elements one by one,
/// joins pair by pair (ElementJoinSupport), copies are deleted on undo.
/// </summary>
public sealed class ModifyElementsHandler : RevitWriteHandler<ModifyElementsRequest, ModifyElementsResult>
{
    private const double MinLengthMetres = 0.0001;
    private const double MaxCoordinateMetres = 100_000;
    private const int MaxCreated = 1000;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    public ModifyElementsHandler(ToolHandlerServices services)
        : base(services)
    {
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => ModifyElementsTool.Descriptor;

    /// <inheritdoc />
    protected override JsonTypeInfo<ModifyElementsRequest> RequestTypeInfo => ContractsJsonContext.Default.ModifyElementsRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<WriteResult<ModifyElementsResult>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseWriteResultModifyElementsResult;

    /// <inheritdoc />
    protected override UnitsInfo? Units => UnitsInfo.MetresProject;

    /// <inheritdoc />
    protected override WritePlan Plan(WriteContext<ModifyElementsRequest> context)
    {
        Prepared prepared = Prepare(context.Document.Document, context.Request);
        int count = prepared.Elements.Count;
        bool copies = prepared.Operation == "copy" || (prepared.Operation == "mirror" && prepared.KeepOriginal);
        int created = copies ? count * prepared.Copies : 0;
        if (prepared.Operation == "align")
        {
            return new WritePlan(0, prepared.AlignCount, 0, DeletedElementKinds.None, string.Format(CultureInfo.InvariantCulture, "align: move {0} of {1} element(s) onto the coordinate.", prepared.AlignCount, count));
        }

        if (prepared.Operation is "join" or "unjoin" or "switch_join_order")
        {
            return new WritePlan(0, count, 0, DeletedElementKinds.None, string.Format(CultureInfo.InvariantCulture, "{0}: the first element with {1} other(s).", prepared.Operation, count - 1));
        }

        return new WritePlan(
            created,
            copies ? 0 : count,
            0,
            DeletedElementKinds.None,
            copies
                ? string.Format(CultureInfo.InvariantCulture, "{0}: about {1} new element(s) from {2}.", prepared.Operation, created, count)
                : string.Format(CultureInfo.InvariantCulture, "{0} {1} element(s).", prepared.Operation, count));
    }

    /// <inheritdoc />
    protected override ModifyElementsResult Apply(WriteContext<ModifyElementsRequest> context)
    {
        Document document = context.Document.Document;
        Prepared prepared = Prepare(document, context.Request);
        IReadOnlyList<Element> elements = prepared.Elements;
        List<ElementId> ids = elements.Select(e => e.Id).ToList();
        var created = new List<ElementRef>();
        List<Element>? changed = null;

        context.Transaction("BIMproxy: modify elements", () =>
        {
            try
            {
                switch (prepared.Operation)
                {
                    case "move":
                        RecordTransform(context, ElementTransformSupport.UndoOperations(elements, ElementTransformSupport.Move, prepared.Vector!.Negate(), null, null));

                        // ElementTransformUtils.MoveElements: since Revit 2012.
                        ElementTransformUtils.MoveElements(document, ids, prepared.Vector);
                        break;
                    case "copy":
                        for (int i = 1; i <= prepared.Copies; i++)
                        {
                            // ElementTransformUtils.CopyElements(Document, ICollection, XYZ): since Revit 2012.
                            foreach (ElementId id in ElementTransformUtils.CopyElements(document, ids, prepared.Vector!.Multiply(i)))
                            {
                                if (document.GetElement(id) is { } copy)
                                {
                                    context.RecordCreated(copy);
                                    created.Add(RevitElements.ToRef(copy));
                                }
                            }
                        }

                        break;
                    case "rotate":
                        RecordTransform(context, ElementTransformSupport.UndoOperations(elements, ElementTransformSupport.Rotate, prepared.PointA!, null, -prepared.Angle));

                        // ElementTransformUtils.RotateElements: since Revit 2012.
                        ElementTransformUtils.RotateElements(document, ids, ElementTransformSupport.VerticalAxis(prepared.PointA!), prepared.Angle);
                        break;
                    case "mirror":
                        Mirror(context, prepared, ids, created);
                        break;
                    case "align":
                        changed = new List<Element>();
                        foreach (Element element in elements)
                        {
                            if (AlignVector(prepared, element) is not { } shift)
                            {
                                continue;
                            }

                            RecordTransform(context, ElementTransformSupport.UndoOperations(new[] { element }, ElementTransformSupport.Move, shift.Negate(), null, null));

                            // ElementTransformUtils.MoveElements: since Revit 2012.
                            ElementTransformUtils.MoveElements(document, new List<ElementId> { element.Id }, shift);
                            changed.Add(element);
                        }

                        break;
                    case "join":
                    case "unjoin":
                    case "switch_join_order":
                        changed = ChangeJoins(context, prepared);
                        break;
                    case "pin":
                    case "unpin":
                        bool pin = prepared.Operation == "pin";
                        foreach (Element element in elements.Where(e => e.Pinned != pin))
                        {
                            context.RecordUndoOperation(new UndoOperation(
                                RevitElements.ToInt64(element.Id),
                                element.UniqueId,
                                UndoOperationKind.SetPinned,
                                ValueKind: UndoValueKind.WholeNumber,
                                IntValue: element.Pinned ? 1 : 0));

                            // Element.Pinned: since Revit 2015.
                            element.Pinned = pin;
                            context.RecordChange(element.Id, "pinned", ParameterData.FromInteger(pin ? 0 : 1), ParameterData.FromInteger(pin ? 1 : 0));
                        }

                        break;
                    case "change_type":
                        foreach (Element element in elements.Where(e => e.GetTypeId() != prepared.Type!.Id))
                        {
                            ElementRef before = RevitElements.ToRef(document.GetElement(element.GetTypeId()));
                            context.RecordUndoTypeId(element);

                            // Element.ChangeTypeId: since Revit 2011.
                            _ = element.ChangeTypeId(prepared.Type!.Id);
                            context.RecordChange(element.Id, "type", ParameterData.FromElement(before), ParameterData.FromElement(RevitElements.ToRef(prepared.Type)));
                        }

                        break;
                }
            }
            catch (Autodesk.Revit.Exceptions.ArgumentException ex)
            {
                throw Refused(prepared.Operation, ex);
            }
            catch (Autodesk.Revit.Exceptions.InvalidOperationException ex)
            {
                throw Refused(prepared.Operation, ex);
            }
        });

        var modified = new List<ElementRef>();
        if (created.Count == 0 || prepared.Operation != "copy")
        {
            foreach (Element element in changed ?? elements)
            {
                if (prepared.Operation == "mirror" && prepared.KeepOriginal)
                {
                    break;
                }

                context.RecordModified(element);
                modified.Add(RevitElements.ToRef(element));
            }
        }

        return new ModifyElementsResult(prepared.Operation, modified, created);
    }

    private static void Mirror(WriteContext<ModifyElementsRequest> context, Prepared prepared, List<ElementId> ids, List<ElementRef> created)
    {
        Document document = context.Document.Document;
        Plane plane = ElementTransformSupport.MirrorPlane(prepared.PointA!, prepared.PointB!);

        // ElementTransformUtils.CanMirrorElements: since Revit 2012.
        if (!ElementTransformUtils.CanMirrorElements(document, ids))
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "Revit cannot mirror some of these elements.", "Remove elements that cannot be mirrored (views, some annotations) from 'ids'.");
        }

        if (!prepared.KeepOriginal)
        {
            RecordTransform(context, ElementTransformSupport.UndoOperations(prepared.Elements, ElementTransformSupport.Mirror, prepared.PointA!, prepared.PointB, null));
        }

        // ElementTransformUtils.MirrorElements(Document, ICollection, Plane, bool): since Revit 2016.
        foreach (ElementId id in ElementTransformUtils.MirrorElements(document, ids, plane, prepared.KeepOriginal))
        {
            if (document.GetElement(id) is { } copy)
            {
                context.RecordCreated(copy);
                created.Add(RevitElements.ToRef(copy));
            }
        }
    }

    private static List<Element> ChangeJoins(WriteContext<ModifyElementsRequest> context, Prepared prepared)
    {
        Document document = context.Document.Document;
        Element first = prepared.Elements[0];
        var changed = new List<Element>();
        foreach (Element other in prepared.Elements.Skip(1))
        {
            try
            {
                // JoinGeometryUtils.AreElementsJoined, JoinGeometry, UnjoinGeometry, SwitchJoinOrder, IsCuttingElementInJoin: since Revit 2014.
                bool joined = JoinGeometryUtils.AreElementsJoined(document, first, other);
                int inverse;
                switch (prepared.Operation)
                {
                    case "join":
                        if (joined)
                        {
                            continue;
                        }

                        JoinGeometryUtils.JoinGeometry(document, first, other);
                        inverse = ElementJoinSupport.Unjoin;
                        break;
                    case "unjoin":
                        if (!joined)
                        {
                            continue;
                        }

                        inverse = JoinGeometryUtils.IsCuttingElementInJoin(document, first, other) ? ElementJoinSupport.JoinFirstCuts : ElementJoinSupport.JoinFirstIsCut;
                        JoinGeometryUtils.UnjoinGeometry(document, first, other);
                        break;
                    default:
                        if (!joined)
                        {
                            continue;
                        }

                        JoinGeometryUtils.SwitchJoinOrder(document, first, other);
                        inverse = ElementJoinSupport.Switch;
                        break;
                }

                RecordTransform(context, ElementJoinSupport.UndoOperations(first, other, inverse));
                if (changed.Count == 0)
                {
                    changed.Add(first);
                }

                changed.Add(other);
            }
            catch (Autodesk.Revit.Exceptions.ArgumentException ex)
            {
                WarnSkipped(context, prepared.Operation, other, ex);
            }
            catch (Autodesk.Revit.Exceptions.InvalidOperationException ex)
            {
                WarnSkipped(context, prepared.Operation, other, ex);
            }
        }

        if (changed.Count == 0)
        {
            throw prepared.Operation == "join"
                ? new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "Revit could not join the first element with any of the others.",
                    "Joined elements must touch or overlap and be of joinable kinds (walls, floors, beams, columns...). Check the ids, or the warnings, then retry.")
                : new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "The first element is not joined with any of the others, so there is nothing to change.",
                    "Pass first the element whose joins you want to change, then the elements it is joined with.");
        }

        return changed;
    }

    private static void WarnSkipped(WriteContext<ModifyElementsRequest> context, string operation, Element other, Exception ex) =>
        context.Warn(
            "join_skipped",
            string.Format(
                CultureInfo.InvariantCulture,
                "{0} skipped for element {1}: {2}",
                operation.Replace('_', ' '),
                RevitElements.ToInt64(other.Id),
                context.Egress.FilterTechnicalText(ex.Message)));

    private static XYZ? AlignVector(Prepared prepared, Element element)
    {
        // Element.get_BoundingBox(null): model extents, since Revit 2011.
        BoundingBoxXYZ? box = element.get_BoundingBox(null);
        if (box is null || !IsFinite(box.Min) || !IsFinite(box.Max))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "One of 'ids' has no bounding box to align.",
                "Align model elements only (walls, columns, family instances...).",
                ErrorDetails.Technical(("id", RevitElements.ToInt64(element.Id).ToString(CultureInfo.InvariantCulture))));
        }

        Transform toProject = prepared.InternalToProject!.Multiply(box.Transform);
        double low = double.PositiveInfinity;
        double high = double.NegativeInfinity;
        foreach (double x in new[] { box.Min.X, box.Max.X })
        {
            foreach (double y in new[] { box.Min.Y, box.Max.Y })
            {
                foreach (double z in new[] { box.Min.Z, box.Max.Z })
                {
                    XYZ corner = toProject.OfPoint(new XYZ(x, y, z));
                    double value = prepared.AlignOnX ? corner.X : corner.Y;
                    low = Math.Min(low, value);
                    high = Math.Max(high, value);
                }
            }
        }

        double anchor = prepared.AlignAnchor switch
        {
            "min" => low,
            "max" => high,
            _ => (low + high) / 2,
        };
        double delta = prepared.AlignValue - anchor;
        if (Math.Abs(delta) < 1e-6)
        {
            return null;
        }

        return prepared.InternalToProject.Inverse.OfVector(prepared.AlignOnX ? new XYZ(delta, 0, 0) : new XYZ(0, delta, 0));
    }

    private static bool IsFinite(XYZ point) => !(double.IsNaN(point.X) || double.IsInfinity(point.X) || double.IsNaN(point.Y) || double.IsInfinity(point.Y) || double.IsNaN(point.Z) || double.IsInfinity(point.Z));

    private static void RecordTransform(WriteContext<ModifyElementsRequest> context, IEnumerable<UndoOperation> operations)
    {
        foreach (UndoOperation operation in operations)
        {
            context.RecordUndoOperation(operation);
        }
    }

    private static BimproxyException Refused(string operation, Exception ex) => new(
        ErrorCodes.InvalidArguments,
        string.Format(CultureInfo.InvariantCulture, "Revit refused to {0} these elements.", operation.Replace('_', ' ')),
        "Check that every element can be modified this way (not a view, not owned by a group being edited), or split the list.",
        ex);

    private static Prepared Prepare(Document document, ModifyElementsRequest request)
    {
        string operation = request.Operation ?? string.Empty;
        if (request.Ids is null || request.Ids.Count is 0 or > ModifyElementsTool.MaxElements)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'ids' must hold 1 to 500 element ids.", "Split larger sets into several calls.");
        }

        var elements = new List<Element>();
        var seen = new HashSet<long>();
        foreach (long id in request.Ids)
        {
            if (!seen.Add(id))
            {
                continue;
            }

            Element? element = id > 0 ? document.GetElement(new ElementId(id)) : null;
            if (element is null || element is ElementType || element is View)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "One of 'ids' is not a model or annotation element of this document.",
                    "Pass instance ids from query_elements; views and types cannot be moved.",
                    ErrorDetails.Technical(("id", id.ToString(CultureInfo.InvariantCulture))));
            }

            elements.Add(element);
        }

        Transform internalToProject = CoordinateFrameResolver.Resolve(document, CoordinateFrames.Project).InternalToFrame;
        Transform projectToInternal = internalToProject.Inverse;
        var prepared = new Prepared(operation, elements);
        switch (operation)
        {
            case "move":
            case "copy":
                XYZ vector = projectToInternal.OfVector(ReadVector(request.Vector));
                int copies = request.Count ?? 1;
                if (operation == "copy" && (copies < 1 || copies > ModifyElementsTool.MaxCopies || copies * elements.Count > MaxCreated))
                {
                    throw new BimproxyException(ErrorCodes.InvalidArguments, "'count' must be 1 to 100, and count x elements at most 1000.", "Make fewer copies per call.");
                }

                prepared = prepared with { Vector = vector, Copies = operation == "copy" ? copies : 0 };
                break;
            case "rotate":
                double angle = request.Angle ?? double.NaN;
                if (double.IsNaN(angle) || double.IsInfinity(angle) || Math.Abs(angle) < 1e-6)
                {
                    throw new BimproxyException(ErrorCodes.InvalidArguments, "'angle' is required for rotate, in degrees, not zero.", "Pass for example angle: 90.");
                }

                prepared = prepared with { PointA = projectToInternal.OfPoint(ReadPoint(request.Center, "center")), Angle = angle * Math.PI / 180 };
                break;
            case "mirror":
                if (request.Axis is not { Count: 2 })
                {
                    throw new BimproxyException(ErrorCodes.InvalidArguments, "'axis' must be two points [[x1, y1], [x2, y2]].", "Pass two distinct points of the mirror line.");
                }

                XYZ a = projectToInternal.OfPoint(ReadPoint(request.Axis[0], "axis"));
                XYZ b = projectToInternal.OfPoint(ReadPoint(request.Axis[1], "axis"));
                if (a.DistanceTo(b) < WallSupport.MetresToFeet(0.01))
                {
                    throw new BimproxyException(ErrorCodes.InvalidArguments, "The two points of 'axis' are closer than 1 cm.", "Pass two distinct points of the mirror line.");
                }

                prepared = prepared with { PointA = a, PointB = b, KeepOriginal = request.KeepOriginal ?? false, Copies = 1 };
                break;
            case "pin":
            case "unpin":
                break;
            case "change_type":
                ElementType type = (request.TypeId is { } typeId && typeId > 0 ? document.GetElement(new ElementId(typeId)) : null) as ElementType
                    ?? throw new BimproxyException(ErrorCodes.InvalidArguments, "'typeId' is not a type of this model.", "Call list_types for the category of the elements.");
                Element? unsuitable = elements.FirstOrDefault(e => !e.IsValidType(type.Id));
                if (unsuitable is not null)
                {
                    throw new BimproxyException(
                        ErrorCodes.InvalidArguments,
                        "The new type does not suit one of the elements.",
                        "Pass a type of the same category and family kind (list_types), or split 'ids' by category.",
                        ErrorDetails.Technical(("id", RevitElements.ToInt64(unsuitable.Id).ToString(CultureInfo.InvariantCulture))));
                }

                prepared = prepared with { Type = type };
                break;
            case "align":
                if (request.AlignAxis is not ("x" or "y"))
                {
                    throw new BimproxyException(ErrorCodes.InvalidArguments, "'alignAxis' must be 'x' or 'y' for align.", "Pass alignAxis: \"y\" to line elements up on a Y coordinate.");
                }

                double alignValue = request.AlignValue ?? double.NaN;
                if (double.IsNaN(alignValue) || double.IsInfinity(alignValue) || Math.Abs(alignValue) > MaxCoordinateMetres)
                {
                    throw new BimproxyException(ErrorCodes.InvalidArguments, "'alignValue' is required for align, in metres.", "Pass the project coordinate to align on, for example alignValue: 12.5.");
                }

                string anchor = request.AlignAnchor ?? "center";
                if (anchor is not ("min" or "center" or "max"))
                {
                    throw new BimproxyException(ErrorCodes.InvalidArguments, "'alignAnchor' must be min, center or max.", "Omit it to align the centres of the bounding boxes.");
                }

                Prepared aligned = prepared with
                {
                    AlignOnX = request.AlignAxis == "x",
                    AlignValue = WallSupport.MetresToFeet(alignValue),
                    AlignAnchor = anchor,
                    InternalToProject = internalToProject,
                };
                prepared = aligned with { AlignCount = elements.Count(e => AlignVector(aligned, e) is not null) };
                break;
            case "join":
            case "unjoin":
            case "switch_join_order":
                if (elements.Count < 2)
                {
                    throw new BimproxyException(ErrorCodes.InvalidArguments, "'ids' must hold at least 2 different element ids for this operation.", "Pass the first element, then the elements to join with it.");
                }

                break;
            default:
                throw new BimproxyException(ErrorCodes.InvalidArguments, "'operation' is unknown.", "Use move, copy, rotate, mirror, pin, unpin, change_type, align, join, unjoin or switch_join_order.");
        }

        bool movesOriginals = operation is "move" or "rotate" or "align" || (operation == "mirror" && !prepared.KeepOriginal);
        Element? pinned = movesOriginals ? elements.FirstOrDefault(e => e.Pinned) : null;
        if (pinned is not null)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "One of the elements is pinned.",
                "Unpin it first with operation 'unpin' (or leave it out of 'ids').",
                ErrorDetails.Technical(("id", RevitElements.ToInt64(pinned.Id).ToString(CultureInfo.InvariantCulture))));
        }

        return prepared;
    }

    private static XYZ ReadVector(IReadOnlyList<double>? vector)
    {
        if (vector is null || vector.Count is < 2 or > 3 || vector.Any(v => double.IsNaN(v) || double.IsInfinity(v) || Math.Abs(v) > MaxCoordinateMetres))
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'vector' must be [dx, dy] or [dx, dy, dz] in metres.", "Pass for example vector: [2, 0] to move 2 m along X.");
        }

        var xyz = new XYZ(WallSupport.MetresToFeet(vector[0]), WallSupport.MetresToFeet(vector[1]), vector.Count == 3 ? WallSupport.MetresToFeet(vector[2]) : 0);
        return xyz.GetLength() < WallSupport.MetresToFeet(MinLengthMetres)
            ? throw new BimproxyException(ErrorCodes.InvalidArguments, "'vector' is zero.", "Pass a non-zero displacement in metres.")
            : xyz;
    }

    private static XYZ ReadPoint(IReadOnlyList<double>? point, string name)
    {
        if (point is null || point.Count != 2 || point.Any(v => double.IsNaN(v) || double.IsInfinity(v) || Math.Abs(v) > MaxCoordinateMetres))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                string.Format(CultureInfo.InvariantCulture, "'{0}' must be a point [x, y] in metres.", name),
                "Pass project coordinates in metres, for example [5, 3].");
        }

        return new XYZ(WallSupport.MetresToFeet(point[0]), WallSupport.MetresToFeet(point[1]), 0);
    }

    private sealed record Prepared(string Operation, IReadOnlyList<Element> Elements)
    {
        public XYZ? Vector { get; init; }

        public int Copies { get; init; }

        public XYZ? PointA { get; init; }

        public XYZ? PointB { get; init; }

        public double Angle { get; init; }

        public bool KeepOriginal { get; init; }

        public ElementType? Type { get; init; }

        public bool AlignOnX { get; init; }

        public double AlignValue { get; init; }

        public string AlignAnchor { get; init; } = "center";

        public Transform? InternalToProject { get; init; }

        public int AlignCount { get; init; }
    }
}
