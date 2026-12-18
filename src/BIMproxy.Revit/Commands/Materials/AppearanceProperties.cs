// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using Autodesk.Revit.DB.Visual;

namespace BIMproxy.Revit.Commands.Materials;

/// <summary>
/// Names and lookups of the common properties of an appearance asset of the "Generic" schema (the schema of most materials):
/// colour or image, transparency, glossiness, reflectivity, bump map and amount.
/// </summary>
internal static class AppearanceProperties
{
    /// <summary>Gets the colour or image property (colour with an optional connected image).</summary>
    public static string Color => Generic.GenericDiffuse;

    /// <summary>Gets the transparency property (0 to 1).</summary>
    public static string Transparency => Generic.GenericTransparency;

    /// <summary>Gets the glossiness property (0 to 1).</summary>
    public static string Glossiness => Generic.GenericGlossiness;

    /// <summary>Gets the reflectivity at 0 degrees property (0 to 1).</summary>
    public static string Reflectivity => Generic.GenericReflectivityAt0deg;

    /// <summary>Gets the bump map property (an optional connected bump map).</summary>
    public static string BumpMapProperty => Generic.GenericBumpMap;

    /// <summary>Gets the bump amount property.</summary>
    public static string BumpAmount => Generic.GenericBumpAmount;

    /// <summary>Gets the tint colour property.</summary>
    public static string TintColor => Generic.CommonTintColor;

    /// <summary>Gets the tint switch property.</summary>
    public static string TintToggle => Generic.CommonTintToggle;

    /// <summary>Gets the name of the property that holds the schema of an asset.</summary>
    public const string BaseSchema = "BaseSchema";

    /// <summary>Gets the name of the file property of an image asset.</summary>
    public static string BitmapFile => UnifiedBitmap.UnifiedbitmapBitmap;

    /// <summary>Finds a property of an asset by name.</summary>
    public static AssetProperty? Find(Asset? asset, string name)
    {
        if (asset is null || asset.Size == 0)
        {
            return null;
        }

        return asset.FindByName(name);
    }

    /// <summary>Gets the image file of the asset connected to a property, following a bump map to its image.</summary>
    public static string? TextureOf(AssetProperty property)
    {
        Asset? connected = Connected(property);
        if (connected is null)
        {
            return null;
        }

        if (Find(connected, BitmapFile) is AssetPropertyString file)
        {
            return file.Value;
        }

        return Find(connected, Autodesk.Revit.DB.Visual.BumpMap.BumpmapBitmap) is { } inner ? TextureOf(inner) : null;
    }

    /// <summary>
    /// Gets the image of the bump map: the bitmap asset connected to the bump property, or the one connected to the bitmap
    /// property of the bump map asset connected to it.
    /// </summary>
    public static Asset? BumpImage(Asset? asset) =>
        Find(asset, BumpMapProperty) is { } bump && Connected(bump) is { } connected
            ? Find(connected, BitmapFile) is not null
                ? connected
                : Find(connected, Autodesk.Revit.DB.Visual.BumpMap.BumpmapBitmap) is { } bitmap ? Connected(bitmap) : null
            : null;

    /// <summary>Gets the single asset connected to a property.</summary>
    public static Asset? Connected(AssetProperty property) =>
        property.NumberOfConnectedProperties > 0 ? property.GetSingleConnectedAsset() : null;
}
