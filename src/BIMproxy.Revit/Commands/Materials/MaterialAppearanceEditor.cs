// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Globalization;
using System.IO;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Visual;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Tools.Materials;
using BIMproxy.Core.Content;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Graphics;
using BIMproxy.Core.Materials;
using BIMproxy.Core.Privacy;
using BIMproxy.Core.Settings;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Materials;

/// <summary><c>manage_materials</c> 'set_appearance'.</summary>
internal static class MaterialAppearanceEditor
{
    public const string KeyColor = "appearance.color";
    public const string KeyTransparency = "appearance.transparency";
    public const string KeyGlossiness = "appearance.glossiness";
    public const string KeyTexture = "appearance.texture";

    private const string ImageSchema = "UnifiedBitmap";
    private const double Epsilon = 1e-9;

    private static readonly string[] ImageExtensions = [".png", ".jpg", ".jpeg", ".bmp", ".tif", ".tiff", ".tga"];

    /// <summary>Validates the request without changing the model.</summary>
    public static AppearancePlan Prepare(Document document, ManageMaterialsRequest request, AllowedFolders folders, MaterialAssetReader reader, EgressFilter egress)
    {
        Material material = MaterialSupport.Require(document, request.MaterialId, "materialId");
        HexColor? color = request.AppearanceColor is null ? null : HexColor.Parse(request.AppearanceColor, "appearanceColor");
        double? transparency = Fraction(request.AppearanceTransparency, "appearanceTransparency");
        double? glossiness = Fraction(request.Glossiness, "glossiness");
        string? texture = ResolveTexture(request, folders, egress);
        if (color is null && transparency is null && glossiness is null && texture is null)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Nothing to set.",
                "Pass at least one of appearanceColor, appearanceTransparency, glossiness, textureFolder with texturePath.");
        }

        if (document.GetElement(material.AppearanceAssetId) is not AppearanceAssetElement element)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "The material has no appearance asset to edit.",
                "Copy an appearance asset from another material first (set_assets with 'fromMaterialId' and aspects ['appearance']).");
        }

        Asset asset = element.GetRenderingAsset();
        Require(asset, color is not null || texture is not null, AppearanceProperties.Color, "colour");
        Require(asset, transparency is not null, AppearanceProperties.Transparency, "transparency");
        Require(asset, glossiness is not null, AppearanceProperties.Glossiness, "glossiness");
        if (texture is not null
            && AppearanceProperties.Find(asset, AppearanceProperties.Color) is { } colorProperty
            && AppearanceProperties.Connected(colorProperty) is { } connected
            && AppearanceProperties.Find(connected, AppearanceProperties.BitmapFile) is not AssetPropertyString)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "The colour of this appearance is not an image: its procedural texture cannot be replaced by a file.",
                "Choose a material whose colour is a plain colour or an image.");
        }

        bool shared = reader.AppearanceUsers(element.Id) > 1;
        bool duplicate = request.DuplicateIfShared != false;
        if (shared && !duplicate)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "The appearance asset of this material is shared with other materials.",
                "Omit 'duplicateIfShared' (default true) to edit a copy for this material only, or edit the other materials too in Revit.");
        }

        return new AppearancePlan(material, element, shared, color, transparency, glossiness, texture);
    }

    /// <summary>Applies a validated plan inside the open transaction of the write context.</summary>
    public static int Apply(WriteContext<ManageMaterialsRequest> context, Document document, AppearancePlan plan, AllowedFolders folders, ModelTextFactory text)
    {
        AppearanceAssetElement target = plan.Asset;
        bool fresh = false;
        int changed = 0;
        if (plan.Shared)
        {
            AppearanceAssetElement copy = plan.Asset.Duplicate(UniqueName(document, plan.Material.Name));
            context.RecordCreated(copy);
            long before = RevitElements.ToInt64(plan.Asset.Id);
            Record(context, text, plan.Material, MaterialSupport.KeyAppearanceAsset, before.ToString(CultureInfo.InvariantCulture), RevitElements.ToInt64(copy.Id).ToString(CultureInfo.InvariantCulture), new UndoOperation(
                RevitElements.ToInt64(plan.Material.Id),
                plan.Material.UniqueId,
                UndoOperationKind.RestoreMaterial,
                ParameterKey: MaterialSupport.KeyAppearanceAsset,
                ElementIdValue: before));
            plan.Material.AppearanceAssetId = copy.Id;
            context.Warn("appearance_asset_duplicated", "Other materials share this appearance asset: a copy was created for this material, the others did not change.");
            target = copy;
            fresh = true;
            changed++;
        }

        var scope = new AppearanceAssetEditScope(document);
        bool committed = false;
        try
        {
            Asset editable = scope.Start(target.Id);
            if (plan.Color is { } color)
            {
                changed += EditColor(context, text, target, editable, color, fresh);
            }

            if (plan.Transparency is { } transparency)
            {
                changed += EditNumber(context, text, target, editable, AppearanceProperties.Transparency, KeyTransparency, transparency, fresh);
            }

            if (plan.Glossiness is { } glossiness)
            {
                changed += EditNumber(context, text, target, editable, AppearanceProperties.Glossiness, KeyGlossiness, glossiness, fresh);
            }

            if (plan.TexturePath is { } texture)
            {
                changed += EditTexture(context, text, folders, target, editable, texture, fresh);
            }

            scope.Commit(false);
            committed = true;
        }
        finally
        {
            if (!committed && scope.IsActive)
            {
                scope.Cancel();
            }
        }

        return changed;
    }

    /// <summary>Applies one recorded inverse operation on an appearance asset (keys <c>appearance.*</c>).</summary>
    public static void Undo(Document document, AppearanceAssetElement element, string key, UndoOperation op)
    {
        var scope = new AppearanceAssetEditScope(document);
        bool committed = false;
        try
        {
            Asset editable = scope.Start(element.Id);
            switch (key)
            {
                case KeyColor:
                    if (op.PointA is { Length: 4 } rgba
                        && AppearanceProperties.Find(editable, AppearanceProperties.Color) is AssetPropertyDoubleArray4d colorProperty)
                    {
                        colorProperty.SetValueAsDoubles(rgba);
                    }

                    break;
                case KeyTransparency:
                    RestoreNumber(editable, AppearanceProperties.Transparency, op);
                    break;
                case KeyGlossiness:
                    RestoreNumber(editable, AppearanceProperties.Glossiness, op);
                    break;
                case KeyTexture:
                    RestoreTexture(editable, op);
                    break;
            }

            scope.Commit(false);
            committed = true;
        }
        finally
        {
            if (!committed && scope.IsActive)
            {
                scope.Cancel();
            }
        }
    }

    private static void RestoreNumber(Asset editable, string name, UndoOperation op)
    {
        if (op.DoubleValue is { } value && AppearanceProperties.Find(editable, name) is AssetPropertyDouble property)
        {
            property.Value = value;
        }
    }

    private static void RestoreTexture(Asset editable, UndoOperation op)
    {
        if (AppearanceProperties.Find(editable, AppearanceProperties.Color) is not { } colorProperty)
        {
            return;
        }

        if (op.IntValue == 1 && op.StringValue is { } path)
        {
            if (AppearanceProperties.Connected(colorProperty) is { } connected
                && AppearanceProperties.Find(connected, AppearanceProperties.BitmapFile) is AssetPropertyString file)
            {
                file.Value = path;
            }
        }
        else if (colorProperty.NumberOfConnectedProperties > 0)
        {
            colorProperty.RemoveConnectedAsset();
        }
    }

    private static int EditColor(WriteContext<ManageMaterialsRequest> context, ModelTextFactory text, AppearanceAssetElement target, Asset editable, HexColor color, bool fresh)
    {
        if (AppearanceProperties.Find(editable, AppearanceProperties.Color) is not AssetPropertyDoubleArray4d property)
        {
            return 0;
        }

        Color current = property.GetValueAsColor();
        if (current.Red == color.Red && current.Green == color.Green && current.Blue == color.Blue)
        {
            return 0;
        }

        // The exact stored doubles (alpha included) are kept for undo.
        double[] before = property.GetValueAsDoubles().ToArray();
        Record(
            context,
            text,
            target,
            KeyColor,
            MaterialSupport.ToHex(current),
            color.ToString(),
            fresh ? null : AppearanceUndoShapes.Color(RevitElements.ToInt64(target.Id), target.UniqueId, before));
        property.SetValueAsColor(new Color(color.Red, color.Green, color.Blue));
        return 1;
    }

    private static int EditNumber(WriteContext<ManageMaterialsRequest> context, ModelTextFactory text, AppearanceAssetElement target, Asset editable, string name, string key, double value, bool fresh)
    {
        if (AppearanceProperties.Find(editable, name) is not AssetPropertyDouble property || Math.Abs(property.Value - value) < Epsilon)
        {
            return 0;
        }

        double before = property.Value;
        Record(
            context,
            text,
            target,
            key,
            Percent(before),
            Percent(value),
            fresh ? null : new UndoOperation(RevitElements.ToInt64(target.Id), target.UniqueId, UndoOperationKind.RestoreMaterial, ParameterKey: key, DoubleValue: before));
        property.Value = value;
        return 1;
    }

    private static int EditTexture(WriteContext<ManageMaterialsRequest> context, ModelTextFactory text, AllowedFolders folders, AppearanceAssetElement target, Asset editable, string path, bool fresh)
    {
        if (AppearanceProperties.Find(editable, AppearanceProperties.Color) is not { } colorProperty)
        {
            return 0;
        }

        Asset? connected = AppearanceProperties.Connected(colorProperty);
        string? beforePath = null;
        if (connected is not null && AppearanceProperties.Find(connected, AppearanceProperties.BitmapFile) is AssetPropertyString existing)
        {
            beforePath = existing.Value;
            if (string.Equals(beforePath, path, StringComparison.OrdinalIgnoreCase))
            {
                return 0;
            }
        }

        UndoOperation? undo = fresh
            ? null
            : AppearanceUndoShapes.Texture(RevitElements.ToInt64(target.Id), target.UniqueId, beforePath);
        RecordFile(context, text, folders, target, beforePath, path, undo);
        if (connected is null)
        {
            colorProperty.AddConnectedAsset(ImageSchema);
            connected = AppearanceProperties.Connected(colorProperty);
        }

        if (connected is null || AppearanceProperties.Find(connected, AppearanceProperties.BitmapFile) is not AssetPropertyString file)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Revit did not accept an image on the colour of this appearance.",
                "Choose a material whose appearance asset accepts an image.");
        }

        file.Value = path;
        return 1;
    }

    private static void Record(WriteContext<ManageMaterialsRequest> context, ModelTextFactory text, Element element, string key, string before, string after, UndoOperation? undo)
    {
        if (undo is not null)
        {
            context.RecordUndoOperation(undo);
        }

        context.RecordModified(element);
        context.RecordChange(
            element.Id,
            key,
            ParameterData.FromText(text.Create(before, DataClass.Technical)),
            ParameterData.FromText(text.Create(after, DataClass.Technical)));
    }

    private static void RecordFile(WriteContext<ManageMaterialsRequest> context, ModelTextFactory text, AllowedFolders folders, Element element, string? before, string after, UndoOperation? undo)
    {
        if (undo is not null)
        {
            context.RecordUndoOperation(undo);
        }

        context.RecordModified(element);
        context.RecordChange(
            element.Id,
            KeyTexture,
            ParameterData.FromText(text.Create(before is null ? string.Empty : Shown(folders, before), DataClass.FilePath, Aliases.File)),
            ParameterData.FromText(text.Create(Shown(folders, after), DataClass.FilePath, Aliases.File)));
    }

    private static string Shown(AllowedFolders folders, string path)
    {
        AllowedPath? relative = Path.IsPathRooted(path) ? folders.ToRelative(path) : null;
        return relative is null
            ? Path.GetFileName(path)
            : relative.RelativePath.Length == 0 ? relative.Alias : relative.Alias + "/" + relative.RelativePath;
    }

    private static string Percent(double fraction) =>
        (fraction * 100.0).ToString("0.####", CultureInfo.InvariantCulture);

    private static double? Fraction(double? percent, string argument)
    {
        if (percent is not { } value)
        {
            return null;
        }

        if (double.IsNaN(value) || value < 0 || value > 100)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'" + argument + "' must be a number between 0 and 100.",
                "Pass a value in range.");
        }

        return value / 100.0;
    }

    private static string? ResolveTexture(ManageMaterialsRequest request, AllowedFolders folders, EgressFilter egress)
    {
        if (string.IsNullOrWhiteSpace(request.TexturePath) && string.IsNullOrWhiteSpace(request.TextureFolder))
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(request.TexturePath) || string.IsNullOrWhiteSpace(request.TextureFolder))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'textureFolder' and 'texturePath' go together.",
                "Pass the alias of an allowed folder and the path of the image below it.");
        }

        // Resolve first (folder alias, characters, '..', reparse points)
        string full;
        try
        {
            full = folders.Resolve(request.TextureFolder, request.TexturePath, requireWrite: false, egress);
            if (!ImageExtensions.Contains(Path.GetExtension(full).ToLowerInvariant()))
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "The texture must be an image file (png, jpg, jpeg, bmp, tif, tiff, tga).",
                    "Pass the path of an image below the allowed folder.");
            }

            if (!File.Exists(full))
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "The texture file does not exist in this folder.",
                    "Check 'texturePath' (relative to the folder, '/' separators).");
            }
        }
        catch (ArgumentException ex)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "The texture path is not valid.", "Pass a relative path of an image below the folder alias.", ex);
        }

        return full;
    }

    private static void Require(Asset asset, bool needed, string property, string what)
    {
        if (needed && AppearanceProperties.Find(asset, property) is null)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "The appearance asset of this material has no " + what + " property that BIMproxy can edit.",
                "Its appearance is a library preset or another kind of material; copy an appearance asset from another material first (set_assets).");
        }
    }

    private static string UniqueName(Document document, string materialName)
    {
        string baseName = materialName + " (appearance)";
        string candidate = baseName;
        for (int i = 2; AppearanceAssetElement.GetAppearanceAssetElementByName(document, candidate) is not null; i++)
        {
            candidate = baseName + " " + i.ToString(CultureInfo.InvariantCulture);
        }

        return candidate;
    }
}

/// <summary>A validated <c>set_appearance</c> request.</summary>
internal sealed record AppearancePlan(
    Material Material,
    AppearanceAssetElement Asset,
    bool Shared,
    HexColor? Color,
    double? Transparency,
    double? Glossiness,
    string? TexturePath);
