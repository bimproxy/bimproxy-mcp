// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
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
    public const string KeyReflectivity = "appearance.reflectivity";

    private const string ImageSchema = "UnifiedBitmap";
    private const string BumpMapSchema = "BumpMap";
    private const double Epsilon = 1e-9;

    private static readonly string[] ImageExtensions = [".png", ".jpg", ".jpeg", ".bmp", ".tif", ".tiff", ".tga"];

    /// <summary>Validates the request without changing the model.</summary>
    public static AppearancePlan Prepare(Document document, ManageMaterialsRequest request, AllowedFolders folders, MaterialAssetReader reader, EgressFilter egress)
    {
        Material material = MaterialSupport.Require(document, request.MaterialId, "materialId");
        HexColor? color = request.AppearanceColor is null ? null : HexColor.Parse(request.AppearanceColor, "appearanceColor");
        double? transparency = Fraction(request.AppearanceTransparency, "appearanceTransparency");
        double? glossiness = Fraction(request.Glossiness, "glossiness");
        double? reflectivity = Fraction(request.Reflectivity, "reflectivity");
        HexColor? tint = request.TintColor is null ? null : HexColor.Parse(request.TintColor, "tintColor");
        (string? texture, string? bumpTexture) = ResolveTextures(request, folders, egress);
        if (color is null && transparency is null && glossiness is null && texture is null && reflectivity is null
            && bumpTexture is null && tint is null && request.AppearanceProperties is not { Count: > 0 })
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Nothing to set.",
                "Pass at least one of appearanceColor, appearanceTransparency, glossiness, reflectivity, tintColor, textureFolder with texturePath or bumpTexturePath, appearanceProperties.");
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
        Require(asset, reflectivity is not null, AppearanceProperties.Reflectivity, "reflectivity");
        Require(asset, bumpTexture is not null, AppearanceProperties.BumpMapProperty, "bump map");
        Require(asset, tint is not null, AppearanceProperties.TintColor, "tint");
        Require(asset, tint is not null, AppearanceProperties.TintToggle, "tint");
        List<PropertyChange> properties = ReadProperties(asset, request.AppearanceProperties);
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

        return new AppearancePlan(material, element, shared, color, transparency, glossiness, texture, reflectivity, bumpTexture, tint, properties);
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

            if (plan.Reflectivity is { } reflectivity)
            {
                changed += EditNumber(context, text, target, editable, AppearanceProperties.Reflectivity, KeyReflectivity, reflectivity, fresh);
            }

            if (plan.Tint is { } tint)
            {
                changed += EditTint(context, text, target, editable, tint, fresh);
            }

            if (plan.TexturePath is { } texture)
            {
                changed += EditTexture(context, text, folders, target, editable, texture, fresh);
            }

            if (plan.BumpTexturePath is { } bumpTexture)
            {
                changed += EditBump(context, text, folders, target, editable, bumpTexture, fresh);
            }

            foreach (PropertyChange property in plan.Properties)
            {
                changed += EditProperty(context, text, target, editable, property, fresh);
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
                case KeyReflectivity:
                    RestoreNumber(editable, AppearanceProperties.Reflectivity, op);
                    break;
                case KeyTexture:
                    RestoreTexture(editable, op);
                    break;
                case AppearanceUndoShapes.KeyBump:
                    RestoreBump(editable, op);
                    break;
                case AppearanceUndoShapes.KeyTint:
                    RestoreTint(editable, op);
                    break;
                default:
                    if (key.StartsWith(AppearanceUndoShapes.PropertyPrefix, StringComparison.Ordinal))
                    {
                        RestoreProperty(editable, key.Substring(AppearanceUndoShapes.PropertyPrefix.Length), op);
                    }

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

    private static int EditTint(WriteContext<ManageMaterialsRequest> context, ModelTextFactory text, AppearanceAssetElement target, Asset editable, HexColor tint, bool fresh)
    {
        if (AppearanceProperties.Find(editable, AppearanceProperties.TintColor) is not AssetPropertyDoubleArray4d colorProperty
            || AppearanceProperties.Find(editable, AppearanceProperties.TintToggle) is not AssetPropertyBoolean toggle)
        {
            return 0;
        }

        Color current = colorProperty.GetValueAsColor();
        if (toggle.Value && current.Red == tint.Red && current.Green == tint.Green && current.Blue == tint.Blue)
        {
            return 0;
        }

        double[] before = colorProperty.GetValueAsDoubles().ToArray();
        Record(
            context,
            text,
            target,
            AppearanceUndoShapes.KeyTint,
            toggle.Value ? MaterialSupport.ToHex(current) : "off",
            tint.ToString(),
            fresh ? null : AppearanceUndoShapes.Tint(RevitElements.ToInt64(target.Id), target.UniqueId, before, toggle.Value));

        // The colour of a tint that is off is not editable.
        toggle.Value = true;
        colorProperty.SetValueAsColor(new Color(tint.Red, tint.Green, tint.Blue));
        return 1;
    }

    private static void RestoreTint(Asset editable, UndoOperation op)
    {
        if (AppearanceProperties.Find(editable, AppearanceProperties.TintColor) is AssetPropertyDoubleArray4d colorProperty && op.PointA is { Length: 4 } rgba)
        {
            colorProperty.SetValueAsDoubles(rgba);
        }

        if (AppearanceProperties.Find(editable, AppearanceProperties.TintToggle) is AssetPropertyBoolean toggle)
        {
            toggle.Value = op.IntValue == 1;
        }
    }

    private static int EditBump(WriteContext<ManageMaterialsRequest> context, ModelTextFactory text, AllowedFolders folders, AppearanceAssetElement target, Asset editable, string path, bool fresh)
    {
        if (AppearanceProperties.Find(editable, AppearanceProperties.BumpMapProperty) is not { } bumpProperty)
        {
            return 0;
        }

        string? beforePath = AppearanceProperties.BumpImage(editable) is { } image && AppearanceProperties.Find(image, AppearanceProperties.BitmapFile) is AssetPropertyString existing
            ? existing.Value
            : null;
        if (string.Equals(beforePath, path, StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }

        RecordFile(
            context,
            text,
            folders,
            target,
            beforePath,
            path,
            fresh ? null : AppearanceUndoShapes.Bump(RevitElements.ToInt64(target.Id), target.UniqueId, beforePath),
            AppearanceUndoShapes.KeyBump);
        if (AppearanceProperties.Connected(bumpProperty) is null)
        {
            ConnectBumpImage(bumpProperty);
        }

        if (AppearanceProperties.BumpImage(editable) is not { } connected
            || AppearanceProperties.Find(connected, AppearanceProperties.BitmapFile) is not AssetPropertyString file)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Revit did not accept an image on the bump map of this appearance.",
                "Choose a material whose appearance asset accepts a bump image.");
        }

        file.Value = path;
        return 1;
    }

    // An image connects to the bump property directly; a bump map asset that holds the image is the second way.
    private static void ConnectBumpImage(AssetProperty bumpProperty)
    {
        try
        {
            bumpProperty.AddConnectedAsset(ImageSchema);
            if (AppearanceProperties.Connected(bumpProperty) is { } direct && AppearanceProperties.Find(direct, AppearanceProperties.BitmapFile) is not null)
            {
                return;
            }
        }
        catch (Autodesk.Revit.Exceptions.ArgumentException)
        {
            // The property wants a bump map asset: tried below.
        }

        if (bumpProperty.NumberOfConnectedProperties > 0)
        {
            bumpProperty.RemoveConnectedAsset();
        }

        bumpProperty.AddConnectedAsset(BumpMapSchema);
        if (AppearanceProperties.Connected(bumpProperty) is { } map
            && AppearanceProperties.Find(map, Autodesk.Revit.DB.Visual.BumpMap.BumpmapBitmap) is { } bitmapProperty
            && AppearanceProperties.Connected(bitmapProperty) is null)
        {
            bitmapProperty.AddConnectedAsset(ImageSchema);
        }
    }

    private static void RestoreBump(Asset editable, UndoOperation op)
    {
        if (AppearanceProperties.Find(editable, AppearanceProperties.BumpMapProperty) is not { } bumpProperty)
        {
            return;
        }

        if (op.IntValue == 1 && op.StringValue is { } path)
        {
            if (AppearanceProperties.BumpImage(editable) is { } image
                && AppearanceProperties.Find(image, AppearanceProperties.BitmapFile) is AssetPropertyString file)
            {
                file.Value = path;
            }
        }
        else if (bumpProperty.NumberOfConnectedProperties > 0)
        {
            bumpProperty.RemoveConnectedAsset();
        }
    }

    private static int EditProperty(WriteContext<ManageMaterialsRequest> context, ModelTextFactory text, AppearanceAssetElement target, Asset editable, PropertyChange change, bool fresh)
    {
        AssetProperty? property = AppearanceProperties.Find(editable, change.Name);
        string key = AppearanceUndoShapes.PropertyPrefix + change.Name;
        long id = RevitElements.ToInt64(target.Id);
        switch (property)
        {
            case AssetPropertyDoubleArray4d color when change.Color is { } wanted:
                {
                    Color current = color.GetValueAsColor();
                    if (current.Red == wanted.Red && current.Green == wanted.Green && current.Blue == wanted.Blue)
                    {
                        return 0;
                    }

                    double[] before = color.GetValueAsDoubles().ToArray();
                    Record(context, text, target, key, MaterialSupport.ToHex(current), wanted.ToString(), fresh ? null : AppearanceUndoShapes.ColorProperty(id, target.UniqueId, change.Name, before));
                    color.SetValueAsColor(new Color(wanted.Red, wanted.Green, wanted.Blue));
                    return 1;
                }

            case AssetPropertyDouble number:
                return SetNumber(context, text, target, key, change, number.Value, v => number.Value = v, fresh);
            case AssetPropertyFloat single:
                return SetNumber(context, text, target, key, change, single.Value, v => single.Value = (float)v, fresh);
            case AssetPropertyInteger whole:
                return SetNumber(context, text, target, key, change, whole.Value, v => whole.Value = (int)v, fresh);
            case AssetPropertyEnum choice:
                return SetNumber(context, text, target, key, change, choice.Value, v => choice.Value = (int)v, fresh);
            case AssetPropertyBoolean flag:
                return SetNumber(context, text, target, key, change, flag.Value ? 1 : 0, v => flag.Value = v != 0, fresh);
            default:
                return 0;
        }
    }

    private static int SetNumber(WriteContext<ManageMaterialsRequest> context, ModelTextFactory text, AppearanceAssetElement target, string key, PropertyChange change, double before, Action<double> set, bool fresh)
    {
        if (Math.Abs(before - change.Number) < Epsilon)
        {
            return 0;
        }

        Record(
            context,
            text,
            target,
            key,
            Plain(before),
            Plain(change.Number),
            fresh ? null : AppearanceUndoShapes.Number(RevitElements.ToInt64(target.Id), target.UniqueId, change.Name, before));
        set(change.Number);
        return 1;
    }

    private static void RestoreProperty(Asset editable, string name, UndoOperation op)
    {
        switch (AppearanceProperties.Find(editable, name))
        {
            case AssetPropertyDoubleArray4d color when op.PointA is { Length: 4 } rgba:
                color.SetValueAsDoubles(rgba);
                break;
            case AssetPropertyDouble number when op.DoubleValue is { } value:
                number.Value = value;
                break;
            case AssetPropertyFloat single when op.DoubleValue is { } value:
                single.Value = (float)value;
                break;
            case AssetPropertyInteger whole when op.DoubleValue is { } value:
                whole.Value = (int)value;
                break;
            case AssetPropertyEnum choice when op.DoubleValue is { } value:
                choice.Value = (int)value;
                break;
            case AssetPropertyBoolean flag when op.DoubleValue is { } value:
                flag.Value = value != 0;
                break;
        }
    }

    private static List<PropertyChange> ReadProperties(Asset asset, IReadOnlyList<AppearancePropertyEdit>? edits)
    {
        var changes = new List<PropertyChange>();
        foreach (AppearancePropertyEdit edit in edits ?? [])
        {
            if (string.IsNullOrWhiteSpace(edit.Name) || AppearanceProperties.Find(asset, edit.Name) is not { } property || !IsSettable(property))
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "The appearance asset has no scalar property '" + edit.Name + "'.",
                    "Use a property name listed by list_materials with 'includeAssets' and 'includeAppearanceProperties'.",
                    BIMproxy.Core.Privacy.ErrorDetails.Technical(("validValues", string.Join(", ", SettableNames(asset)))));
            }

            if (changes.Any(c => string.Equals(c.Name, edit.Name, StringComparison.Ordinal)))
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "A property is given twice.", "Give each property once.");
            }

            changes.Add(ToChange(edit, property));
        }

        return changes;
    }

    private static PropertyChange ToChange(AppearancePropertyEdit edit, AssetProperty property)
    {
        JsonElement value = edit.Value;
        switch (property)
        {
            case AssetPropertyDoubleArray4d:
                if (value.ValueKind != JsonValueKind.String)
                {
                    throw WrongValue(edit.Name, "a colour '#RRGGBB'");
                }

                return new PropertyChange(edit.Name, 0, HexColor.Parse(value.GetString()!, edit.Name));
            case AssetPropertyBoolean:
                if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                {
                    throw WrongValue(edit.Name, "true or false");
                }

                return new PropertyChange(edit.Name, value.GetBoolean() ? 1 : 0, null);
            case AssetPropertyInteger or AssetPropertyEnum:
                if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out int whole))
                {
                    throw WrongValue(edit.Name, "a whole number");
                }

                return new PropertyChange(edit.Name, whole, null);
            default:
                if (value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out double number) || double.IsNaN(number) || double.IsInfinity(number))
                {
                    throw WrongValue(edit.Name, "a number");
                }

                return new PropertyChange(edit.Name, number, null);
        }
    }

    private static BimproxyException WrongValue(string name, string expected) =>
        new(ErrorCodes.InvalidArguments, "The value of '" + name + "' must be " + expected + ".", "Pass a value of the type of the property.");

    /// <summary>Gets whether set_appearance can write the property: a number, whole number, choice, switch or colour.</summary>
    public static bool IsSettable(AssetProperty property) =>
        property is AssetPropertyDouble or AssetPropertyFloat or AssetPropertyInteger or AssetPropertyEnum or AssetPropertyBoolean or AssetPropertyDoubleArray4d;

    private static IEnumerable<string> SettableNames(Asset asset)
    {
        for (int i = 0; i < asset.Size; i++)
        {
            if (IsSettable(asset[i]))
            {
                yield return asset[i].Name;
            }
        }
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

    private static void RecordFile(WriteContext<ManageMaterialsRequest> context, ModelTextFactory text, AllowedFolders folders, Element element, string? before, string after, UndoOperation? undo, string key = KeyTexture)
    {
        if (undo is not null)
        {
            context.RecordUndoOperation(undo);
        }

        context.RecordModified(element);
        context.RecordChange(
            element.Id,
            key,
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

    private static string Plain(double value) => value.ToString("0.####", CultureInfo.InvariantCulture);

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

    private static (string? Colour, string? Bump) ResolveTextures(ManageMaterialsRequest request, AllowedFolders folders, EgressFilter egress)
    {
        bool colour = !string.IsNullOrWhiteSpace(request.TexturePath);
        bool bump = !string.IsNullOrWhiteSpace(request.BumpTexturePath);
        if (!colour && !bump && string.IsNullOrWhiteSpace(request.TextureFolder))
        {
            return (null, null);
        }

        if ((!colour && !bump) || string.IsNullOrWhiteSpace(request.TextureFolder))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'textureFolder' goes with 'texturePath' or 'bumpTexturePath'.",
                "Pass the alias of an allowed folder and the path of the image below it.");
        }

        return (
            colour ? ResolveImage(request.TextureFolder!, request.TexturePath!, folders, egress) : null,
            bump ? ResolveImage(request.TextureFolder!, request.BumpTexturePath!, folders, egress) : null);
    }

    private static string ResolveImage(string folder, string path, AllowedFolders folders, EgressFilter egress)
    {
        // Resolve first (folder alias, characters, '..', reparse points)
        string full;
        try
        {
            full = folders.Resolve(folder, path, requireWrite: false, egress);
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
    string? TexturePath,
    double? Reflectivity,
    string? BumpTexturePath,
    HexColor? Tint,
    IReadOnlyList<PropertyChange> Properties);

/// <summary>A property of an appearance asset to set by name: a number (whole numbers and switches too) or a colour.</summary>
internal sealed record PropertyChange(string Name, double Number, HexColor? Color);
