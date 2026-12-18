// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Transport.Hosting;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using static BIMproxy.Revit.IntegrationTests.AcceptanceSupport;

namespace BIMproxy.Revit.IntegrationTests;

/// <summary>
/// Revit 2027 integration tests for thermal, structural and appearance values of materials, wall sweeps and deck layers of
/// types, energy settings and line or area boundary conditions, on <c>BIMproxy-Test-Building.rvt</c>. Every write is undone.
/// </summary>
public sealed class MaterialsAnalysisInRevitTests
{
    private const long SourceWallType = 1740;
    private const string FolderAlias = "test";

    // A 1x1 PNG.
    private static readonly byte[] TinyPng = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");

    [Fact]
    public async Task Thermal_and_structural_values_are_set_on_own_assets_shared_ones_are_copied_and_undo_restores()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        await RequireBuildingAsync(client);
        await SaveAsync(dev);

        var pending = new List<JsonElement>();
        try
        {
            string suffix = Guid.NewGuid().ToString("N")[..6];
            JsonElement created = await WriteJsonAsync(client, "manage_materials", new() { ["operation"] = "create", ["name"] = "BIMproxy Assets " + suffix });
            pending.Add(created);
            long target = MaterialId(created);

            // Refused before Revit: an unknown value, Poisson out of range, a concrete value on a generic asset.
            await ExpectRefusedAsync(client, new() { ["operation"] = "set_assets", ["materialId"] = target, ["assetValues"] = new[] { Value("density", 5) } });
            await ExpectRefusedAsync(client, new() { ["operation"] = "set_assets", ["materialId"] = target, ["assetValues"] = new[] { Value("poissonRatio", 0.9) } });
            await ExpectRefusedAsync(client, new() { ["operation"] = "set_assets", ["materialId"] = target, ["structuralClass"] = "generic", ["assetValues"] = new[] { Value("concreteCompression", 30) } });

            // A thermal asset is created with the values.
            JsonElement thermal = await WriteJsonAsync(client, "manage_materials", new()
            {
                ["operation"] = "set_assets",
                ["materialId"] = target,
                ["thermalConductivity"] = 1.4,
                ["assetValues"] = new[] { Value("reflectivity", 0.4), Value("porosity", 0.2), Value("transmitsLight", true) },
            });
            pending.Add(thermal);
            JsonElement values = (await AssetsAsync(client, target)).GetProperty("thermal");
            values.GetProperty("conductivityWPerMK").GetDouble().Should().BeApproximately(1.4, 1e-6);
            values.GetProperty("reflectivity").GetDouble().Should().BeApproximately(0.4, 1e-9);
            values.GetProperty("porosity").GetDouble().Should().BeApproximately(0.2, 1e-9);
            values.GetProperty("transmitsLight").GetBoolean().Should().BeTrue();

            // A generic structural asset is created with isotropic values.
            JsonElement structural = await WriteJsonAsync(client, "manage_materials", new()
            {
                ["operation"] = "set_assets",
                ["materialId"] = target,
                ["structuralClass"] = "generic",
                ["structuralDensity"] = 7850,
                ["assetValues"] = new[] { Value("youngModulus", 210000), Value("poissonRatio", 0.3), Value("minimumYieldStress", 355) },
            });
            pending.Add(structural);
            JsonElement asset = (await AssetsAsync(client, target)).GetProperty("structural");
            asset.GetProperty("youngModulusMPa")[0].GetDouble().Should().BeApproximately(210000, 1e-3);
            asset.GetProperty("poissonRatio")[0].GetDouble().Should().BeApproximately(0.3, 1e-9);
            asset.GetProperty("minimumYieldStressMPa").GetDouble().Should().BeApproximately(355, 1e-3);

            // A thermal asset shared with another material is refused, then copied for this material only.
            JsonElement other = await WriteJsonAsync(client, "manage_materials", new() { ["operation"] = "create", ["name"] = "BIMproxy Assets B " + suffix });
            pending.Add(other);
            long second = MaterialId(other);
            pending.Add(await WriteJsonAsync(client, "manage_materials", new() { ["operation"] = "set_assets", ["materialId"] = second, ["fromMaterialId"] = target, ["aspects"] = new[] { "thermal" } }));
            await ExpectRefusedAsync(client, new() { ["operation"] = "set_assets", ["materialId"] = second, ["assetValues"] = new[] { Value("reflectivity", 0.9) } });
            pending.Add(await WriteJsonAsync(client, "manage_materials", new() { ["operation"] = "set_assets", ["materialId"] = second, ["duplicateAsset"] = true, ["assetValues"] = new[] { Value("reflectivity", 0.9) } }));
            (await AssetsAsync(client, second)).GetProperty("thermal").GetProperty("reflectivity").GetDouble().Should().BeApproximately(0.9, 1e-9);
            (await AssetsAsync(client, target)).GetProperty("thermal").GetProperty("reflectivity").GetDouble().Should().BeApproximately(0.4, 1e-9, "the shared asset did not change");
        }
        finally
        {
            await UndoAllAsync(client, pending);
            await SaveAsync(dev);
        }
    }

    [Fact]
    public async Task Appearance_reflectivity_tint_and_schema_properties_are_set_on_a_copy_then_undone()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        await RequireBuildingAsync(client);
        await SaveAsync(dev);

        JsonElement all = await ReadJsonAsync(client, "list_materials", new() { ["limit"] = 500, ["includeAssets"] = true });
        JsonElement[] sources = all.GetProperty("data").GetProperty("items").EnumerateArray()
            .Where(m => m.TryGetProperty("assets", out JsonElement a) && a.TryGetProperty("appearance", out JsonElement p) && p.TryGetProperty("reflectivityPercent", out _) && p.TryGetProperty("color", out _))
            .ToArray();
        Assert.SkipUnless(sources.Length > 0, "Requires a material with a Generic appearance asset.");
        long sourceId = sources[0].GetProperty("element").GetProperty("id").GetInt64();
        JsonElement start = await AppearanceAsync(client, sourceId);

        var pending = new List<JsonElement>();
        try
        {
            JsonElement created = await WriteJsonAsync(client, "manage_materials", new() { ["operation"] = "create", ["name"] = "BIMproxy Look " + Guid.NewGuid().ToString("N")[..6] });
            pending.Add(created);
            long target = MaterialId(created);
            pending.Add(await WriteJsonAsync(client, "manage_materials", new() { ["operation"] = "set_assets", ["materialId"] = target, ["fromMaterialId"] = sourceId, ["aspects"] = new[] { "appearance" } }));

            // The schema properties of the asset are listed; a switch of the schema is flipped by name.
            JsonElement listed = await AppearanceAsync(client, target, withProperties: true);
            listed.GetProperty("schema").GetString().Should().NotBeNullOrEmpty();
            JsonElement[] properties = listed.GetProperty("properties").EnumerateArray().ToArray();
            JsonElement? flag = properties.Cast<JsonElement?>().FirstOrDefault(p => p!.Value.GetProperty("name").GetString() == "generic_is_metal");
            await ExpectRefusedAsync(client, new() { ["operation"] = "set_appearance", ["materialId"] = target, ["appearanceProperties"] = new[] { Value("no_such_property", 1) } });
            await ExpectRefusedAsync(client, new() { ["operation"] = "set_appearance", ["materialId"] = target, ["reflectivity"] = 150 });

            var edit = new Dictionary<string, object?> { ["operation"] = "set_appearance", ["materialId"] = target, ["reflectivity"] = 25, ["tintColor"] = "#AA5500" };
            if (flag is { } found)
            {
                edit["appearanceProperties"] = new[] { Value(found.GetProperty("name").GetString()!, found.GetProperty("value").GetString() != "true") };
            }

            pending.Add(await WriteJsonAsync(client, "manage_materials", edit));
            JsonElement after = await AppearanceAsync(client, target, withProperties: true);
            after.GetProperty("assetId").GetInt64().Should().NotBe(start.GetProperty("assetId").GetInt64(), "a shared asset is copied first");
            after.GetProperty("reflectivityPercent").GetDouble().Should().BeApproximately(25, 0.01);
            after.GetProperty("tintColor").GetString().Should().Be("#AA5500");
            JsonElement unchanged = await AppearanceAsync(client, sourceId);
            unchanged.GetProperty("reflectivityPercent").GetDouble().Should().BeApproximately(start.GetProperty("reflectivityPercent").GetDouble(), 1e-9, "the source did not change");
            unchanged.TryGetProperty("tintColor", out JsonElement tint).Should().Be(start.TryGetProperty("tintColor", out JsonElement startTint));
            if (tint.ValueKind == JsonValueKind.String)
            {
                tint.GetString().Should().Be(startTint.GetString());
            }

            // Undo of the edit puts the source asset back with its exact values.
            await UndoAsync(client, pending[^1]);
            pending.RemoveAt(pending.Count - 1);
            (await AppearanceAsync(client, target)).GetProperty("assetId").GetInt64().Should().Be(start.GetProperty("assetId").GetInt64());
        }
        finally
        {
            await UndoAllAsync(client, pending);
            await SaveAsync(dev);
        }

        (await AppearanceAsync(client, sourceId)).GetRawText().Should().Be(start.GetRawText());
    }

    [Fact]
    public async Task A_bump_image_is_set_on_a_copy_of_the_appearance_and_undone()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        await RequireBuildingAsync(client);
        await SaveAsync(dev);

        JsonElement all = await ReadJsonAsync(client, "list_materials", new() { ["limit"] = 500, ["includeAssets"] = true });
        JsonElement[] sources = all.GetProperty("data").GetProperty("items").EnumerateArray()
            .Where(m => m.TryGetProperty("assets", out JsonElement a) && a.TryGetProperty("appearance", out JsonElement p) && p.TryGetProperty("color", out _) && !p.TryGetProperty("bumpTexture", out _))
            .ToArray();
        Assert.SkipUnless(sources.Length > 0, "Requires a material with a Generic appearance asset and no bump image.");
        long sourceId = sources[0].GetProperty("element").GetProperty("id").GetInt64();

        string folder = Path.Combine(TestInstance.OutputFolder, "bimproxy-bump-" + Guid.NewGuid().ToString("N")[..6]);
        _ = Directory.CreateDirectory(folder);
        await File.WriteAllBytesAsync(Path.Combine(folder, "bump.png"), TinyPng, Ct);
        string previousFolders = await SetFoldersAsync(dev, "[{\"alias\":\"" + FolderAlias + "\",\"path\":" + JsonSerializer.Serialize(folder) + ",\"write\":true}]");
        var pending = new List<JsonElement>();
        try
        {
            JsonElement created = await WriteJsonAsync(client, "manage_materials", new() { ["operation"] = "create", ["name"] = "BIMproxy Bump " + Guid.NewGuid().ToString("N")[..6] });
            pending.Add(created);
            long target = MaterialId(created);
            pending.Add(await WriteJsonAsync(client, "manage_materials", new() { ["operation"] = "set_assets", ["materialId"] = target, ["fromMaterialId"] = sourceId, ["aspects"] = new[] { "appearance" } }));
            await ExpectRefusedAsync(client, new() { ["operation"] = "set_appearance", ["materialId"] = target, ["bumpTexturePath"] = "bump.png" });

            JsonElement edited = await WriteJsonAsync(client, "manage_materials", new() { ["operation"] = "set_appearance", ["materialId"] = target, ["textureFolder"] = FolderAlias, ["bumpTexturePath"] = "bump.png" });
            pending.Add(edited);
            (await AppearanceAsync(client, target)).GetProperty("bumpTexture").GetString().Should().MatchRegex("^FILE_[0-9]+$", "texture paths are always aliased");
            (await AppearanceAsync(client, sourceId)).TryGetProperty("bumpTexture", out _).Should().BeFalse("the source did not change");
            await UndoAsync(client, edited);
            pending.Remove(edited);
            (await AppearanceAsync(client, target)).TryGetProperty("bumpTexture", out _).Should().BeFalse();
        }
        finally
        {
            await UndoAllAsync(client, pending);
            _ = await SetFoldersAsync(dev, previousFolders);
            Directory.Delete(folder, recursive: true);
            await SaveAsync(dev);
        }
    }

    [Fact]
    public async Task Energy_settings_are_listed_changed_refused_and_undone()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        await RequireBuildingAsync(client);
        await SaveAsync(dev);

        JsonElement list = await WriteJsonAsync(client, "manage_energy_settings", new());
        JsonElement[] settings = list.GetProperty("data").GetProperty("data").GetProperty("settings").EnumerateArray().ToArray();
        settings.Should().NotBeEmpty();
        JsonElement glazing = settings.First(s => s.GetProperty("name").GetString() == "percentageGlazing");
        double before = double.Parse(glazing.GetProperty("value").GetString()!, System.Globalization.CultureInfo.InvariantCulture);
        double wanted = before > 0.5 ? 0.3 : 0.6;

        var pending = new List<JsonElement>();
        try
        {
            await ExpectRefusedAsync(client, "manage_energy_settings", new() { ["operation"] = "set", ["values"] = new[] { Value("noSuchSetting", 1) } });
            await ExpectRefusedAsync(client, "manage_energy_settings", new() { ["operation"] = "set", ["values"] = new[] { Value("percentageGlazing", 5) } });
            await ExpectRefusedAsync(client, "manage_energy_settings", new() { ["operation"] = "set", ["values"] = new[] { Value("analysisType", "nowhere") } });

            JsonElement choices = await WriteJsonAsync(client, "manage_energy_settings", new() { ["name"] = "analysisType" });
            choices.GetProperty("data").GetProperty("data").GetProperty("settings")[0].GetProperty("choices").GetArrayLength().Should().BeGreaterThan(1);

            JsonElement dry = await WriteJsonAsync(client, "manage_energy_settings", new() { ["operation"] = "set", ["values"] = new[] { Value("percentageGlazing", wanted) }, ["dryRun"] = true });
            dry.GetProperty("data").GetProperty("data").GetProperty("changed").GetArrayLength().Should().Be(1);
            (await GlazingAsync(client)).Should().BeApproximately(before, 1e-6, "a dry run changes nothing");

            JsonElement set = await WriteJsonAsync(client, "manage_energy_settings", new() { ["operation"] = "set", ["values"] = new[] { Value("percentageGlazing", wanted) } });
            pending.Add(set);
            (await GlazingAsync(client)).Should().BeApproximately(wanted, 1e-6);
            await UndoAsync(client, set);
            pending.Clear();
            (await GlazingAsync(client)).Should().BeApproximately(before, 1e-6);
        }
        finally
        {
            await UndoAllAsync(client, pending);
            await SaveAsync(dev);
        }
    }

    [Fact]
    public async Task Wall_sweeps_are_read_and_replaced_and_deck_layers_need_a_profile()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        await RequireBuildingAsync(client);
        await SaveAsync(dev);

        var pending = new List<JsonElement>();
        try
        {
            JsonElement duplicated = await WriteJsonAsync(client, "manage_types", new() { ["operation"] = "duplicate", ["typeId"] = SourceWallType, ["newName"] = "BIMproxy Sweeps " + Guid.NewGuid().ToString("N")[..6] });
            pending.Add(duplicated);
            long type = duplicated.GetProperty("data").GetProperty("data").GetProperty("types")[0].GetProperty("id").GetInt64();

            JsonElement first = await LayersAsync(client, type);
            first.GetProperty("sweeps").GetArrayLength().Should().Be(0);

            // Refused: no sweeps argument, a distance out of range, a profile that is not a family symbol, a deck layer without a profile.
            await ExpectTypeRefusedAsync(client, new() { ["operation"] = "set_sweeps", ["typeId"] = type });
            await ExpectTypeRefusedAsync(client, new() { ["operation"] = "set_sweeps", ["typeId"] = type, ["sweeps"] = new[] { Sweep(-1) } });
            await ExpectTypeRefusedAsync(client, new() { ["operation"] = "set_sweeps", ["typeId"] = type, ["sweeps"] = new[] { Sweep(0.5, profileId: type) } });
            await ExpectTypeRefusedAsync(client, new() { ["operation"] = "set_layers", ["typeId"] = type, ["layers"] = new[] { new Dictionary<string, object?> { ["action"] = "set", ["index"] = 0, ["function"] = "structural_deck" } } });

            // Replacing the sweeps by none is a valid no-op, and the dry run changes nothing.
            JsonElement none = await WriteJsonAsync(client, "manage_types", new() { ["operation"] = "set_sweeps", ["typeId"] = type, ["sweeps"] = Array.Empty<object>() });
            pending.Add(none);
            (await LayersAsync(client, type)).GetRawText().Should().Be(first.GetRawText());

            // With a profile family loaded in the model, a sweep is added (the first profile that suits a wall sweep) and undone.
            JsonElement? added = null;
            foreach (long symbol in await ProfilesAsync(client))
            {
                CallToolResult attempt = await client.CallToolRoutedAsync("run_write_tool", Gateway("manage_types", new()
                {
                    ["operation"] = "set_sweeps",
                    ["typeId"] = type,
                    ["sweeps"] = new[] { Sweep(0.3, profileId: symbol) },
                    ["idempotencyKey"] = Key("sweep"),
                }), cancellationToken: Ct);
                if (attempt.IsError != true)
                {
                    added = Json(Text(attempt));
                    break;
                }

                await RearmAsync();
            }

            if (added is { } sweep)
            {
                pending.Add(sweep);
                JsonElement after = await LayersAsync(client, type);
                after.GetProperty("sweeps").GetArrayLength().Should().Be(1);
                after.GetProperty("sweeps")[0].GetProperty("distance").GetDouble().Should().BeApproximately(0.3, 1e-3);
                await UndoAsync(client, sweep);
                pending.Remove(sweep);
                (await LayersAsync(client, type)).GetRawText().Should().Be(first.GetRawText());
            }
        }
        finally
        {
            await UndoAllAsync(client, pending);
            await SaveAsync(dev);
        }
    }

    [Fact]
    public async Task Line_and_area_boundary_conditions_are_checked_before_revit()
    {
        await using McpClient client = await StartServerAsync();
        await RequireBuildingAsync(client);

        List<long> walls = await IdsAsync(client, "OST_Walls", 1);
        Assert.SkipUnless(walls.Count > 0, "Requires a wall.");
        long host = walls[0];

        // Each is refused with a clear argument error (a missing host, geometry or points, or Revit older than 2027).
        await ExpectRefusedAsync(client, "create_structural_joint", new() { ["kind"] = "boundary_conditions", ["geometry"] = "line", ["support"] = "fixed" });
        await ExpectRefusedAsync(client, "create_structural_joint", new() { ["kind"] = "boundary_conditions", ["hostId"] = host, ["geometry"] = "blob", ["support"] = "fixed" });
        await ExpectRefusedAsync(client, "create_structural_joint", new() { ["kind"] = "boundary_conditions", ["hostId"] = host, ["geometry"] = "area", ["support"] = "fixed", ["points"] = new[] { new[] { 0.0, 0.0, 0.0 }, new[] { 1.0, 0.0, 0.0 } } });
    }

    private static Dictionary<string, object?> Value(string name, object value) => new() { ["name"] = name, ["value"] = value };

    private static Dictionary<string, object?> Sweep(double distance, string kind = "sweep", long? profileId = null)
    {
        var sweep = new Dictionary<string, object?> { ["kind"] = kind, ["side"] = "exterior", ["distance"] = distance };
        if (profileId is { } id)
        {
            sweep["profileId"] = id;
        }

        return sweep;
    }

    private static long MaterialId(JsonElement write) =>
        write.GetProperty("data").GetProperty("data").GetProperty("materials")[0].GetProperty("element").GetProperty("id").GetInt64();

    private static async Task RequireBuildingAsync(McpClient client)
    {
        JsonElement levels = await CallJsonAsync(client, "list_levels", new());
        Assert.SkipUnless(levels.GetProperty("data").GetProperty("items").GetArrayLength() > 0, "Requires BIMproxy-Test-Building.rvt.");
    }

    private static async Task<JsonElement> AssetsAsync(McpClient client, long materialId)
    {
        JsonElement result = await ReadJsonAsync(client, "list_materials", new() { ["ids"] = new[] { materialId }, ["includeAssets"] = true });
        return result.GetProperty("data").GetProperty("items")[0].GetProperty("assets").Clone();
    }

    private static async Task<JsonElement> AppearanceAsync(McpClient client, long materialId, bool withProperties = false)
    {
        JsonElement result = await ReadJsonAsync(client, "list_materials", new() { ["ids"] = new[] { materialId }, ["includeAssets"] = true, ["includeAppearanceProperties"] = withProperties });
        return result.GetProperty("data").GetProperty("items")[0].GetProperty("assets").GetProperty("appearance").Clone();
    }

    private static async Task<double> GlazingAsync(McpClient client)
    {
        JsonElement result = await WriteJsonAsync(client, "manage_energy_settings", new() { ["name"] = "percentageGlazing" });
        return double.Parse(result.GetProperty("data").GetProperty("data").GetProperty("settings")[0].GetProperty("value").GetString()!, System.Globalization.CultureInfo.InvariantCulture);
    }

    private static async Task<JsonElement> LayersAsync(McpClient client, long typeId)
    {
        JsonElement types = await CallJsonAsync(client, "list_types", new() { ["category"] = "OST_Walls", ["includeLayers"] = true, ["limit"] = 500 });
        return types.GetProperty("data").GetProperty("items").EnumerateArray()
            .First(t => t.GetProperty("element").GetProperty("id").GetInt64() == typeId)
            .GetProperty("layers").Clone();
    }

    private static async Task<List<long>> ProfilesAsync(McpClient client)
    {
        CallToolResult result = await client.CallToolRoutedAsync("list_types", new Dictionary<string, object?> { ["category"] = "OST_ProfileFamilies", ["limit"] = 20 }, cancellationToken: Ct);
        if (result.IsError == true)
        {
            return [];
        }

        using JsonDocument document = JsonDocument.Parse(Text(result));
        return document.RootElement.GetProperty("data").GetProperty("items").EnumerateArray().Select(i => i.GetProperty("element").GetProperty("id").GetInt64()).ToList();
    }

    private static Task ExpectRefusedAsync(McpClient client, Dictionary<string, object?> arguments) => ExpectRefusedAsync(client, "manage_materials", arguments);

    private static Task ExpectTypeRefusedAsync(McpClient client, Dictionary<string, object?> arguments) => ExpectRefusedAsync(client, "manage_types", arguments);

    private static async Task ExpectRefusedAsync(McpClient client, string tool, Dictionary<string, object?> arguments)
    {
        arguments["idempotencyKey"] = Key("refused");
        CallToolResult result = await client.CallToolRoutedAsync("run_write_tool", Gateway(tool, arguments), cancellationToken: Ct);
        result.IsError.Should().BeTrue(tool + " must refuse: " + Text(result));
        await RearmAsync();
    }

    // Deliberate refusals in a row would trip the circuit breaker.
    private static async Task RearmAsync()
    {
        using ClientSession dev = await ConnectDevAsync();
        _ = await dev.Connection.SendRequestAsync(IpcProtocol.DevMethodPrefix + "circuitBreaker", Json("{\"action\":\"rearm\"}"), Ct);
    }

    private static async Task UndoAsync(McpClient client, JsonElement write) =>
        _ = await CallJsonAsync(client, "undo_action", new() { ["callId"] = UndoId(write), ["idempotencyKey"] = Key("undo") });

    private static async Task UndoAllAsync(McpClient client, List<JsonElement> pending)
    {
        for (int i = pending.Count - 1; i >= 0; i--)
        {
            _ = await client.CallToolRoutedAsync("undo_action", new Dictionary<string, object?> { ["callId"] = UndoId(pending[i]), ["idempotencyKey"] = Key("cleanup") }, cancellationToken: Ct);
        }
    }
}
