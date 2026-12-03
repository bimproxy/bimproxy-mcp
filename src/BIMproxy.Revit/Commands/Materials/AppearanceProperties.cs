// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using Autodesk.Revit.DB.Visual;

namespace BIMproxy.Revit.Commands.Materials;

/// <summary>
/// Names and lookups of the common properties of an appearance asset of the "Generic" schema (the schema of most materials):
/// colour or image, transparency, glossiness, reflectivity, bump map and amount. Other schemas simply lack some of them.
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

    /// <summary>Gets the name of the file property of an image asset.</summary>
    public static string BitmapFile => UnifiedBitmap.UnifiedbitmapBitmap;

    /// <summary>Finds a property of an asset by name.</summary>
    /// <param name="asset">The asset, possibly empty.</param>
    /// <param name="name">Property name.</param>
    /// <returns>The property, or null when the asset has none with this name.</returns>
    public static AssetProperty? Find(Asset? asset, string name)
    {
        if (asset is null || asset.Size == 0)
        {
            return null;
        }

        // Asset.FindByName: no <since> tag in the reference (old API); returns null when absent.
        return asset.FindByName(name);
    }

    /// <summary>Gets the image file of the asset connected to a property, following a bump map to its image.</summary>
    /// <param name="property">The property that may hold a connected image or bump map asset.</param>
    /// <returns>The file path stored in the asset, or null when no image is connected.</returns>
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

    /// <summary>Gets the single asset connected to a property.</summary>
    /// <param name="property">The property.</param>
    /// <returns>The connected asset, or null.</returns>
    public static Asset? Connected(AssetProperty property) =>
        property.NumberOfConnectedProperties > 0 ? property.GetSingleConnectedAsset() : null;
}
