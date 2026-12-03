// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Visual;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Tools.Materials;
using BIMproxy.Core.Content;
using BIMproxy.Core.Materials;
using BIMproxy.Core.Settings;
using BIMproxy.Revit.Compatibility;
using ModelText = BIMproxy.Contracts.Model.ModelText;

namespace BIMproxy.Revit.Commands.Materials;

/// <summary>
/// Reads the thermal, structural and common appearance values of the assets of materials, in SI units, for
/// <c>list_materials</c> ('includeAssets') and <c>manage_materials</c> ('set_appearance'). Texture files are aliased.
/// </summary>
internal sealed class MaterialAssetReader
{
    private readonly Document _document;
    private readonly ModelTextFactory _text;
    private readonly AllowedFolders _folders;
    private readonly Dictionary<long, int> _appearanceUsers = new();
    private readonly Dictionary<long, int> _thermalUsers = new();
    private readonly Dictionary<long, int> _structuralUsers = new();

    /// <summary>Initializes a new instance and counts how many materials use each asset.</summary>
    /// <param name="document">Document.</param>
    /// <param name="text">Model text factory.</param>
    /// <param name="folders">Allowed folders, to alias texture files.</param>
    public MaterialAssetReader(Document document, ModelTextFactory text, AllowedFolders folders)
    {
        _document = document ?? throw new ArgumentNullException(nameof(document));
        _text = text ?? throw new ArgumentNullException(nameof(text));
        _folders = folders ?? throw new ArgumentNullException(nameof(folders));
        using var elementCollector1 = new FilteredElementCollector(document);
        foreach (Material material in elementCollector1.OfClass(typeof(Material)).Cast<Material>())
        {
            Count(_appearanceUsers, material.AppearanceAssetId);
            Count(_thermalUsers, material.ThermalAssetId);
            Count(_structuralUsers, material.StructuralAssetId);
        }
    }

    /// <summary>Gets the number of materials that use an appearance asset.</summary>
    /// <param name="assetId">Appearance asset element.</param>
    /// <returns>The number of materials.</returns>
    public int AppearanceUsers(ElementId assetId) => _appearanceUsers.TryGetValue(RevitElements.ToInt64(assetId), out int n) ? n : 0;

    /// <summary>Reads the assets of a material.</summary>
    /// <param name="material">The material.</param>
    /// <returns>The asset values.</returns>
    public MaterialAssets Read(Material material) =>
        new(ReadThermal(material), ReadStructural(material), ReadAppearance(material));

    private static void Count(Dictionary<long, int> counts, ElementId id)
    {
        if (id == ElementId.InvalidElementId)
        {
            return;
        }

        long key = RevitElements.ToInt64(id);
        counts[key] = counts.TryGetValue(key, out int n) ? n + 1 : 1;
    }

    private static double? Safe(Func<double> read)
    {
        try
        {
            return read();
        }
        catch (Autodesk.Revit.Exceptions.InapplicableDataException)
        {
            return null;
        }
    }

    private static IReadOnlyList<double>? SafeVector(Func<XYZ?> read, Func<double, double> convert)
    {
        try
        {
            XYZ? value = read();
            return value is null ? null : [convert(value.X), convert(value.Y), convert(value.Z)];
        }
        catch (Autodesk.Revit.Exceptions.InapplicableDataException)
        {
            return null;
        }
    }

    private static string Lower(object value) => value.ToString()!.ToLowerInvariant();

    private MaterialThermalAsset? ReadThermal(Material material)
    {
        if (_document.GetElement(material.ThermalAssetId) is not PropertySetElement set)
        {
            return null;
        }

        // PropertySetElement.GetThermalAsset: since Revit 2013 (no <since> tag in the reference).
        ThermalAsset asset = set.GetThermalAsset();
        return new MaterialThermalAsset(
            _text.Create(set.Name, DataClass.Technical),
            Lower(asset.ThermalMaterialType),
            Lower(asset.Behavior),
            MaterialAssetUnits.ConductivityFromInternal(asset.ThermalConductivity),
            MaterialAssetUnits.SpecificHeatFromInternal(asset.SpecificHeat),
            MaterialAssetUnits.DensityFromInternal(asset.Density),
            asset.Emissivity,
            asset.Reflectivity,
            asset.Porosity,
            asset.TransmitsLight,
            _thermalUsers.TryGetValue(RevitElements.ToInt64(set.Id), out int n) ? n : 1);
    }

    private MaterialStructuralAsset? ReadStructural(Material material)
    {
        if (_document.GetElement(material.StructuralAssetId) is not PropertySetElement set)
        {
            return null;
        }

        // PropertySetElement.GetStructuralAsset: since Revit 2013 (no <since> tag in the reference).
        StructuralAsset asset = set.GetStructuralAsset();
        return new MaterialStructuralAsset(
            _text.Create(set.Name, DataClass.Technical),
            Lower(asset.StructuralAssetClass),
            Lower(asset.Behavior),
            MaterialAssetUnits.DensityFromInternal(asset.Density),
            SafeVector(() => asset.YoungModulus, MaterialAssetUnits.StressToMegapascals),
            SafeVector(() => asset.PoissonRatio, static v => v),
            SafeVector(() => asset.ShearModulus, MaterialAssetUnits.StressToMegapascals),
            SafeVector(() => asset.ThermalExpansionCoefficient, static v => v),
            Safe(() => MaterialAssetUnits.StressToMegapascals(asset.MinimumYieldStress)),
            Safe(() => MaterialAssetUnits.StressToMegapascals(asset.MinimumTensileStrength)),
            Safe(() => MaterialAssetUnits.StressToMegapascals(asset.ConcreteCompression)),
            _structuralUsers.TryGetValue(RevitElements.ToInt64(set.Id), out int n) ? n : 1);
    }

    private MaterialAppearanceAsset? ReadAppearance(Material material)
    {
        if (_document.GetElement(material.AppearanceAssetId) is not AppearanceAssetElement element)
        {
            return null;
        }

        // AppearanceAssetElement.GetRenderingAsset: since Revit 2014. The asset may be empty (library preset never edited).
        Asset asset = element.GetRenderingAsset();
        string? color = null;
        string? texture = null;
        if (AppearanceProperties.Find(asset, AppearanceProperties.Color) is AssetPropertyDoubleArray4d colorProperty)
        {
            color = MaterialSupport.ToHex(colorProperty.GetValueAsColor());
            texture = AppearanceProperties.TextureOf(colorProperty);
        }

        string? bump = AppearanceProperties.Find(asset, AppearanceProperties.BumpMapProperty) is { } bumpProperty
            ? AppearanceProperties.TextureOf(bumpProperty)
            : null;
        return new MaterialAppearanceAsset(
            RevitElements.ToInt64(element.Id),
            _text.Create(element.Name, DataClass.Technical),
            color,
            Percent(AppearanceProperties.Find(asset, AppearanceProperties.Transparency)),
            Percent(AppearanceProperties.Find(asset, AppearanceProperties.Glossiness)),
            Percent(AppearanceProperties.Find(asset, AppearanceProperties.Reflectivity)),
            Alias(texture),
            Alias(bump),
            (AppearanceProperties.Find(asset, AppearanceProperties.BumpAmount) as AssetPropertyDouble)?.Value,
            AppearanceUsers(element.Id));
    }

    private static double? Percent(AssetProperty? property) =>
        property is AssetPropertyDouble number ? Math.Round(number.Value * 100.0, 4, MidpointRounding.AwayFromZero) : null;

    private ModelText? Alias(string? stored)
    {
        if (stored is null || string.IsNullOrWhiteSpace(stored))
        {
            return null;
        }

        // A full path never leaves BIMproxy: below an allowed folder it is 'alias/relative', else the file name only; both are file-path text.
        string shown;
        try
        {
            if (Path.IsPathRooted(stored) && _folders.ToRelative(stored) is { } relative)
            {
                shown = relative.RelativePath.Length == 0 ? relative.Alias : relative.Alias + "/" + relative.RelativePath;
            }
            else
            {
                shown = Path.GetFileName(stored.Replace('/', Path.DirectorySeparatorChar));
            }
        }
        catch (ArgumentException)
        {
            shown = Path.GetFileName(stored);
        }

        return _text.Create(shown, DataClass.FilePath, Aliases.File);
    }
}
