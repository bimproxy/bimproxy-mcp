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
using BIMproxy.Contracts.Tools.Materials;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Privacy;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Parameters;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Materials;

/// <summary>
/// <c>assign_material</c> (materials, Write): sets the material of elements or types by parameter, by layer of the compound
/// structure of a wall, floor, roof or ceiling type, or by painting one face. Parameters are restored with the existing
/// parameter undo; layers and paint are restored with <see cref="UndoOperationKind.RestoreMaterial"/>.
/// </summary>
public sealed class AssignMaterialHandler : RevitWriteHandler<AssignMaterialRequest, AssignMaterialResult>
{
    private const string DefaultParameter = "MATERIAL_ID_PARAM";
    private const string ModeParameter = "parameter";
    private const string ModeLayer = "layer";
    private const string ModePaint = "paint";

    private readonly ElementParameterResolver _resolver;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    /// <param name="resolver">Element parameter resolver.</param>
    public AssignMaterialHandler(ToolHandlerServices services, ElementParameterResolver resolver)
        : base(services)
    {
        _resolver = resolver ?? throw new ArgumentNullException(nameof(resolver));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => MaterialTools.AssignMaterial;

    /// <inheritdoc />
    protected override JsonTypeInfo<AssignMaterialRequest> RequestTypeInfo => ContractsJsonContext.Default.AssignMaterialRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<WriteResult<AssignMaterialResult>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseWriteResultAssignMaterialResult;

    /// <inheritdoc />
    protected override WritePlan Plan(WriteContext<AssignMaterialRequest> context)
    {
        Prepared prepared = Prepare(context.Document.Document, context.Request);
        int modify = prepared.Mode switch
        {
            ModeLayer => prepared.Types.Count + prepared.Types.Sum(t => t.Instances),
            ModeParameter => prepared.Parameters.Count + prepared.Parameters.Where(p => p.IsType).Sum(p => p.Instances),
            _ => prepared.Elements.Count,
        };
        return new WritePlan(
            0,
            modify,
            0,
            DeletedElementKinds.None,
            string.Format(CultureInfo.InvariantCulture, "Assign a material to {0} target(s) by {1}.", modify, prepared.Mode));
    }

    /// <inheritdoc />
    protected override AssignMaterialResult Apply(WriteContext<AssignMaterialRequest> context)
    {
        Document document = context.Document.Document;
        Prepared prepared = Prepare(document, context.Request);
        var changed = new List<ElementRef>();
        int unchanged = 0;
        int affected = 0;
        try
        {
            context.Transaction("BIMproxy: assign material", () =>
            {
                switch (prepared.Mode)
                {
                    case ModeParameter:
                        unchanged = ApplyParameters(context, document, prepared, changed);
                        break;
                    case ModeLayer:
                        (unchanged, affected) = ApplyLayers(context, prepared, changed);
                        break;
                    default:
                        unchanged = ApplyPaint(context, document, prepared, changed);
                        break;
                }
            });
        }
        catch (Autodesk.Revit.Exceptions.ArgumentException ex)
        {
            throw Refused(prepared.Mode, ex);
        }
        catch (Autodesk.Revit.Exceptions.InvalidOperationException ex)
        {
            throw Refused(prepared.Mode, ex);
        }

        return new AssignMaterialResult(prepared.Mode, changed, affected, unchanged);
    }

    private static BimproxyException Refused(string mode, Exception ex) =>
        new(
            ErrorCodes.InvalidArguments,
            "Revit refused to assign the material (" + mode + ").",
            "Check that the element accepts a material there: a face that can be painted, a layer of a compound type, or a material parameter that is not driven by a formula.",
            ex);

    private static int ApplyParameters(WriteContext<AssignMaterialRequest> context, Document document, Prepared prepared, List<ElementRef> changed)
    {
        int unchanged = 0;
        ElementId target = MaterialSupport.ToId(prepared.MaterialId);
        foreach (ParameterTarget item in prepared.Parameters)
        {
            Parameter parameter = item.Slot.Parameter;
            ElementId before = parameter.AsElementId();
            if (before == target)
            {
                unchanged++;
                continue;
            }

            context.RecordUndoParameter(item.Element, parameter, item.Slot.CanonicalId, item.IsType);
            if (!parameter.Set(target))
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "Revit refused to assign the material to parameter '" + item.Slot.CanonicalId + "'.",
                    "Check that the parameter takes a material and is not driven by a formula or a constraint.");
            }

            context.RecordModified(item.Element);
            context.RecordChange(item.Element.Id, item.Slot.CanonicalId, ElementData(document, before), ElementData(document, target));
            changed.Add(RevitElements.ToRef(item.Element));
        }

        return unchanged;
    }

    private static (int Unchanged, int Affected) ApplyLayers(WriteContext<AssignMaterialRequest> context, Prepared prepared, List<ElementRef> changed)
    {
        int unchanged = 0;
        int affected = 0;
        ElementId target = MaterialSupport.ToId(prepared.MaterialId);
        int index = prepared.LayerIndex;
        foreach (LayerTarget item in prepared.Types)
        {
            CompoundStructure structure = item.Type.GetCompoundStructure();
            ElementId before = structure.GetMaterialId(index);
            if (before == target)
            {
                unchanged++;
                continue;
            }

            context.RecordUndoOperation(new UndoOperation(
                RevitElements.ToInt64(item.Type.Id),
                item.Type.UniqueId,
                UndoOperationKind.RestoreMaterial,
                ParameterKey: MaterialSupport.LayerPrefix + index.ToString(CultureInfo.InvariantCulture),
                ValueKind: UndoValueKind.ElementId,
                ElementIdValue: RevitElements.ToInt64(before)));

            // CompoundStructure.SetMaterialId and HostObjAttributes.SetCompoundStructure: no <since> tag in the reference (old API).
            structure.SetMaterialId(index, target);
            item.Type.SetCompoundStructure(structure);
            context.RecordModified(item.Type);
            context.RecordChange(
                item.Type.Id,
                MaterialSupport.LayerPrefix + index.ToString(CultureInfo.InvariantCulture),
                ElementData(item.Type.Document, before),
                ElementData(item.Type.Document, target));
            changed.Add(RevitElements.ToRef(item.Type));
            affected += item.Instances;
        }

        return (unchanged, affected);
    }

    private static int ApplyPaint(WriteContext<AssignMaterialRequest> context, Document document, Prepared prepared, List<ElementRef> changed)
    {
        int unchanged = 0;
        int index = prepared.FaceIndex;
        bool clear = prepared.MaterialId < 0;
        ElementId target = MaterialSupport.ToId(prepared.MaterialId);
        foreach (Element element in prepared.Elements)
        {
            Face face = MaterialSupport.FacesOf(element)[index];

            // Document.IsPainted, GetPaintedMaterial, Paint, RemovePaint: since Revit 2014.
            ElementId before = document.IsPainted(element.Id, face) ? document.GetPaintedMaterial(element.Id, face) : ElementId.InvalidElementId;
            if (before == target)
            {
                unchanged++;
                continue;
            }

            context.RecordUndoOperation(new UndoOperation(
                RevitElements.ToInt64(element.Id),
                element.UniqueId,
                UndoOperationKind.RestoreMaterial,
                ParameterKey: MaterialSupport.PaintPrefix + index.ToString(CultureInfo.InvariantCulture),
                ValueKind: UndoValueKind.ElementId,
                ElementIdValue: RevitElements.ToInt64(before)));
            if (clear)
            {
                document.RemovePaint(element.Id, face);
            }
            else
            {
                document.Paint(element.Id, face, target);
            }

            context.RecordModified(element);
            context.RecordChange(
                element.Id,
                MaterialSupport.PaintPrefix + index.ToString(CultureInfo.InvariantCulture),
                ElementData(document, before),
                ElementData(document, target));
            changed.Add(RevitElements.ToRef(element));
        }

        return unchanged;
    }

    private static ParameterData? ElementData(Document document, ElementId id) =>
        id == ElementId.InvalidElementId || document.GetElement(id) is not { } element
            ? null
            : ParameterData.FromElement(RevitElements.ToRef(element));

    private Prepared Prepare(Document document, AssignMaterialRequest request)
    {
        if (request.Ids is not { Count: > 0 } ids || ids.Count > MaterialTools.MaxAssignTargets)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'ids' must hold 1 to 200 element or type ids.", "Pass ids from query_elements or list_types.");
        }

        if (request.LayerIndex is not null && request.FaceIndex is not null)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "Give either 'layerIndex' or 'faceIndex', not both.", "Change a layer of the type, or paint a face of the element.");
        }

        long materialId = -1;
        if (request.MaterialId is { } requested && requested > 0)
        {
            materialId = RevitElements.ToInt64(MaterialSupport.Require(document, requested, "materialId").Id);
        }

        var elements = new List<Element>();
        foreach (long id in ids.Distinct())
        {
            Element? element = id > 0 ? document.GetElement(new ElementId(id)) : null;
            if (element is null)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "No element with this id exists in the document.",
                    "Verify the ids with query_elements or list_types.",
                    ErrorDetails.Technical(("elementId", id.ToString(CultureInfo.InvariantCulture))));
            }

            elements.Add(element);
        }

        if (request.LayerIndex is { } layer)
        {
            return PrepareLayers(document, elements, layer, materialId);
        }

        if (request.FaceIndex is { } face)
        {
            return PreparePaint(elements, face, materialId);
        }

        return PrepareParameters(document, elements, request.Parameter, materialId);
    }

    private Prepared PrepareParameters(Document document, List<Element> elements, string? name, long materialId)
    {
        string parameterName = string.IsNullOrWhiteSpace(name) ? DefaultParameter : name!.Trim();
        var targets = new List<ParameterTarget>(elements.Count);
        foreach (Element element in elements)
        {
            ElementType? type = element is ElementType ? null : document.GetElement(element.GetTypeId()) as ElementType;
            List<ParameterSlot> slots = _resolver.ResolveRequested(element, type, [parameterName]);
            ParameterSlot slot = slots.FirstOrDefault(static s => s.IsInstance) ?? slots[0];
            bool isType = element is ElementType || !slot.IsInstance;
            Element target = element is ElementType ? element : (slot.IsInstance ? element : type!);
            if (slot.Parameter.StorageType != StorageType.ElementId || slot.Parameter.IsReadOnly)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "Parameter '" + parameterName + "' does not take a material or is read-only.",
                    "Use a material parameter such as 'Material' (MATERIAL_ID_PARAM), or a family material parameter.");
            }

            int instances = isType && target is ElementType targetType ? CountInstances(document, targetType) : 0;
            targets.Add(new ParameterTarget(target, slot, isType, instances));
        }

        return new Prepared(ModeParameter, materialId, targets, [], [], 0, 0);
    }

    private static Prepared PrepareLayers(Document document, List<Element> elements, int layer, long materialId)
    {
        if (materialId < 0)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "A layer needs a 'materialId'.", "Pass the material of the layer (from list_materials).");
        }

        var types = new List<LayerTarget>();
        var seen = new HashSet<ElementId>();
        foreach (Element element in elements)
        {
            HostObjAttributes? type = MaterialSupport.HostTypeOf(document, element);
            CompoundStructure? structure = type?.GetCompoundStructure();
            if (type is null || structure is null)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "Element " + RevitElements.ToInt64(element.Id).ToString(CultureInfo.InvariantCulture) + " is not a wall, floor, roof or ceiling (or type) with a compound structure.",
                    "Use 'layerIndex' on walls, floors, roofs and ceilings of a basic (non-stacked, non-curtain) type.");
            }

            if (layer < 0 || layer >= structure.LayerCount)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    string.Format(CultureInfo.InvariantCulture, "'layerIndex' {0} is out of range: the type has {1} layer(s).", layer, structure.LayerCount),
                    "Use a zero-based layer index, counted from the exterior of a wall or the top of a floor, roof or ceiling.");
            }

            if (seen.Add(type.Id))
            {
                types.Add(new LayerTarget(type, CountInstances(document, type)));
            }
        }

        return new Prepared(ModeLayer, materialId, [], types, [], layer, 0);
    }

    private static Prepared PreparePaint(List<Element> elements, int face, long materialId)
    {
        foreach (Element element in elements)
        {
            if (element is ElementType)
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "'faceIndex' paints an element, not a type.", "Pass element ids, not type ids.");
            }

            int count = MaterialSupport.FacesOf(element).Count;
            if (face < 0 || face >= count)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    string.Format(CultureInfo.InvariantCulture, "'faceIndex' {0} is out of range: element {1} has {2} face(s).", face, RevitElements.ToInt64(element.Id), count),
                    "Use a zero-based face index below the number of faces.");
            }
        }

        return new Prepared(ModePaint, materialId, [], [], elements, 0, face);
    }

    private static int CountInstances(Document document, ElementType type)
    {
        using var source = new FilteredElementCollector(document);
        FilteredElementCollector collector = source.WhereElementIsNotElementType();
        if (type.Category is { } category)
        {
            collector = collector.OfCategoryId(category.Id);
        }

        return collector.Count(e => e.GetTypeId() == type.Id);
    }

    private sealed record ParameterTarget(Element Element, ParameterSlot Slot, bool IsType, int Instances);

    private sealed record LayerTarget(HostObjAttributes Type, int Instances);

    private sealed record Prepared(
        string Mode,
        long MaterialId,
        IReadOnlyList<ParameterTarget> Parameters,
        IReadOnlyList<LayerTarget> Types,
        IReadOnlyList<Element> Elements,
        int LayerIndex,
        int FaceIndex);
}
