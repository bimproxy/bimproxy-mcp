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
using BIMproxy.Revit.Documents;
using BIMproxy.Revit.Geometry;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Elements;

/// <summary><c>modify_elements</c> (core, Write): moves, copies, rotates, mirrors, pins.</summary>
public sealed class ModifyElementsHandler : RevitWriteHandler<ModifyElementsRequest, ModifyElementsResult>
{
    private const double MinLengthMetres = 0.0001;
    private const double MaxCoordinateMetres = 100_000;
    private const int MaxCreated = 1000;

    /// <summary>Initializes a new instance.</summary>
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
        if (prepared.Operation == "copy_from_document")
        {
            // Content from another model: always confirmed, whatever the size.
            return new WritePlan(count, 0, 0, DeletedElementKinds.None, string.Format(CultureInfo.InvariantCulture, "copy_from_document: about {0} element(s) from another model into this one.", count), AlwaysConfirm: true);
        }

        if (prepared.Operation == "copy_to_view")
        {
            return new WritePlan(count, 0, 0, DeletedElementKinds.None, string.Format(CultureInfo.InvariantCulture, "copy_to_view: about {0} element(s) into another view.", count));
        }

        bool copies = prepared.Operation is "copy" or "radial" || (prepared.Operation == "mirror" && prepared.KeepOriginal);
        int created = copies ? count * prepared.Copies : 0;

        // The elements this session created are not counted as modified (copies create new ones, which are never counted).
        int own = context.CountOwn(prepared.Elements.Select(static e => RevitElements.ToInt64(e.Id)));
        if (prepared.Operation == "align")
        {
            // Which elements move is not tracked here: only the own ones that cannot all be among the unmoved are not counted.
            return new WritePlan(0, prepared.AlignCount, 0, DeletedElementKinds.None, string.Format(CultureInfo.InvariantCulture, "align: move {0} of {1} element(s) onto the coordinate.", prepared.AlignCount, count), OwnModifyCount: Math.Max(0, own - (count - prepared.AlignCount)));
        }

        if (prepared.Operation == "align_face")
        {
            return new WritePlan(0, count, 0, DeletedElementKinds.None, string.Format(CultureInfo.InvariantCulture, "align_face: move up to {0} element(s) onto the face.", count), OwnModifyCount: own);
        }

        if (prepared.Operation == "wall_join")
        {
            return new WritePlan(0, prepared.JoinChanges.Count, 0, DeletedElementKinds.None, string.Format(CultureInfo.InvariantCulture, "wall_join: change {0} wall end(s).", prepared.JoinChanges.Count), OwnModifyCount: own);
        }

        if (prepared.Operation is "join" or "unjoin" or "switch_join_order" or "cut" or "uncut" or "set_curve")
        {
            return new WritePlan(0, count, 0, DeletedElementKinds.None, prepared.Operation == "set_curve" ? "set_curve: move an end of the location line." : string.Format(CultureInfo.InvariantCulture, "{0}: the first element with {1} other(s).", prepared.Operation, count - 1), OwnModifyCount: own);
        }

        return new WritePlan(
            created,
            copies ? 0 : count,
            0,
            DeletedElementKinds.None,
            copies
                ? string.Format(CultureInfo.InvariantCulture, "{0}: about {1} new element(s) from {2}.", prepared.Operation, created, count)
                : string.Format(CultureInfo.InvariantCulture, "{0} {1} element(s).", prepared.Operation, count),
            OwnModifyCount: copies ? 0 : own);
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
        ElementCutVolumes? cutVolumes = null;

        context.Transaction("BIMproxy: modify elements", () =>
        {
            try
            {
                switch (prepared.Operation)
                {
                    case "move":
                        RecordTransform(context, ElementTransformSupport.UndoOperations(elements, ElementTransformSupport.Move, prepared.Vector!.Negate(), null, null));

                        ElementTransformUtils.MoveElements(document, ids, prepared.Vector);
                        break;
                    case "copy":
                        for (int i = 1; i <= prepared.Copies; i++)
                        {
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

                        ElementTransformUtils.RotateElements(document, ids, ElementTransformSupport.VerticalAxis(prepared.PointA!), prepared.Angle);
                        break;
                    case "mirror":
                        Mirror(context, prepared, ids, created);
                        break;
                    case "radial":
                        Radial(context, prepared, ids, created);
                        break;
                    case "set_curve":
                        changed = SetCurve(context, prepared);
                        break;
                    case "wall_join":
                        changed = ChangeWallJoins(context, prepared);
                        break;
                    case "copy_to_view":
                        CopyBetween(context, created, () => ElementTransformUtils.CopyElements(prepared.SourceView!, ids, prepared.TargetView!, prepared.CopyTransform, CopyOptions()));
                        break;
                    case "copy_from_document":
                        CopyBetween(context, created, () => ElementTransformUtils.CopyElements(prepared.SourceDocument!, ids, document, prepared.CopyTransform, CopyOptions()));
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

                            ElementTransformUtils.MoveElements(document, new List<ElementId> { element.Id }, shift);
                            changed.Add(element);
                        }

                        break;
                    case "align_face":
                        changed = AlignFaceSupport.Apply(context, prepared.FacePlan!, elements);
                        break;
                    case "join":
                    case "unjoin":
                    case "switch_join_order":
                        changed = ChangeJoins(context, prepared);
                        break;
                    case "cut":
                    case "uncut":
                        (changed, cutVolumes) = ChangeCuts(context, prepared);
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

                            element.Pinned = pin;
                            context.RecordChange(element.Id, "pinned", ParameterData.FromInteger(pin ? 0 : 1), ParameterData.FromInteger(pin ? 1 : 0));
                        }

                        break;
                    case "change_type":
                        foreach (Element element in elements.Where(e => e.GetTypeId() != prepared.Type!.Id))
                        {
                            ElementRef before = RevitElements.ToRef(document.GetElement(element.GetTypeId()));
                            context.RecordUndoTypeId(element);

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
        if (prepared.Operation is not ("radial" or "copy_to_view" or "copy_from_document") && (created.Count == 0 || prepared.Operation != "copy"))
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

        return new ModifyElementsResult(prepared.Operation, modified, created, cutVolumes);
    }

    private static void Mirror(WriteContext<ModifyElementsRequest> context, Prepared prepared, List<ElementId> ids, List<ElementRef> created)
    {
        Document document = context.Document.Document;
        Plane plane = ElementTransformSupport.MirrorPlane(prepared.PointA!, prepared.PointB!);

        List<string> hosted = ids
            .Select(id => document.GetElement(id) as FamilyInstance)
            .Where(instance => instance?.Host is { } host && !ids.Contains(host.Id))
            .Select(instance => RevitElements.ToInt64(instance!.Id).ToString(CultureInfo.InvariantCulture) + ":" + RevitElements.ToInt64(instance.Host.Id).ToString(CultureInfo.InvariantCulture))
            .ToList();
        if (hosted.Count > 0)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "A hosted instance cannot be mirrored without its host.",
                "Add the host ids to 'ids', or mirror the host: its doors and windows follow.",
                ErrorDetails.Technical(("hosted", string.Join(",", hosted))));
        }

        if (!ElementTransformUtils.CanMirrorElements(document, ids))
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "Revit cannot mirror some of these elements.", "Remove elements that cannot be mirrored (views, some annotations) from 'ids'.");
        }

        if (!prepared.KeepOriginal)
        {
            RecordTransform(context, ElementTransformSupport.UndoOperations(prepared.Elements, ElementTransformSupport.Mirror, prepared.PointA!, prepared.PointB, null));
        }

        foreach (ElementId id in ElementTransformUtils.MirrorElements(document, ids, plane, prepared.KeepOriginal))
        {
            if (document.GetElement(id) is { } copy)
            {
                context.RecordCreated(copy);
                created.Add(RevitElements.ToRef(copy));
            }
        }
    }

    // Copies of the elements, turned one step further each: Revit refuses a copy in place, so each copy goes out and comes back.
    private static void Radial(WriteContext<ModifyElementsRequest> context, Prepared prepared, List<ElementId> ids, List<ElementRef> created)
    {
        Document document = context.Document.Document;
        var probe = new XYZ(1, 0, 0);
        Line axis = ElementTransformSupport.VerticalAxis(prepared.PointA!);
        for (int i = 1; i <= prepared.Copies; i++)
        {
            List<ElementId> copies = ElementTransformUtils.CopyElements(document, ids, probe).ToList();
            ElementTransformUtils.MoveElements(document, copies, probe.Negate());
            ElementTransformUtils.RotateElements(document, copies, axis, prepared.Angle * i);
            AddCreated(context, copies, created);
        }
    }

    private static List<Element> SetCurve(WriteContext<ModifyElementsRequest> context, Prepared prepared)
    {
        Element element = prepared.Elements[0];
        context.EnsureEditable(element);
        var location = (LocationCurve)element.Location;
        if (element is Wall wall)
        {
            context.RecordUndoOperation(WallPlacementSupport.CaptureCurve(wall, location.Curve));
        }
        else
        {
            context.RecordUndoLocationLine(element);
        }

        location.Curve = Line.CreateBound(prepared.PointA!, prepared.PointB!);
        return new List<Element> { element };
    }

    private static List<Element> ChangeWallJoins(WriteContext<ModifyElementsRequest> context, Prepared prepared)
    {
        var changed = new List<Element>();
        foreach ((Wall wall, int end, bool allowed) in prepared.JoinChanges)
        {
            context.EnsureEditable(wall);
            context.RecordUndoOperation(WallPlacementSupport.CaptureJoin(wall, end, !allowed));
            if (allowed)
            {
                WallUtils.AllowWallJoinAtEnd(wall, end);
            }
            else
            {
                WallUtils.DisallowWallJoinAtEnd(wall, end);
            }

            if (!changed.Contains(wall))
            {
                changed.Add(wall);
            }
        }

        if (changed.Count == 0)
        {
            context.Warn("wall_join_unchanged", "Every wall end already had this setting: nothing changed.");
        }

        return changed;
    }

    private static void CopyBetween(WriteContext<ModifyElementsRequest> context, List<ElementRef> created, Func<ICollection<ElementId>> copy)
    {
        ICollection<ElementId> copies = copy();
        AddCreated(context, copies, created);
        context.Document.Document.Regenerate();
    }

    private static CopyPasteOptions CopyOptions()
    {
        var options = new CopyPasteOptions();
        options.SetDuplicateTypeNamesHandler(new UseDestinationTypes());
        return options;
    }

    // Types and other definitions the copy brings are not listed: only the instances.
    private static void AddCreated(WriteContext<ModifyElementsRequest> context, IEnumerable<ElementId> ids, List<ElementRef> created)
    {
        List<ElementId> all = [.. ids];
        foreach (ElementId id in all)
        {
            // The content of a copied view goes with it and disappears with it.
            if (context.Document.Document.GetElement(id) is { } copy and not ElementType && !all.Contains(copy.OwnerViewId))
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

    private static (List<Element> Changed, ElementCutVolumes Volumes) ChangeCuts(WriteContext<ModifyElementsRequest> context, Prepared prepared)
    {
        Document document = context.Document.Document;
        bool cut = prepared.Operation == "cut";
        Element target = prepared.Elements[0];
        double before = ElementCutSupport.Volume(target);
        double current = before;
        var changed = new List<Element> { target };
        var cutters = new List<long>();
        foreach (ElementCutSupport.Pair pair in prepared.Cuts)
        {
            int inverse = cut ? ElementCutSupport.Add(document, pair) : ElementCutSupport.Remove(document, pair);

            // Revit does not say whether a toposolid was excavated: an excavation is recorded for undo when the volume moved.
            if (pair.Method == ElementCutSupport.Method.Excavation)
            {
                document.Regenerate();
                double after = ElementCutSupport.Volume(target);
                bool moved = cut ? ElementCutSupport.Dropped(current, after) : ElementCutSupport.Dropped(after, current);
                current = after;
                if (!moved)
                {
                    continue;
                }
            }

            RecordTransform(context, ElementCutSupport.UndoOperations(pair, inverse));
            changed.Add(pair.Cutter);
            cutters.Add(RevitElements.ToInt64(pair.Cutter.Id));
        }

        document.Regenerate();
        double final = ElementCutSupport.Volume(target);
        if (cut && !ElementCutSupport.Dropped(before, final))
        {
            context.Warn("cut_removed_nothing", "The cut removed no volume from the first element: the elements may not overlap.");
        }

        return (changed, new ElementCutVolumes(RevitElements.ToRef(target), RevitUnits.ToRoundedCubicMetres(before), RevitUnits.ToRoundedCubicMetres(final), cutters));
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
        (double low, double high) = Range(element, prepared.InternalToProject!, prepared.AlignOnX);
        double anchor = Anchor(prepared.AlignAnchor, low, high);
        double delta = prepared.AlignValue - anchor;
        if (Math.Abs(delta) < 1e-6)
        {
            return null;
        }

        return prepared.InternalToProject!.Inverse.OfVector(prepared.AlignOnX ? new XYZ(delta, 0, 0) : new XYZ(0, delta, 0));
    }

    private static double Anchor(string anchor, double low, double high) => anchor switch
    {
        "min" => low,
        "max" => high,
        _ => (low + high) / 2,
    };

    // Extent of the bounding box along a project axis, in project feet.
    private static (double Low, double High) Range(Element element, Transform internalToProject, bool onX)
    {
        BoundingBoxXYZ? box = element.get_BoundingBox(null);
        if (box is null || !IsFinite(box.Min) || !IsFinite(box.Max))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "One of the elements has no bounding box to align.",
                "Align model elements only (walls, columns, family instances...).",
                ErrorDetails.Technical(("id", RevitElements.ToInt64(element.Id).ToString(CultureInfo.InvariantCulture))));
        }

        Transform toProject = internalToProject.Multiply(box.Transform);
        double low = double.PositiveInfinity;
        double high = double.NegativeInfinity;
        foreach (double x in new[] { box.Min.X, box.Max.X })
        {
            foreach (double y in new[] { box.Min.Y, box.Max.Y })
            {
                foreach (double z in new[] { box.Min.Z, box.Max.Z })
                {
                    XYZ corner = toProject.OfPoint(new XYZ(x, y, z));
                    double value = onX ? corner.X : corner.Y;
                    low = Math.Min(low, value);
                    high = Math.Max(high, value);
                }
            }
        }

        return (low, high);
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
        string.Format(CultureInfo.InvariantCulture, "Revit refused to {0} these elements: {1}", operation.Replace('_', ' '), RevitMessage.Of(ex)),
        "Check that every element can be modified this way (not a view, not owned by a group being edited), or split the list.",
        ex);

    private static Prepared Prepare(Document document, ModifyElementsRequest request)
    {
        string operation = request.Operation ?? string.Empty;
        if (request.Ids is null || request.Ids.Count is 0 or > ModifyElementsTool.MaxElements)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'ids' must hold 1 to 500 element ids.", "Split larger sets into several calls.");
        }

        if (operation == "copy_from_document")
        {
            return PrepareFromDocument(document, request);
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

                string anchor = request.AlignAnchor ?? "center";
                string targetAnchor = request.AlignTargetAnchor ?? anchor;
                if (anchor is not ("min" or "center" or "max") || targetAnchor is not ("min" or "center" or "max"))
                {
                    throw new BimproxyException(ErrorCodes.InvalidArguments, "'alignAnchor' and 'alignTargetAnchor' must be min, center or max.", "Omit them to align the centres of the bounding boxes.");
                }

                double alignFeet;
                if (request.AlignToId is { } targetId)
                {
                    Element target = (targetId > 0 ? document.GetElement(new ElementId(targetId)) : null) is { } found and not (ElementType or View)
                        ? found
                        : throw new BimproxyException(ErrorCodes.InvalidArguments, "'alignToId' is not a model or annotation element of this document.", "Pass an instance id from query_elements.");
                    if (request.AlignValue is not null || elements.Any(e => e.Id == target.Id))
                    {
                        throw new BimproxyException(ErrorCodes.InvalidArguments, "Give 'alignToId' or 'alignValue', and keep the target out of 'ids'.", "Pass one of the two.");
                    }

                    (double targetLow, double targetHigh) = Range(target, internalToProject, request.AlignAxis == "x");
                    alignFeet = Anchor(targetAnchor, targetLow, targetHigh);
                }
                else
                {
                    double alignValue = request.AlignValue ?? double.NaN;
                    if (double.IsNaN(alignValue) || double.IsInfinity(alignValue) || Math.Abs(alignValue) > MaxCoordinateMetres)
                    {
                        throw new BimproxyException(ErrorCodes.InvalidArguments, "'alignValue' or 'alignToId' is required for align.", "Pass the project coordinate in metres to align on, for example alignValue: 12.5, or the id of an element.");
                    }

                    alignFeet = WallSupport.MetresToFeet(alignValue);
                }

                Prepared aligned = prepared with
                {
                    AlignOnX = request.AlignAxis == "x",
                    AlignValue = alignFeet,
                    AlignAnchor = anchor,
                    InternalToProject = internalToProject,
                };
                prepared = aligned with { AlignCount = elements.Count(e => AlignVector(aligned, e) is not null) };
                break;
            case "align_face":
                prepared = prepared with { FacePlan = AlignFaceSupport.Prepare(document, request.TargetViewId, request.AlignToId, request.AlignToFace, request.AlignFace, request.AlignLock, elements) };
                break;
            case "join":
            case "unjoin":
            case "switch_join_order":
            case "cut":
            case "uncut":
                if (elements.Count < 2)
                {
                    throw new BimproxyException(ErrorCodes.InvalidArguments, "'ids' must hold at least 2 different element ids for this operation.", "Pass the first element, then the elements to join or cut it with.");
                }

                if (operation is "cut" or "uncut")
                {
                    prepared = prepared with { Cuts = ElementCutSupport.Plan(elements, operation == "cut") };
                }

                break;
            case "radial":
                double step = request.Angle ?? double.NaN;
                int arrayCount = request.Count ?? 1;
                if (double.IsNaN(step) || double.IsInfinity(step) || Math.Abs(step) < 1e-6 || arrayCount < 1 || arrayCount > ModifyElementsTool.MaxCopies || arrayCount * elements.Count > MaxCreated)
                {
                    throw new BimproxyException(ErrorCodes.InvalidArguments, "'angle' (degrees, not zero, the step between copies) and 'count' (1 to 100, count x elements at most 1000) are required for radial.", "Pass for example angle: 30, count: 11, center: [0, 0].");
                }

                prepared = prepared with { PointA = projectToInternal.OfPoint(ReadPoint(request.Center, "center")), Angle = step * Math.PI / 180, Copies = arrayCount };
                break;
            case "set_curve":
                prepared = PrepareCurve(document, request, elements, projectToInternal, prepared);
                break;
            case "wall_join":
                prepared = PrepareWallJoin(request, elements, prepared);
                break;
            case "copy_to_view":
                prepared = PrepareCopyToView(document, request, elements, projectToInternal, prepared);
                break;
            default:
                throw new BimproxyException(ErrorCodes.InvalidArguments, "'operation' is unknown.", "Use move, copy, rotate, mirror, pin, unpin, change_type, align, align_face, join, unjoin, switch_join_order, cut, uncut, radial, set_curve, wall_join, copy_to_view or copy_from_document.");
        }

        bool movesOriginals = operation is "move" or "rotate" or "align" or "align_face" or "set_curve" || (operation == "mirror" && !prepared.KeepOriginal);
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

    private static Prepared PrepareCurve(Document document, ModifyElementsRequest request, List<Element> elements, Transform projectToInternal, Prepared prepared)
    {
        if (elements.Count != 1 || elements[0].Location is not LocationCurve { Curve: Line line })
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "set_curve takes one wall, beam or line with a straight location line in 'ids'.", "Arc and spline elements cannot be reshaped this way; pass a single id.");
        }

        if (request.CurveStart is null && request.CurveEnd is null)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'curveStart' or 'curveEnd' is required for set_curve.", "Pass the new end [x, y] in metres, for example curveEnd: [12, 4.5].");
        }

        XYZ a = line.GetEndPoint(0);
        XYZ b = line.GetEndPoint(1);
        XYZ start = request.CurveStart is null ? a : WithHeight(projectToInternal.OfPoint(ReadPoint(request.CurveStart, "curveStart")), a.Z);
        XYZ end = request.CurveEnd is null ? b : WithHeight(projectToInternal.OfPoint(ReadPoint(request.CurveEnd, "curveEnd")), b.Z);
        if (start.DistanceTo(end) <= document.Application.ShortCurveTolerance)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "The new location line would be too short.", "Move the ends further apart.");
        }

        return prepared with { PointA = start, PointB = end };
    }

    private static XYZ WithHeight(XYZ point, double z) => new(point.X, point.Y, z);

    private static Prepared PrepareWallJoin(ModifyElementsRequest request, List<Element> elements, Prepared prepared)
    {
        if (request.WallEnd is not ("start" or "end" or "both") || request.AllowJoin is not { } allow)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'wallEnd' (start, end or both) and 'allowJoin' are required for wall_join.", "Pass for example wallEnd: \"both\", allowJoin: false.");
        }

        Element? notWall = elements.FirstOrDefault(e => e is not Wall);
        if (notWall is not null)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "wall_join takes walls only.",
                "Remove the other elements from 'ids'.",
                ErrorDetails.Technical(("id", RevitElements.ToInt64(notWall.Id).ToString(CultureInfo.InvariantCulture))));
        }

        var changes = new List<(Wall Wall, int End, bool Allowed)>();
        foreach (Wall wall in elements.Cast<Wall>())
        {
            foreach (int end in request.WallEnd == "start" ? new[] { 0 } : request.WallEnd == "end" ? new[] { 1 } : new[] { 0, 1 })
            {
                if (WallUtils.IsWallJoinAllowedAtEnd(wall, end) != allow)
                {
                    changes.Add((wall, end, allow));
                }
            }
        }

        return prepared with { JoinChanges = changes };
    }

    private static Prepared PrepareCopyToView(Document document, ModifyElementsRequest request, List<Element> elements, Transform projectToInternal, Prepared prepared)
    {
        View target = (request.TargetViewId is { } viewId && viewId > 0 ? document.GetElement(new ElementId(viewId)) : null) as View
            ?? throw new BimproxyException(ErrorCodes.InvalidArguments, "'targetViewId' is not a view of this document.", "Pass a view id from list_views.");
        if (target.IsTemplate)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'targetViewId' is a view template.", "Pass a view that shows elements.");
        }

        List<long> owners = elements.Select(e => RevitElements.ToInt64(e.OwnerViewId)).Distinct().ToList();
        if (owners.Count != 1 || owners[0] <= 0 || document.GetElement(new ElementId(owners[0])) is not View source)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'ids' must all be view-specific elements of one view (detail lines, text, filled regions, detail items).",
                "Model elements are copied with copy, or between models with copy_from_document.");
        }

        if (source.Id == target.Id)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "The elements are already in 'targetViewId'.", "Use copy with a vector to repeat them in the same view.");
        }

        Transform transform = request.Vector is null ? Transform.Identity : Transform.CreateTranslation(projectToInternal.OfVector(ReadVector(request.Vector)));
        return prepared with { SourceView = source, TargetView = target, CopyTransform = transform };
    }

    private static Prepared PrepareFromDocument(Document document, ModifyElementsRequest request)
    {
        if ((request.SourceDocumentId is null) == (request.LinkInstanceId is null))
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "Give 'sourceDocumentId' or 'linkInstanceId', one of the two.", "Use list_documents for another open project, list_links for a linked model.");
        }

        Document source;
        Transform transform = Transform.Identity;
        if (request.LinkInstanceId is { } linkId)
        {
            LinkedModel link = LinkedModel.Resolve(document, linkId);
            source = link.Document;
            transform = link.ToHost;
        }
        else
        {
            source = document.Application.Documents
                .Cast<Document>()
                .FirstOrDefault(open => !open.IsLinked && !open.IsFamilyDocument && !open.Equals(document) && string.Equals(DocumentResolver.GetId(open), request.SourceDocumentId, StringComparison.Ordinal))
                ?? throw new BimproxyException(ErrorCodes.DocumentNotFound, "'sourceDocumentId' is not another open project.", "Take it from list_documents; it cannot be this document, a family or a link (use linkInstanceId).");
        }

        var elements = new List<Element>();
        foreach (long id in request.Ids.Distinct())
        {
            Element? element = id > 0 ? source.GetElement(new ElementId(id)) : null;
            bool copyableView = element is View { IsTemplate: false, ViewType: ViewType.Legend or ViewType.DraftingView };
            if (element is null || element is ElementType || (element is View && !copyableView) || element.OwnerViewId != ElementId.InvalidElementId)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "One of 'ids' is not a model element, legend or drafting view of the source document.",
                    "Pass ids of the source document (not this one); other views, types and view-specific elements cannot be copied this way.",
                    ErrorDetails.Technical(("id", id.ToString(CultureInfo.InvariantCulture))));
            }

            elements.Add(element);
        }

        if (elements.Any(static e => e is View))
        {
            if (request.LinkInstanceId is not null || request.Vector is not null)
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "Legend and drafting views are copied as they are, from another open project.", "Use 'sourceDocumentId' without 'vector', and copy views apart from model elements.");
            }

            return new Prepared("copy_from_document", elements) { SourceDocument = source };
        }

        if (request.Vector is not null)
        {
            Transform offset = Transform.CreateTranslation(CoordinateFrameResolver.Resolve(document, CoordinateFrames.Project).InternalToFrame.Inverse.OfVector(ReadVector(request.Vector)));
            transform = offset.Multiply(transform);
        }

        return new Prepared("copy_from_document", elements) { SourceDocument = source, CopyTransform = transform };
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

        public AlignFaceSupport.Plan? FacePlan { get; init; }

        public IReadOnlyList<ElementCutSupport.Pair> Cuts { get; init; } = [];

        public List<(Wall Wall, int End, bool Allowed)> JoinChanges { get; init; } = [];

        public View? SourceView { get; init; }

        public View? TargetView { get; init; }

        public Document? SourceDocument { get; init; }

        public Transform? CopyTransform { get; init; }
    }

    private sealed class UseDestinationTypes : IDuplicateTypeNamesHandler
    {
        public DuplicateTypeAction OnDuplicateTypeNamesFound(DuplicateTypeNamesHandlerArgs args) => DuplicateTypeAction.UseDestinationTypes;
    }
}
