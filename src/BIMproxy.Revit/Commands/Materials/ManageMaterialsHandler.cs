// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Elements;
using BIMproxy.Contracts.Tools.Materials;
using BIMproxy.Core.Content;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Graphics;
using BIMproxy.Core.Materials;
using BIMproxy.Core.Settings;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.Commands.Elements;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Parameters;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Materials;

/// <summary><c>manage_materials</c> (materials, Write): creates, duplicates, renames, modifies.</summary>
public sealed class ManageMaterialsHandler : RevitWriteHandler<ManageMaterialsRequest, ManageMaterialsResult>
{
    private readonly ModelTextFactory _text;
    private readonly ElementParameterResolver _resolver;

    /// <summary>Initializes a new instance.</summary>
    public ManageMaterialsHandler(ToolHandlerServices services, ModelTextFactory text, ElementParameterResolver resolver)
        : base(services)
    {
        _text = text ?? throw new ArgumentNullException(nameof(text));
        _resolver = resolver ?? throw new ArgumentNullException(nameof(resolver));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => MaterialTools.ManageMaterials;

    /// <inheritdoc />
    protected override JsonTypeInfo<ManageMaterialsRequest> RequestTypeInfo => ContractsJsonContext.Default.ManageMaterialsRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<WriteResult<ManageMaterialsResult>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseWriteResultManageMaterialsResult;

    /// <inheritdoc />
    protected override WritePlan Plan(WriteContext<ManageMaterialsRequest> context)
    {
        Document document = context.Document.Document;
        ManageMaterialsRequest request = context.Request;
        switch (request.Operation)
        {
            case MaterialOperations.Create:
                _ = ReadGraphics(document, request);
                _ = MaterialSupport.ValidateName(document, request.Name, "name", null);
                return new WritePlan(1, 0, 0, DeletedElementKinds.None, "Create one material.");
            case MaterialOperations.Duplicate:
                {
                    _ = MaterialSupport.Require(document, request.MaterialId, "materialId");
                    _ = MaterialSupport.ValidateName(document, request.NewName, "newName", null);
                    return new WritePlan(1, 0, 0, DeletedElementKinds.None, "Duplicate one material.");
                }

            case MaterialOperations.Rename:
                {
                    Material material = MaterialSupport.Require(document, request.MaterialId, "materialId");
                    _ = MaterialSupport.ValidateName(document, request.NewName, "newName", material);
                    return new WritePlan(0, 1, 0, DeletedElementKinds.None, "Rename one material.");
                }

            case MaterialOperations.Modify:
                {
                    _ = MaterialSupport.Require(document, request.MaterialId, "materialId");
                    GraphicsChange graphics = ReadGraphics(document, request);
                    if (!graphics.Any)
                    {
                        throw new BimproxyException(ErrorCodes.InvalidArguments, "Nothing to modify.", "Pass at least one of color, transparency, shininess, smoothness, surfacePatternId, cutPatternId, useRenderAppearanceForShading, class.");
                    }

                    return new WritePlan(0, 1, 0, DeletedElementKinds.None, "Change the graphics of one material.");
                }

            case MaterialOperations.SetIdentity:
                {
                    List<ResolvedValue> values = PrepareValues(document, request, out _);
                    return new WritePlan(0, 1, 0, DeletedElementKinds.None, string.Format(CultureInfo.InvariantCulture, "Set {0} identity parameter(s).", values.Count));
                }

            case MaterialOperations.SetAssets:
                {
                    AssetPlan plan = PrepareAssets(document, request);
                    return new WritePlan(plan.CreatedAssets, 1, 0, DeletedElementKinds.None, "Change the assets of one material.");
                }

            case MaterialOperations.SetAppearance:
                {
                    AllowedFolders folders = Folders();
                    AppearancePlan plan = MaterialAppearanceEditor.Prepare(document, request, folders, new MaterialAssetReader(document, _text, folders), context.Egress);
                    return new WritePlan(plan.Shared ? 1 : 0, 1, 0, DeletedElementKinds.None, plan.Shared ? "Edit a copy of the shared appearance asset of one material." : "Edit the appearance asset of one material.");
                }

            case MaterialOperations.Delete:
                {
                    DeletePlan plan = PrepareDelete(document, request);
                    return new WritePlan(
                        0,
                        0,
                        plan.Materials.Count,
                        DeletedElementKinds.None,
                        string.Format(CultureInfo.InvariantCulture, "Delete {0} material(s), {1} still used.", plan.Materials.Count, plan.UsedCount),
                        AlwaysConfirm: plan.UsedCount > 0);
                }

            default:
                throw UnknownOperation();
        }
    }

    /// <inheritdoc />
    protected override ManageMaterialsResult Apply(WriteContext<ManageMaterialsRequest> context)
    {
        Document document = context.Document.Document;
        ManageMaterialsRequest request = context.Request;
        try
        {
            return request.Operation switch
            {
                MaterialOperations.Create => ApplyCreate(context, document, request),
                MaterialOperations.Duplicate => ApplyDuplicate(context, document, request),
                MaterialOperations.Rename => ApplyRename(context, document, request),
                MaterialOperations.Modify => ApplyModify(context, document, request),
                MaterialOperations.SetIdentity => ApplyIdentity(context, document, request),
                MaterialOperations.SetAssets => ApplyAssets(context, document, request),
                MaterialOperations.SetAppearance => ApplyAppearance(context, document, request),
                MaterialOperations.Delete => ApplyDelete(context, document, request),
                _ => throw UnknownOperation(),
            };
        }
        catch (Autodesk.Revit.Exceptions.ArgumentException ex)
        {
            throw Refused(request.Operation, ex);
        }
        catch (Autodesk.Revit.Exceptions.InvalidOperationException ex)
        {
            throw Refused(request.Operation, ex);
        }
    }

    /// <inheritdoc />
    protected override UndoAvailability BuildUndoHook(WriteContext<ManageMaterialsRequest> context, WriteChangeSnapshot changes) =>
        !context.IsDryRun && context.Request.Operation == MaterialOperations.Delete
            ? UndoAvailability.Unavailable(DeleteElementsHandler.DeletionsUndoReason)
            : base.BuildUndoHook(context, changes);

    private static BimproxyException UnknownOperation() =>
        new(ErrorCodes.InvalidArguments, "Unknown operation.", "Use create, duplicate, rename, modify, set_identity, set_assets, set_appearance or delete.");

    private static BimproxyException Refused(string operation, Exception ex) =>
        new(
            ErrorCodes.InvalidArguments,
            "Revit refused to " + operation.Replace('_', ' ') + " the material: " + RevitMessage.Of(ex),
            "Check the values: a pattern must be a valid fill pattern (a drafting pattern for cuts), names must be unique, and an asset may not accept the value.",
            ex);

    private ManageMaterialsResult ApplyCreate(WriteContext<ManageMaterialsRequest> context, Document document, ManageMaterialsRequest request)
    {
        GraphicsChange graphics = ReadGraphics(document, request);
        string name = MaterialSupport.ValidateName(document, request.Name, "name", null);
        Material created = context.Transaction("BIMproxy: create material", () =>
        {
            var material = (Material)document.GetElement(Material.Create(document, name));
            context.RecordCreated(material);
            _ = ApplyGraphics(context, material, graphics, recordUndo: false);
            return material;
        });

        return Result(document, MaterialOperations.Create, [created], 0, 0);
    }

    private ManageMaterialsResult ApplyDuplicate(WriteContext<ManageMaterialsRequest> context, Document document, ManageMaterialsRequest request)
    {
        Material source = MaterialSupport.Require(document, request.MaterialId, "materialId");
        string name = MaterialSupport.ValidateName(document, request.NewName, "newName", null);
        Material copy = context.Transaction("BIMproxy: duplicate material", () =>
        {
            Material? duplicate = source.Duplicate(name);
            if (duplicate is null)
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "Revit could not duplicate this material.", "Duplicate it in Revit, or create a new material.");
            }

            context.RecordCreated(duplicate);
            return duplicate;
        });

        return Result(document, MaterialOperations.Duplicate, [copy], 0, 0);
    }

    private ManageMaterialsResult ApplyRename(WriteContext<ManageMaterialsRequest> context, Document document, ManageMaterialsRequest request)
    {
        Material material = MaterialSupport.Require(document, request.MaterialId, "materialId");
        string name = MaterialSupport.ValidateName(document, request.NewName, "newName", material);
        int changed = 0;
        context.Transaction("BIMproxy: rename material", () =>
        {
            string before = material.Name;
            if (!string.Equals(before, name, StringComparison.Ordinal))
            {
                context.RecordUndoElementName(material);
                material.Name = name;
                context.RecordModified(material);
                context.RecordChange(
                    material.Id,
                    "name",
                    ParameterData.FromText(_text.Create(before, DataClass.FreeText)),
                    ParameterData.FromText(_text.Create(material.Name, DataClass.FreeText)));
                changed = 1;
            }
        });

        return Result(document, MaterialOperations.Rename, [material], changed, 0);
    }

    private ManageMaterialsResult ApplyModify(WriteContext<ManageMaterialsRequest> context, Document document, ManageMaterialsRequest request)
    {
        Material material = MaterialSupport.Require(document, request.MaterialId, "materialId");
        GraphicsChange graphics = ReadGraphics(document, request);
        int changed = context.Transaction("BIMproxy: modify material", () => ApplyGraphics(context, material, graphics, recordUndo: true));
        return Result(document, MaterialOperations.Modify, [material], changed, 0);
    }

    private ManageMaterialsResult ApplyIdentity(WriteContext<ManageMaterialsRequest> context, Document document, ManageMaterialsRequest request)
    {
        List<ResolvedValue> values = PrepareValues(document, request, out Material material);
        int applied = 0;
        context.Transaction("BIMproxy: set material identity", () =>
        {
            foreach (ResolvedValue value in values)
            {
                Parameter parameter = value.Slot.Parameter;
                if (SetParametersHandler.IsAlreadyEqual(parameter, value.Converted))
                {
                    continue;
                }

                ParameterData? before = Describe(parameter);
                context.RecordUndoParameter(material, parameter, value.Slot.CanonicalId, isTypeParameter: false);
                SetParametersHandler.ApplyValue(parameter, value.Converted, value.Slot.CanonicalId, RevitElements.ToInt64(material.Id));
                context.RecordModified(material);
                context.RecordChange(material.Id, value.Slot.CanonicalId, before, Describe(parameter));
                applied++;
            }
        });

        return Result(document, MaterialOperations.SetIdentity, [material], applied, 0);
    }

    private ManageMaterialsResult ApplyAssets(WriteContext<ManageMaterialsRequest> context, Document document, ManageMaterialsRequest request)
    {
        AssetPlan plan = PrepareAssets(document, request);
        int changed = 0;
        context.Transaction("BIMproxy: set material assets", () =>
        {
            if (plan.Source is { } source)
            {
                foreach (string aspect in plan.Aspects)
                {
                    changed += CopyAspect(context, plan.Material, source, aspect);
                }
            }

            if (plan.ThermalValues.Count > 0)
            {
                changed += EditAsset(context, document, plan.Material, MaterialAspect.Thermal, plan.Thermal, plan.ThermalValues, plan.StructuralClass);
            }

            if (plan.StructuralValues.Count > 0)
            {
                changed += EditAsset(context, document, plan.Material, MaterialAspect.Structural, plan.Structural, plan.StructuralValues, plan.StructuralClass);
            }
        });

        return Result(document, MaterialOperations.SetAssets, [plan.Material], changed, 0);
    }

    private ManageMaterialsResult ApplyAppearance(WriteContext<ManageMaterialsRequest> context, Document document, ManageMaterialsRequest request)
    {
        AllowedFolders folders = Folders();
        AppearancePlan plan = MaterialAppearanceEditor.Prepare(document, request, folders, new MaterialAssetReader(document, _text, folders), context.Egress);
        int changed = context.Transaction("BIMproxy: set material appearance", () =>
            MaterialAppearanceEditor.Apply(context, document, plan, folders, _text));

        // The new state, with the asset values, read after the commit.
        var reader = new MaterialAssetReader(document, _text, folders, appearanceProperties: true);
        return new ManageMaterialsResult(
            MaterialOperations.SetAppearance,
            [MaterialSupport.ToInfo(document, plan.Material, _text, reader)],
            changed,
            0);
    }

    private AllowedFolders Folders() => new(Services.Settings.Current.EffectiveFiles);

    private ManageMaterialsResult ApplyDelete(WriteContext<ManageMaterialsRequest> context, Document document, ManageMaterialsRequest request)
    {
        DeletePlan plan = PrepareDelete(document, request);
        List<MaterialInfo> infos = plan.Materials.Select(m => MaterialSupport.ToInfo(document, m, _text)).ToList();
        int deleted = context.Transaction("BIMproxy: delete materials", () =>
            document.Delete(plan.Materials.Select(m => m.Id).ToList()).Count);
        return new ManageMaterialsResult(MaterialOperations.Delete, infos, 0, deleted);
    }

    private ManageMaterialsResult Result(Document document, string operation, IReadOnlyList<Material> materials, int changed, int deleted) =>
        new(operation, materials.Select(m => MaterialSupport.ToInfo(document, m, _text)).ToList(), changed, deleted);

    private static GraphicsChange ReadGraphics(Document document, ManageMaterialsRequest request)
    {
        HexColor? color = request.Color is null ? null : HexColor.Parse(request.Color, "color");
        CheckRange(request.Transparency, 0, 100, "transparency");
        CheckRange(request.Shininess, 0, 128, "shininess");
        CheckRange(request.Smoothness, 0, 100, "smoothness");
        CheckPattern(document, request.SurfacePatternId, "surfacePatternId");
        CheckPattern(document, request.CutPatternId, "cutPatternId");
        return new GraphicsChange(
            color,
            request.Transparency,
            request.Shininess,
            request.Smoothness,
            request.SurfacePatternId,
            request.CutPatternId,
            request.UseRenderAppearanceForShading,
            request.Class);
    }

    private static void CheckRange(int? value, int min, int max, string argument)
    {
        if (value is { } v && (v < min || v > max))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                string.Format(CultureInfo.InvariantCulture, "'{0}' must be a whole number between {1} and {2}.", argument, min, max),
                "Pass a value in range.");
        }
    }

    private static void CheckPattern(Document document, long? id, string argument)
    {
        if (id is { } value && value >= 0 && document.GetElement(new ElementId(value)) is not FillPatternElement)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'" + argument + "' is not a fill pattern of this document.",
                "Pass the id of a fill pattern, or -1 for none.");
        }
    }

    private int ApplyGraphics(WriteContext<ManageMaterialsRequest> context, Material material, GraphicsChange graphics, bool recordUndo)
    {
        int changed = 0;
        if (graphics.Color is { } color)
        {
            var target = new Color(color.Red, color.Green, color.Blue);
            int before = MaterialSupport.PackColor(material.Color);
            if (before != MaterialSupport.PackColor(target))
            {
                string beforeText = MaterialSupport.ToHex(material.Color);
                Track(context, material, MaterialSupport.KeyColor, recordUndo, intBefore: before, textBefore: beforeText, textAfter: color.ToString());
                material.Color = target;
                changed++;
            }
        }

        if (graphics.Transparency is { } transparency && transparency != material.Transparency)
        {
            Track(context, material, MaterialSupport.KeyTransparency, recordUndo, intBefore: material.Transparency, textBefore: Text(material.Transparency), textAfter: Text(transparency));
            material.Transparency = transparency;
            changed++;
        }

        if (graphics.Shininess is { } shininess && shininess != material.Shininess)
        {
            Track(context, material, MaterialSupport.KeyShininess, recordUndo, intBefore: material.Shininess, textBefore: Text(material.Shininess), textAfter: Text(shininess));
            material.Shininess = shininess;
            changed++;
        }

        if (graphics.Smoothness is { } smoothness && smoothness != material.Smoothness)
        {
            Track(context, material, MaterialSupport.KeySmoothness, recordUndo, intBefore: material.Smoothness, textBefore: Text(material.Smoothness), textAfter: Text(smoothness));
            material.Smoothness = smoothness;
            changed++;
        }

        if (graphics.UseRender is { } useRender && useRender != material.UseRenderAppearanceForShading)
        {
            Track(context, material, MaterialSupport.KeyUseRender, recordUndo, intBefore: material.UseRenderAppearanceForShading ? 1 : 0, textBefore: Text(material.UseRenderAppearanceForShading ? 1 : 0), textAfter: Text(useRender ? 1 : 0));
            material.UseRenderAppearanceForShading = useRender;
            changed++;
        }

        if (graphics.Class is { } materialClass && !string.Equals(materialClass, material.MaterialClass, StringComparison.Ordinal))
        {
            Track(context, material, MaterialSupport.KeyClass, recordUndo, stringBefore: material.MaterialClass ?? string.Empty, textBefore: material.MaterialClass ?? string.Empty, textAfter: materialClass);
            material.MaterialClass = materialClass;
            changed++;
        }

        if (graphics.SurfacePattern is { } surface)
        {
            long before = MaterialSupport.IdOrNull(material.SurfaceForegroundPatternId) ?? -1;
            long after = surface < 0 ? -1 : surface;
            if (before != after)
            {
                Track(context, material, MaterialSupport.KeySurfacePattern, recordUndo, idBefore: before, textBefore: Text(before), textAfter: Text(after));
                material.SurfaceForegroundPatternId = MaterialSupport.ToId(after);
                changed++;
            }
        }

        if (graphics.CutPattern is { } cut)
        {
            long before = MaterialSupport.IdOrNull(material.CutForegroundPatternId) ?? -1;
            long after = cut < 0 ? -1 : cut;
            if (before != after)
            {
                Track(context, material, MaterialSupport.KeyCutPattern, recordUndo, idBefore: before, textBefore: Text(before), textAfter: Text(after));
                material.CutForegroundPatternId = MaterialSupport.ToId(after);
                changed++;
            }
        }

        return changed;
    }

    private void Track(
        WriteContext<ManageMaterialsRequest> context,
        Element element,
        string key,
        bool recordUndo,
        int? intBefore = null,
        string? stringBefore = null,
        long? idBefore = null,
        string textBefore = "",
        string textAfter = "")
    {
        if (recordUndo)
        {
            context.RecordUndoOperation(new UndoOperation(
                RevitElements.ToInt64(element.Id),
                element.UniqueId,
                UndoOperationKind.RestoreMaterial,
                ParameterKey: key,
                StringValue: stringBefore,
                IntValue: intBefore,
                ElementIdValue: idBefore));
        }

        context.RecordModified(element);
        context.RecordChange(
            element.Id,
            key,
            ParameterData.FromText(_text.Create(textBefore, DataClass.Technical)),
            ParameterData.FromText(_text.Create(textAfter, DataClass.Technical)));
    }

    private static string Text(long value) => value.ToString(CultureInfo.InvariantCulture);

    private List<ResolvedValue> PrepareValues(Document document, ManageMaterialsRequest request, out Material material)
    {
        material = MaterialSupport.Require(document, request.MaterialId, "materialId");
        IReadOnlyList<MaterialParameterValue> values = request.Values ?? [];
        if (values.Count is 0 or > MaterialTools.MaxIdentityValues)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'values' must hold 1 to 50 parameters.", "Pass the identity parameters to set with their values.");
        }

        var resolved = new List<ResolvedValue>(values.Count);
        foreach (MaterialParameterValue value in values)
        {
            if (string.IsNullOrWhiteSpace(value.Parameter))
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "A 'parameter' is empty.", "Pass the display name or the built-in id of the parameter.");
            }

            List<ParameterSlot> slots = _resolver.ResolveRequested(material, null, [value.Parameter]);
            ParameterSlot slot = slots.FirstOrDefault(static s => s.IsInstance) ?? slots[0];
            var input = new ParameterChangeInput
            {
                Id = RevitElements.ToInt64(material.Id),
                Parameter = value.Parameter,
                Value = value.Value,
                Unit = value.Unit,
            };
            ConvertedParameterValue converted = SetParametersHandler.ConvertForParameter(document, input, slot, value.Unit?.Trim());
            resolved.Add(new ResolvedValue(slot, converted));
        }

        return resolved;
    }

    private ParameterData? Describe(Parameter parameter)
    {
        string? display = parameter.StorageType == StorageType.String ? parameter.AsString() : parameter.AsValueString();
        return display is null ? null : ParameterData.FromText(_text.Create(display, DataClass.FreeText));
    }

    private static AssetPlan PrepareAssets(Document document, ManageMaterialsRequest request)
    {
        Material material = MaterialSupport.Require(document, request.MaterialId, "materialId");
        bool anyValue = request.ThermalConductivity is not null
            || request.SpecificHeat is not null
            || request.ThermalDensity is not null
            || request.Emissivity is not null
            || request.StructuralDensity is not null
            || request.AssetValues is { Count: > 0 };

        Material? source = null;
        var aspects = new List<string>();
        if (request.FromMaterialId is not null)
        {
            if (anyValue)
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "Give either 'fromMaterialId' or asset values, not both.", "Copy the assets first, then call set_assets again with the values (with 'duplicateAsset' true when other materials share the asset).");
            }

            source = MaterialSupport.Require(document, request.FromMaterialId, "fromMaterialId");
            if (source.Id == material.Id)
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "'fromMaterialId' is the material itself.", "Pass another material.");
            }

            foreach (string aspect in request.Aspects is { Count: > 0 } requested ? requested : new[] { MaterialAspects.Appearance, MaterialAspects.Thermal, MaterialAspects.Structural })
            {
                string key = (aspect ?? string.Empty).Trim().ToLowerInvariant();
                if (key is not (MaterialAspects.Appearance or MaterialAspects.Thermal or MaterialAspects.Structural))
                {
                    throw new BimproxyException(ErrorCodes.InvalidArguments, "Unknown aspect.", "Use appearance, thermal or structural.");
                }

                if (!aspects.Contains(key))
                {
                    aspects.Add(key);
                }
            }
        }
        else if (!anyValue)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "Nothing to set.", "Pass 'fromMaterialId' to share assets, or thermal/structural values to edit the assets of the material.");
        }

        var thermalValues = new List<AssetValue>();
        AddValue(thermalValues, MaterialSupport.KeyConductivity, request.ThermalConductivity, MaterialAssetUnits.ConductivityToInternal, "thermalConductivity", double.MaxValue);
        AddValue(thermalValues, MaterialSupport.KeySpecificHeat, request.SpecificHeat, MaterialAssetUnits.SpecificHeatToInternal, "specificHeat", double.MaxValue);
        AddValue(thermalValues, MaterialSupport.KeyThermalDensity, request.ThermalDensity, MaterialAssetUnits.DensityToInternal, "thermalDensity", double.MaxValue);
        AddValue(thermalValues, MaterialSupport.KeyEmissivity, request.Emissivity, static v => v, "emissivity", 1);
        var structuralValues = new List<AssetValue>();
        AddValue(structuralValues, MaterialSupport.KeyStructuralDensity, request.StructuralDensity, MaterialAssetUnits.DensityToInternal, "structuralDensity", double.MaxValue);
        AddNamedValues(request.AssetValues, thermalValues, structuralValues);

        bool duplicate = request.DuplicateAsset == true;
        int created = 0;
        PropertySetElement? thermal = null;
        bool thermalShared = false;
        if (thermalValues.Count > 0)
        {
            thermal = document.GetElement(material.ThermalAssetId) as PropertySetElement;
            thermalShared = thermal is not null && IsShared(document, material, thermal, MaterialAspect.Thermal);
            RefuseShared(thermalShared, duplicate, "thermal");
            created++;
        }

        PropertySetElement? structural = null;
        StructuralAssetClass structuralClass = StructuralAssetClass.Generic;
        bool structuralShared = false;
        if (structuralValues.Count > 0)
        {
            structural = document.GetElement(material.StructuralAssetId) as PropertySetElement;
            structuralClass = structural is null ? ParseStructuralClass(request.StructuralClass) : structural.GetStructuralAsset().StructuralAssetClass;
            CheckStructuralValues(structural?.GetStructuralAsset(), structuralClass, structuralValues);
            structuralShared = structural is not null && IsShared(document, material, structural, MaterialAspect.Structural);
            RefuseShared(structuralShared, duplicate, "structural");
            created++;
        }

        return new AssetPlan(material, source, aspects, thermal, thermalShared, thermalValues, structural, structuralShared, structuralValues, created, structuralClass);
    }

    private static void AddValue(List<AssetValue> list, string key, double? value, Func<double, double> toInternal, string argument, double max)
    {
        if (value is not { } v)
        {
            return;
        }

        if (double.IsNaN(v) || v < 0 || v > max)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'" + argument + "' is out of range.",
                max < double.MaxValue ? "Pass a number between 0 and " + max.ToString(CultureInfo.InvariantCulture) + "." : "Pass a non-negative number in the unit given in the argument description.");
        }

        list.Add(new AssetValue(key, toInternal(v), argument));
    }

    private static void AddNamedValues(IReadOnlyList<AssetValueEdit>? edits, List<AssetValue> thermal, List<AssetValue> structural)
    {
        foreach (AssetValueEdit edit in edits ?? [])
        {
            if (thermal.Concat(structural).Any(v => v.Name == edit.Name))
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "A value is given twice.", "Give each asset value once.");
            }

            switch (edit.Name)
            {
                case "transmitsLight":
                    if (edit.Value.ValueKind is not (System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False))
                    {
                        throw new BimproxyException(ErrorCodes.InvalidArguments, "'transmitsLight' must be true or false.", "Pass a boolean.");
                    }

                    thermal.Add(new AssetValue(MaterialSupport.KeyTransmitsLight, edit.Value.GetBoolean() ? 1 : 0, edit.Name));
                    break;
                case "reflectivity":
                    AddValue(thermal, MaterialSupport.KeyReflectivity, Number(edit), static v => v, edit.Name, 1);
                    break;
                case "porosity":
                    AddValue(thermal, MaterialSupport.KeyPorosity, Number(edit), static v => v, edit.Name, 1);
                    break;
                case "youngModulus":
                    AddValue(structural, MaterialSupport.KeyYoung, Number(edit), MaterialAssetUnits.StressToInternal, edit.Name, double.MaxValue);
                    break;
                case "shearModulus":
                    AddValue(structural, MaterialSupport.KeyShear, Number(edit), MaterialAssetUnits.StressToInternal, edit.Name, double.MaxValue);
                    break;
                case "poissonRatio":
                    AddValue(structural, MaterialSupport.KeyPoisson, Number(edit), static v => v, edit.Name, 0.5);
                    break;
                case "thermalExpansion":
                    AddValue(structural, MaterialSupport.KeyExpansion, Number(edit), static v => v, edit.Name, double.MaxValue);
                    break;
                case "minimumYieldStress":
                    AddValue(structural, MaterialSupport.KeyYield, Number(edit), MaterialAssetUnits.StressToInternal, edit.Name, double.MaxValue);
                    break;
                case "minimumTensileStrength":
                    AddValue(structural, MaterialSupport.KeyTensile, Number(edit), MaterialAssetUnits.StressToInternal, edit.Name, double.MaxValue);
                    break;
                case "concreteCompression":
                    AddValue(structural, MaterialSupport.KeyConcrete, Number(edit), MaterialAssetUnits.StressToInternal, edit.Name, double.MaxValue);
                    break;
                default:
                    throw new BimproxyException(
                        ErrorCodes.InvalidArguments,
                        "Unknown asset value '" + edit.Name + "'.",
                        "Use reflectivity, porosity, transmitsLight, youngModulus, shearModulus, poissonRatio, thermalExpansion, minimumYieldStress, minimumTensileStrength or concreteCompression.");
            }
        }
    }

    private static double? Number(AssetValueEdit edit) =>
        edit.Value.ValueKind == System.Text.Json.JsonValueKind.Number && edit.Value.TryGetDouble(out double number)
            ? number
            : throw new BimproxyException(ErrorCodes.InvalidArguments, "'" + edit.Name + "' must be a number.", "Pass a number in the unit given in the argument description.");

    private static StructuralAssetClass ParseStructuralClass(string? name) => name switch
    {
        "metal" => StructuralAssetClass.Metal,
        "concrete" => StructuralAssetClass.Concrete,
        "basic" => StructuralAssetClass.Basic,
        _ => StructuralAssetClass.Generic,
    };

    private static void CheckStructuralValues(StructuralAsset? existing, StructuralAssetClass assetClass, IReadOnlyList<AssetValue> values)
    {
        foreach (AssetValue value in values)
        {
            bool metalOrGeneric = assetClass is StructuralAssetClass.Metal or StructuralAssetClass.Generic;
            if (value.Key is MaterialSupport.KeyYield or MaterialSupport.KeyTensile && !metalOrGeneric)
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "Yield stress and tensile strength belong to metal and generic structural assets.", "Use this value on a metal or generic asset, or change the asset first.");
            }

            if (value.Key == MaterialSupport.KeyConcrete && assetClass != StructuralAssetClass.Concrete)
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "The compressive strength belongs to concrete structural assets.", "Use it on a concrete asset ('structuralClass' 'concrete' when the material has none).");
            }

            if (value.Key is MaterialSupport.KeyYoung or MaterialSupport.KeyPoisson or MaterialSupport.KeyShear or MaterialSupport.KeyExpansion
                && existing is not null && existing.Behavior != StructuralBehavior.Isotropic)
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "This structural asset is not isotropic: one value cannot set its three directions.", "Edit the directions in Revit, or copy an isotropic asset from another material.");
            }
        }
    }

    private static void RefuseShared(bool shared, bool duplicate, string aspect)
    {
        if (shared && !duplicate)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "The " + aspect + " asset of this material is shared with other materials.",
                "Pass 'duplicateAsset': true to edit a copy for this material only, or edit the other materials too in Revit.");
        }
    }

    private static bool IsShared(Document document, Material material, PropertySetElement propertySet, MaterialAspect aspect)
    {
        using var collector = new FilteredElementCollector(document);
        return collector
            .OfClass(typeof(Material))
            .Cast<Material>()
            .Any(m => m.Id != material.Id
                && (aspect == MaterialAspect.Thermal ? m.ThermalAssetId : m.StructuralAssetId) == propertySet.Id);
    }

    private int CopyAspect(WriteContext<ManageMaterialsRequest> context, Material target, Material source, string aspect)
    {
        ElementId from;
        ElementId current;
        string key;
        switch (aspect)
        {
            case MaterialAspects.Appearance:
                from = source.AppearanceAssetId;
                current = target.AppearanceAssetId;
                key = MaterialSupport.KeyAppearanceAsset;
                break;
            case MaterialAspects.Thermal:
                from = source.ThermalAssetId;
                current = target.ThermalAssetId;
                key = MaterialSupport.KeyThermalAsset;
                break;
            default:
                from = source.StructuralAssetId;
                current = target.StructuralAssetId;
                key = MaterialSupport.KeyStructuralAsset;
                break;
        }

        if (from == ElementId.InvalidElementId)
        {
            context.Warn("source_asset_missing", "The source material has no " + aspect + " asset: that aspect was not copied.");
            return 0;
        }

        if (from == current)
        {
            return 0;
        }

        long before = MaterialSupport.IdOrNull(current) ?? -1;
        Track(context, target, key, recordUndo: true, idBefore: before, textBefore: Text(before), textAfter: Text(RevitElements.ToInt64(from)));
        switch (aspect)
        {
            case MaterialAspects.Appearance:
                target.AppearanceAssetId = from;
                break;
            case MaterialAspects.Thermal:
                target.SetMaterialAspectByPropertySet(MaterialAspect.Thermal, from);
                break;
            default:
                target.SetMaterialAspectByPropertySet(MaterialAspect.Structural, from);
                break;
        }

        return 1;
    }

    // A new asset is made for every edit: an existing one is never written back (a set asset keeps its name, and Revit
    // wants the name of an asset to be unique). The material points to the new one; undo points it back.
    private int EditAsset(
        WriteContext<ManageMaterialsRequest> context,
        Document document,
        Material material,
        MaterialAspect aspect,
        PropertySetElement? current,
        IReadOnlyList<AssetValue> values,
        StructuralAssetClass structuralClass)
    {
        bool thermal = aspect == MaterialAspect.Thermal;
        string name = UniqueAssetName(document, material.Name, thermal ? "thermal" : "structural");
        ThermalAsset? thermalAsset = null;
        StructuralAsset? structuralAsset = null;
        if (thermal)
        {
            thermalAsset = current?.GetThermalAsset() ?? new ThermalAsset(name, ThermalMaterialType.Solid);
            thermalAsset.Name = name;
        }
        else
        {
            structuralAsset = current?.GetStructuralAsset() ?? new StructuralAsset(name, structuralClass);
            structuralAsset.Name = name;
        }

        var changes = new List<(AssetValue Value, double Before)>();
        foreach (AssetValue value in values)
        {
            double before = thermalAsset is not null ? MaterialSupport.ReadThermal(thermalAsset, value.Key) : MaterialSupport.ReadStructural(structuralAsset!, value.Key);
            if (current is not null && Math.Abs(before - value.Internal) < 1e-12)
            {
                continue;
            }

            if (thermalAsset is not null)
            {
                MaterialSupport.WriteThermal(thermalAsset, value.Key, value.Internal);
            }
            else
            {
                MaterialSupport.WriteStructural(structuralAsset!, value.Key, value.Internal);
            }

            changes.Add((value, before));
        }

        if (current is not null && changes.Count == 0)
        {
            return 0;
        }

        PropertySetElement propertySet = thermalAsset is not null
            ? PropertySetElement.Create(document, thermalAsset)
            : PropertySetElement.Create(document, structuralAsset!);
        context.RecordCreated(propertySet);
        long beforeId = current is null ? -1 : RevitElements.ToInt64(current.Id);
        string aspectKey = thermal ? MaterialSupport.KeyThermalAsset : MaterialSupport.KeyStructuralAsset;
        Track(context, material, aspectKey, recordUndo: true, idBefore: beforeId, textBefore: Text(beforeId), textAfter: Text(RevitElements.ToInt64(propertySet.Id)));
        material.SetMaterialAspectByPropertySet(aspect, propertySet.Id);
        foreach ((AssetValue value, double before) in changes)
        {
            context.RecordChange(
                propertySet.Id,
                value.Key,
                ParameterData.FromDouble(MaterialSupport.ToSi(value.Key, before)),
                ParameterData.FromDouble(MaterialSupport.ToSi(value.Key, value.Internal)));
        }

        return changes.Count + 1;
    }

    private static string UniqueAssetName(Document document, string materialName, string kind)
    {
        using var collector = new FilteredElementCollector(document);
        var names = new HashSet<string>(
            collector.OfClass(typeof(PropertySetElement)).Select(e => e.Name),
            StringComparer.OrdinalIgnoreCase);
        string baseName = materialName + " (" + kind + ")";
        string candidate = baseName;
        for (int i = 2; names.Contains(candidate); i++)
        {
            candidate = baseName + " " + i.ToString(CultureInfo.InvariantCulture);
        }

        return candidate;
    }

    private static DeletePlan PrepareDelete(Document document, ManageMaterialsRequest request)
    {
        if (request.MaterialIds is not { Count: > 0 } ids || ids.Count > MaterialTools.MaxMaterials)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'materialIds' must hold 1 to 100 material ids.", "List the materials to delete, from list_materials.");
        }

        List<Material> materials = ids.Distinct().Select(id => MaterialSupport.Require(document, id, "materialIds")).ToList();

        HashSet<ElementId> unused = document.GetUnusedElements(new HashSet<ElementId> { new ElementId(BuiltInCategory.OST_Materials) }).ToHashSet();
        int used = materials.Count(m => !unused.Contains(m.Id));
        return new DeletePlan(materials, used);
    }

    private sealed record GraphicsChange(
        HexColor? Color,
        int? Transparency,
        int? Shininess,
        int? Smoothness,
        long? SurfacePattern,
        long? CutPattern,
        bool? UseRender,
        string? Class)
    {
        public bool Any =>
            Color is not null || Transparency is not null || Shininess is not null || Smoothness is not null
            || SurfacePattern is not null || CutPattern is not null || UseRender is not null || Class is not null;
    }

    private sealed record ResolvedValue(ParameterSlot Slot, ConvertedParameterValue Converted);

    private sealed record AssetValue(string Key, double Internal, string Name);

    private sealed record AssetPlan(
        Material Material,
        Material? Source,
        IReadOnlyList<string> Aspects,
        PropertySetElement? Thermal,
        bool ThermalShared,
        IReadOnlyList<AssetValue> ThermalValues,
        PropertySetElement? Structural,
        bool StructuralShared,
        IReadOnlyList<AssetValue> StructuralValues,
        int CreatedAssets,
        StructuralAssetClass StructuralClass);

    private sealed record DeletePlan(IReadOnlyList<Material> Materials, int UsedCount);
}
