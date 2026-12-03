// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Tools.Materials;
using BIMproxy.Core.Content;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Graphics;
using BIMproxy.Core.Materials;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.Compatibility;
using ModelText = BIMproxy.Contracts.Model.ModelText;

namespace BIMproxy.Revit.Commands.Materials;

/// <summary>Keys of <see cref="UndoOperationKind.RestoreMaterial"/> and helpers shared by the material tools.</summary>
internal static class MaterialSupport
{
    public const string KeyColor = "color";
    public const string KeyTransparency = "transparency";
    public const string KeyShininess = "shininess";
    public const string KeySmoothness = "smoothness";
    public const string KeyUseRender = "useRender";
    public const string KeyClass = "class";
    public const string KeySurfacePattern = "surfacePattern";
    public const string KeyCutPattern = "cutPattern";
    public const string KeyAppearanceAsset = "appearanceAsset";
    public const string KeyThermalAsset = "thermalAsset";
    public const string KeyStructuralAsset = "structuralAsset";
    public const string KeyConductivity = "thermal.conductivity";
    public const string KeySpecificHeat = "thermal.specificHeat";
    public const string KeyThermalDensity = "thermal.density";
    public const string KeyEmissivity = "thermal.emissivity";
    public const string KeyStructuralDensity = "structural.density";
    public const string LayerPrefix = "layer:";
    public const string PaintPrefix = "paint:";

    /// <summary>Returns the id as a 64-bit number, or null for the invalid id.</summary>
    /// <param name="id">The element id.</param>
    /// <returns>The number, or null.</returns>
    public static long? IdOrNull(ElementId? id) =>
        id is null || id == ElementId.InvalidElementId ? null : RevitElements.ToInt64(id);

    /// <summary>Builds an element id from a stored number (negative means no element).</summary>
    /// <param name="value">The number.</param>
    /// <returns>The element id.</returns>
    public static ElementId ToId(long value) => value < 0 ? ElementId.InvalidElementId : new ElementId(value);

    /// <summary>Gets a material of the document or throws an invalid-arguments error.</summary>
    /// <param name="document">Document.</param>
    /// <param name="id">Requested id.</param>
    /// <param name="argument">Argument name for the message.</param>
    /// <returns>The material.</returns>
    public static Material Require(Document document, long? id, string argument)
    {
        if (id is not { } value || value <= 0 || document.GetElement(new ElementId(value)) is not Material material)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'" + argument + "' must be the id of a material of this document.",
                "Use an id returned by list_materials.");
        }

        return material;
    }

    /// <summary>Validates a new material name: valid for Revit and not used by another material.</summary>
    /// <param name="document">Document.</param>
    /// <param name="name">Requested name.</param>
    /// <param name="argument">Argument name for the message.</param>
    /// <param name="self">The material being renamed, or null.</param>
    /// <returns>The trimmed name.</returns>
    public static string ValidateName(Document document, string? name, string argument, Material? self)
    {
        if (string.IsNullOrWhiteSpace(name) || !NamingUtils.IsValidName(name))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'" + argument + "' is missing, empty or contains characters prohibited by Revit.",
                "Give a name without the characters \\ : { } [ ] | ; < > ? ` ~.");
        }

        string trimmed = name!.Trim();
        if (self is not null && string.Equals(self.Name, trimmed, StringComparison.Ordinal))
        {
            return trimmed;
        }

        // Material.IsNameUnique: since Revit 2015.
        if (!Material.IsNameUnique(document, trimmed))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "A material already has this name.",
                "Choose a name that no other material uses (see list_materials).");
        }

        return trimmed;
    }

    /// <summary>Packs a colour into 0xRRGGBB.</summary>
    /// <param name="color">The colour, or null.</param>
    /// <returns>The packed number, or -1 for none.</returns>
    public static int PackColor(Color? color) =>
        color is null || !color.IsValid ? -1 : (color.Red << 16) | (color.Green << 8) | color.Blue;

    /// <summary>Unpacks a colour stored by <see cref="PackColor"/>.</summary>
    /// <param name="packed">Packed number.</param>
    /// <returns>The colour.</returns>
    public static Color UnpackColor(int packed) =>
        new((byte)((packed >> 16) & 0xFF), (byte)((packed >> 8) & 0xFF), (byte)(packed & 0xFF));

    /// <summary>Formats a Revit colour as '#RRGGBB'.</summary>
    /// <param name="color">The colour.</param>
    /// <returns>The text.</returns>
    public static string ToHex(Color? color) =>
        color is null || !color.IsValid ? "#000000" : new HexColor(color.Red, color.Green, color.Blue).ToString();

    /// <summary>Projects a material to its contract shape.</summary>
    /// <param name="document">Document.</param>
    /// <param name="material">The material.</param>
    /// <param name="text">Model text factory.</param>
    /// <param name="assets">Reader of the asset values, or null to leave them out.</param>
    /// <returns>The description.</returns>
    public static MaterialInfo ToInfo(Document document, Material material, ModelTextFactory text, MaterialAssetReader? assets = null)
    {
        long? surface = IdOrNull(material.SurfaceForegroundPatternId);
        long? cut = IdOrNull(material.CutForegroundPatternId);
        return new MaterialInfo(
            RevitElements.ToRef(material),
            text.Create(material.Name, DataClass.Technical),
            Optional(text, material.MaterialClass),
            Optional(text, material.MaterialCategory),
            ToHex(material.Color),
            material.Transparency,
            material.Shininess,
            material.Smoothness,
            surface,
            surface is null ? null : Optional(text, document.GetElement(material.SurfaceForegroundPatternId)?.Name),
            cut,
            cut is null ? null : Optional(text, document.GetElement(material.CutForegroundPatternId)?.Name),
            material.UseRenderAppearanceForShading,
            IdOrNull(material.AppearanceAssetId) is not null,
            IdOrNull(material.ThermalAssetId) is not null,
            IdOrNull(material.StructuralAssetId) is not null,
            assets?.Read(material));
    }

    /// <summary>Gets the compound structure host type of a target: the element itself when it is a type, else its type.</summary>
    /// <param name="document">Document.</param>
    /// <param name="element">Wall, floor, roof or ceiling, or one of their types.</param>
    /// <returns>The host type, or null when the element has none.</returns>
    public static HostObjAttributes? HostTypeOf(Document document, Element element)
    {
        if (element is HostObjAttributes self)
        {
            return self;
        }

        ElementId typeId = element.GetTypeId();
        return typeId == ElementId.InvalidElementId ? null : document.GetElement(typeId) as HostObjAttributes;
    }

    /// <summary>Lists the faces of the solids of an element, in geometry order (the numbering of <c>faceIndex</c>).</summary>
    /// <param name="element">The element.</param>
    /// <returns>The faces, with references.</returns>
    public static List<Face> FacesOf(Element element)
    {
        var faces = new List<Face>();
        var options = new Options { ComputeReferences = true, DetailLevel = ViewDetailLevel.Fine };
        GeometryElement? geometry = element.get_Geometry(options);
        if (geometry is not null)
        {
            Collect(geometry, faces);
        }

        return faces;
    }

    /// <summary>Applies one recorded inverse operation of kind <see cref="UndoOperationKind.RestoreMaterial"/>.</summary>
    /// <param name="document">Document.</param>
    /// <param name="element">Material, property set, type or painted element.</param>
    /// <param name="op">The operation.</param>
    public static void Undo(Document document, Element element, UndoOperation op)
    {
        string key = op.ParameterKey ?? string.Empty;
        try
        {
            if (element is Material material)
            {
                RestoreMaterialValue(material, key, op);
            }
            else if (element is PropertySetElement propertySet)
            {
                RestoreAssetValue(propertySet, key, op);
            }
            else if (element is AppearanceAssetElement appearance)
            {
                MaterialAppearanceEditor.Undo(document, appearance, key, op);
            }
            else if (key.StartsWith(LayerPrefix, StringComparison.Ordinal))
            {
                RestoreLayer(document, element, key, op);
            }
            else if (key.StartsWith(PaintPrefix, StringComparison.Ordinal))
            {
                RestorePaint(document, element, key, op);
            }
        }
        catch (Autodesk.Revit.Exceptions.ArgumentException ex)
        {
            throw Conflict(key, ex);
        }
        catch (Autodesk.Revit.Exceptions.InvalidOperationException ex)
        {
            throw Conflict(key, ex);
        }
    }

    private static BimproxyException Conflict(string key, Exception ex) =>
        new(
            ErrorCodes.UndoConflict,
            "Revit refused to restore the previous material value '" + key + "'.",
            UndoConflictEvaluator.CtrlZHint,
            ex);

    private static ModelText? Optional(ModelTextFactory text, string? raw) =>
        string.IsNullOrWhiteSpace(raw) ? null : text.Create(raw, DataClass.Technical);

    private static void Collect(GeometryElement geometry, List<Face> faces)
    {
        foreach (GeometryObject item in geometry)
        {
            if (item is Solid solid)
            {
                if (solid.Faces.Size > 0 && solid.Volume > 0)
                {
                    foreach (Face face in solid.Faces)
                    {
                        faces.Add(face);
                    }
                }
            }
            else if (item is GeometryInstance instance)
            {
                Collect(instance.GetInstanceGeometry(), faces);
            }
        }
    }

    private static void RestoreMaterialValue(Material material, string key, UndoOperation op)
    {
        switch (key)
        {
            case KeyColor:
                if (op.IntValue is { } packed && packed >= 0)
                {
                    material.Color = UnpackColor(packed);
                }

                break;
            case KeyTransparency:
                if (op.IntValue is { } transparency)
                {
                    material.Transparency = transparency;
                }

                break;
            case KeyShininess:
                if (op.IntValue is { } shininess)
                {
                    material.Shininess = shininess;
                }

                break;
            case KeySmoothness:
                if (op.IntValue is { } smoothness)
                {
                    material.Smoothness = smoothness;
                }

                break;
            case KeyUseRender:
                if (op.IntValue is { } useRender)
                {
                    material.UseRenderAppearanceForShading = useRender != 0;
                }

                break;
            case KeyClass:
                material.MaterialClass = op.StringValue ?? string.Empty;
                break;
            case KeySurfacePattern:
                if (op.ElementIdValue is { } surface)
                {
                    material.SurfaceForegroundPatternId = ToId(surface);
                }

                break;
            case KeyCutPattern:
                if (op.ElementIdValue is { } cut)
                {
                    material.CutForegroundPatternId = ToId(cut);
                }

                break;
            case KeyAppearanceAsset:
                if (op.ElementIdValue is { } appearance)
                {
                    material.AppearanceAssetId = ToId(appearance);
                }

                break;
            case KeyThermalAsset:
                RestoreAspect(material, MaterialAspect.Thermal, op.ElementIdValue);
                break;
            case KeyStructuralAsset:
                RestoreAspect(material, MaterialAspect.Structural, op.ElementIdValue);
                break;
        }
    }

    private static void RestoreAspect(Material material, MaterialAspect aspect, long? id)
    {
        if (id is not { } value)
        {
            return;
        }

        if (value < 0)
        {
            // Material.ClearMaterialAspect: no <since> tag in the reference (old API).
            material.ClearMaterialAspect(aspect);
        }
        else
        {
            // Material.SetMaterialAspectByPropertySet: no <since> tag in the reference (old API).
            material.SetMaterialAspectByPropertySet(aspect, new ElementId(value));
        }
    }

    private static void RestoreAssetValue(PropertySetElement propertySet, string key, UndoOperation op)
    {
        if (op.DoubleValue is not { } value)
        {
            return;
        }

        if (key.StartsWith("thermal.", StringComparison.Ordinal))
        {
            ThermalAsset asset = propertySet.GetThermalAsset();
            switch (key)
            {
                case KeyConductivity:
                    asset.ThermalConductivity = value;
                    break;
                case KeySpecificHeat:
                    asset.SpecificHeat = value;
                    break;
                case KeyThermalDensity:
                    asset.Density = value;
                    break;
                case KeyEmissivity:
                    asset.Emissivity = value;
                    break;
            }

            propertySet.SetThermalAsset(asset);
        }
        else if (key == KeyStructuralDensity)
        {
            StructuralAsset asset = propertySet.GetStructuralAsset();
            asset.Density = value;
            propertySet.SetStructuralAsset(asset);
        }
    }

    private static void RestoreLayer(Document document, Element element, string key, UndoOperation op)
    {
        HostObjAttributes? type = HostTypeOf(document, element);
        if (type is null
            || op.ElementIdValue is not { } materialId
            || !int.TryParse(key.Split(':')[1], NumberStyles.None, CultureInfo.InvariantCulture, out int index))
        {
            return;
        }

        CompoundStructure? structure = type.GetCompoundStructure();
        if (structure is null || index >= structure.LayerCount)
        {
            throw new BimproxyException(ErrorCodes.UndoConflict, "The layers of the type changed since this action.", UndoConflictEvaluator.CtrlZHint);
        }

        structure.SetMaterialId(index, ToId(materialId));
        type.SetCompoundStructure(structure);
    }

    private static void RestorePaint(Document document, Element element, string key, UndoOperation op)
    {
        if (op.ElementIdValue is not { } materialId
            || !int.TryParse(key.Split(':')[1], NumberStyles.None, CultureInfo.InvariantCulture, out int index))
        {
            return;
        }

        List<Face> faces = FacesOf(element);
        if (index >= faces.Count)
        {
            throw new BimproxyException(ErrorCodes.UndoConflict, "The geometry of the element changed since this action.", UndoConflictEvaluator.CtrlZHint);
        }

        if (materialId < 0)
        {
            // Document.RemovePaint: since Revit 2014.
            document.RemovePaint(element.Id, faces[index]);
        }
        else
        {
            // Document.Paint: since Revit 2014.
            document.Paint(element.Id, faces[index], new ElementId(materialId));
        }
    }

    /// <summary>Converts a thermal conductivity read from an asset to W/(m.K), for the change log.</summary>
    /// <param name="internalValue">Internal value.</param>
    /// <param name="key">Asset key.</param>
    /// <returns>The value in SI units.</returns>
    public static double ToSi(string key, double internalValue) => key switch
    {
        KeyConductivity => MaterialAssetUnits.ConductivityFromInternal(internalValue),
        KeySpecificHeat => MaterialAssetUnits.SpecificHeatFromInternal(internalValue),
        KeyThermalDensity or KeyStructuralDensity => MaterialAssetUnits.DensityFromInternal(internalValue),
        _ => internalValue,
    };
}
