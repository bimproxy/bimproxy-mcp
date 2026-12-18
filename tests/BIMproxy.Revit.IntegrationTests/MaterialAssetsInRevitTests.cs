// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using BIMproxy.Transport.Hosting;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using static BIMproxy.Revit.IntegrationTests.AcceptanceSupport;

namespace BIMproxy.Revit.IntegrationTests;

/// <summary>
/// Revit 2027 integration tests for material assets on <c>BIMproxy-Test-Building.rvt</c>: the asset values come back in
/// SI units with 'includeAssets'; 'set_appearance' edits a copy of a shared appearance asset (the other material keeps its values),
/// refuses texture paths outside the allowed folders, and every step is undone back to the exact start values.
/// </summary>
public sealed class MaterialAssetsInRevitTests
{
    private const string FolderAlias = "test";

    // A 1x1 PNG.
    private static readonly byte[] TinyPng = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");

    [Fact]
    public async Task Asset_values_are_read_and_the_appearance_is_edited_on_a_copy_then_undone_to_the_start()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        JsonElement levels = await CallJsonAsync(client, "list_levels", new());
        Assert.SkipUnless(levels.GetProperty("data").GetProperty("items").GetArrayLength() > 0, "Requires BIMproxy-Test-Building.rvt.");
        await SaveAsync(dev);

        // 1. includeAssets: SI values, and no texture path (only aliases) in the response.
        JsonElement all = await ReadJsonAsync(client, "list_materials", new() { ["limit"] = 500, ["includeAssets"] = true });
        JsonElement[] items = all.GetProperty("data").GetProperty("items").EnumerateArray().ToArray();
        items.Any(m => Has(m, "appearance")).Should().BeTrue("some material has an appearance asset");
        JsonElement[] thermal = items.Where(m => Has(m, "thermal")).ToArray();
        foreach (JsonElement material in thermal.Take(20))
        {
            double conductivity = material.GetProperty("assets").GetProperty("thermal").GetProperty("conductivityWPerMK").GetDouble();
            conductivity.Should().BeInRange(0, 500, "a thermal conductivity is returned in W/(m.K), not in internal feet-based units");
        }

        all.GetRawText().Should().NotContain(Path.GetTempPath().TrimEnd('\\'), "full paths never leave BIMproxy");

        JsonElement[] sources = items.Where(m => Has(m, "appearance") && m.GetProperty("assets").GetProperty("appearance").TryGetProperty("color", out _)).ToArray();
        Assert.SkipUnless(sources.Length > 0, "Requires a material with a Generic appearance asset.");
        long sourceId = sources[0].GetProperty("element").GetProperty("id").GetInt64();
        JsonElement sourceAppearance = sources[0].GetProperty("assets").GetProperty("appearance");
        long sourceAsset = sourceAppearance.GetProperty("assetId").GetInt64();
        string sourceColor = sourceAppearance.GetProperty("color").GetString()!;

        string suffix = Guid.NewGuid().ToString("N")[..6];
        string folder = Path.Combine(TestInstance.OutputFolder, "bimproxy-test-" + suffix);
        _ = Directory.CreateDirectory(folder);
        await File.WriteAllBytesAsync(Path.Combine(folder, "tex.png"), TinyPng, Ct);
        string previousFolders = await SetFoldersAsync(dev, "[{\"alias\":\"" + FolderAlias + "\",\"path\":" + JsonSerializer.Serialize(folder) + ",\"write\":true}]");
        var pending = new List<JsonElement>();
        try
        {
            // 2. A new material that shares the appearance asset of the source (the asset is now shared).
            JsonElement created = await WriteJsonAsync(client, "manage_materials", new() { ["operation"] = "create", ["name"] = "BIMproxy Test " + suffix });
            pending.Add(created);
            long target = created.GetProperty("data").GetProperty("data").GetProperty("materials")[0].GetProperty("element").GetProperty("id").GetInt64();
            JsonElement shared = await WriteJsonAsync(client, "manage_materials", new() { ["operation"] = "set_assets", ["materialId"] = target, ["fromMaterialId"] = sourceId, ["aspects"] = new[] { "appearance" } });
            pending.Add(shared);
            (await AppearanceAsync(client, target)).GetProperty("assetId").GetInt64().Should().Be(sourceAsset);

            // 3. Refused: no change at all, a texture outside the allowed folders, and a shared asset with duplicateIfShared false.
            await ExpectRefusedAsync(client, new() { ["operation"] = "set_appearance", ["materialId"] = target });
            await ExpectRefusedAsync(client, new() { ["operation"] = "set_appearance", ["materialId"] = target, ["textureFolder"] = FolderAlias, ["texturePath"] = "../escape.png" });
            await ExpectRefusedAsync(client, new() { ["operation"] = "set_appearance", ["materialId"] = target, ["textureFolder"] = "not-allowed", ["texturePath"] = "tex.png" });
            await ExpectRefusedAsync(client, new() { ["operation"] = "set_appearance", ["materialId"] = target, ["appearanceColor"] = "#112233", ["duplicateIfShared"] = false });

            // 4. A dry run changes nothing.
            _ = await WriteJsonAsync(client, "manage_materials", new() { ["operation"] = "set_appearance", ["materialId"] = target, ["appearanceColor"] = "#112233", ["dryRun"] = true });
            (await AppearanceAsync(client, target)).GetProperty("assetId").GetInt64().Should().Be(sourceAsset, "a dry run edits nothing");

            // 5. The real edit works on a copy: the source keeps its colour.
            JsonElement edited = await WriteJsonAsync(client, "manage_materials", new()
            {
                ["operation"] = "set_appearance",
                ["materialId"] = target,
                ["appearanceColor"] = "#112233",
                ["appearanceTransparency"] = 30,
                ["glossiness"] = 40,
                ["textureFolder"] = FolderAlias,
                ["texturePath"] = "tex.png",
            });
            pending.Add(edited);
            JsonElement after = await AppearanceAsync(client, target);
            after.GetProperty("assetId").GetInt64().Should().NotBe(sourceAsset, "a shared asset is copied first");
            after.GetProperty("color").GetString().Should().Be("#112233");
            after.GetProperty("transparencyPercent").GetDouble().Should().BeApproximately(30, 0.01);
            after.GetProperty("glossinessPercent").GetDouble().Should().BeApproximately(40, 0.01);
            after.GetProperty("texture").GetString().Should().MatchRegex("^FILE_[0-9]+$", "texture paths are file paths: always aliased (ADR 0016)").And.NotContain(folder);
            (await AppearanceAsync(client, sourceId)).GetProperty("color").GetString().Should().Be(sourceColor, "the other material did not change");

            // 6. Undo the edit: the target shares the source asset again with the exact source values.
            await UndoAsync(client, edited);
            pending.Remove(edited);
            JsonElement undone = await AppearanceAsync(client, target);
            undone.GetProperty("assetId").GetInt64().Should().Be(sourceAsset);
            undone.GetProperty("color").GetString().Should().Be(sourceColor);
            undone.TryGetProperty("texture", out JsonElement texture).Should().Be(sourceAppearance.TryGetProperty("texture", out JsonElement sourceTexture));
            if (texture.ValueKind == JsonValueKind.String)
            {
                texture.GetString().Should().Be(sourceTexture.GetString());
            }

            // 7. An unshared asset is edited in place and restored exactly on undo.
            JsonElement duplicated = await WriteJsonAsync(client, "manage_materials", new() { ["operation"] = "set_appearance", ["materialId"] = target, ["appearanceColor"] = "#FFFFFF" });
            pending.Add(duplicated);
            JsonElement inPlace = await WriteJsonAsync(client, "manage_materials", new() { ["operation"] = "set_appearance", ["materialId"] = target, ["appearanceColor"] = "#445566", ["glossiness"] = 10 });
            pending.Add(inPlace);
            (await AppearanceAsync(client, target)).GetProperty("color").GetString().Should().Be("#445566");
            await UndoAsync(client, inPlace);
            pending.Remove(inPlace);
            (await AppearanceAsync(client, target)).GetProperty("color").GetString().Should().Be("#FFFFFF");
        }
        finally
        {
            for (int i = pending.Count - 1; i >= 0; i--)
            {
                _ = await client.CallToolRoutedAsync("undo_action", new Dictionary<string, object?> { ["callId"] = UndoId(pending[i]), ["idempotencyKey"] = Key("cleanup") }, cancellationToken: Ct);
            }

            _ = await SetFoldersAsync(dev, previousFolders);
            Directory.Delete(folder, recursive: true);
            await SaveAsync(dev);
        }

        JsonElement end = await AppearanceAsync(client, sourceId);
        end.GetProperty("color").GetString().Should().Be(sourceColor);
        end.GetProperty("assetId").GetInt64().Should().Be(sourceAsset);
    }

    private static bool Has(JsonElement material, string kind) =>
        material.TryGetProperty("assets", out JsonElement assets) && assets.TryGetProperty(kind, out _);

    private static async Task<JsonElement> AppearanceAsync(McpClient client, long materialId)
    {
        JsonElement result = await ReadJsonAsync(client, "list_materials", new() { ["ids"] = new[] { materialId }, ["includeAssets"] = true });
        return result.GetProperty("data").GetProperty("items")[0].GetProperty("assets").GetProperty("appearance").Clone();
    }

    private static async Task ExpectRefusedAsync(McpClient client, Dictionary<string, object?> arguments)
    {
        arguments["idempotencyKey"] = Key("refused");
        CallToolResult result = await client.CallToolRoutedAsync("run_write_tool", Gateway("manage_materials", arguments), cancellationToken: Ct);
        result.IsError.Should().BeTrue("the request must be refused: " + Text(result));
    }

    private static async Task UndoAsync(McpClient client, JsonElement write) =>
        _ = await CallJsonAsync(client, "undo_action", new() { ["callId"] = UndoId(write), ["idempotencyKey"] = Key("undo") });
}
