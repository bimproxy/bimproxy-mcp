// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Contracts.Tools;
using BIMproxy.Transport.Hosting;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using static BIMproxy.Revit.IntegrationTests.AcceptanceSupport;

namespace BIMproxy.Revit.IntegrationTests;

/// <summary>
/// The newer tools answer at the Strict privacy level and leak nothing. Canaries are planted in the working copy, the session
/// is switched to Strict, and each tool is called through <c>run_tool</c> or <c>run_write_tool</c> (writes as dry runs) with
/// arguments that succeed on the Building test model. The call must succeed, its envelope must be stamped "strict", and its raw
/// text must hold no canary fragment. The previous level is restored afterwards.
/// </summary>
public sealed class StrictLevelToolsInRevitTests
{
    [Theory]
    [InlineData("list_fill_patterns")]
    [InlineData("list_color_fill_schemes")]
    [InlineData("get_sketch")]
    [InlineData("get_curtain_grid")]
    [InlineData("manage_fill_patterns")]
    [InlineData("manage_phase_filters")]
    [InlineData("manage_units")]
    [InlineData("manage_energy_settings")]
    [InlineData("manage_parts")]
    [InlineData("edit_slab_shape")]
    [InlineData("modify_grid")]
    [InlineData("manage_export_setups")]
    public async Task The_tool_answers_at_the_strict_level_without_canaries(string tool)
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        LeakFacts facts = await LeakToolSupport.ReadFactsAsync(client);

        // A floor for the slab shape (the facts fall back to a wall when the model has none).
        List<long> floors = await IdsAsync(client, "OST_Floors");
        long floor = floors.FirstOrDefault();
        long grid = 0;
        if (tool == "modify_grid")
        {
            JsonElement[] grids = (await ReadJsonAsync(client, "list_grids", new() { ["limit"] = 5 })).GetProperty("data").GetProperty("items").EnumerateArray().ToArray();
            Assert.SkipUnless(grids.Length > 0, "The active model has no grid to rename.");
            grid = grids[0].GetProperty("element").GetProperty("id").GetInt64();
        }

        if (tool == "edit_slab_shape")
        {
            Assert.SkipUnless(floor != 0, "The active model has no floor.");
        }

        (Dictionary<string, object?> arguments, bool dryRun) = ArgumentsOf(tool, facts, floor, grid);
        bool isRead = ToolCatalog.All.Single(d => d.Name == tool).Risk == RiskLevel.Read;

        string previousLevel = "protected";
        bool switched = false;
        try
        {
            await using CanaryScope canaries = new(client, dev);
            await canaries.SetupAsync(facts.Wall1);

            _ = await dev.Connection.SendRequestAsync(IpcProtocol.DevMethodPrefix + "circuitBreaker", Json("{\"action\":\"rearm\"}"), Ct);
            JsonElement level = await InventoryAsync(dev, new() { ["action"] = "level", ["level"] = "strict" });
            previousLevel = level.GetProperty("previousLevel").GetString() ?? "protected";
            switched = true;

            if (!isRead && dryRun)
            {
                arguments["dryRun"] = true;
            }

            if (!isRead)
            {
                arguments["idempotencyKey"] = Key("strict-" + tool);
            }

            CallToolResult result = await client.CallToolRoutedAsync(isRead ? "run_tool" : "run_write_tool", Gateway(tool, arguments), cancellationToken: Ct);
            string text = Text(result);
            result.IsError.Should().NotBe(true, tool + ": " + text);
            StampOf(text).Should().Be("strict", tool + ": " + text);
            AssertNoCanary(text, tool);
            foreach (string fragment in CanaryFragments)
            {
                text.Contains(fragment, StringComparison.OrdinalIgnoreCase).Should().BeFalse("{0} must not hold '{1}'", tool, fragment);
            }
        }
        finally
        {
            if (switched)
            {
                _ = await InventoryAsync(dev, new() { ["action"] = "level", ["level"] = previousLevel });
            }
        }
    }

    private static (Dictionary<string, object?> Arguments, bool DryRun) ArgumentsOf(string tool, LeakFacts facts, long floor, long grid) => tool switch
    {
        "list_fill_patterns" => (new() { ["includeGrids"] = true, ["includeUsage"] = true, ["limit"] = 20 }, false),
        "list_color_fill_schemes" => (new() { ["limit"] = 20 }, false),
        "get_sketch" => (new() { ["ids"] = new[] { facts.SketchOwner } }, false),
        "get_curtain_grid" => (new() { ["ids"] = new[] { facts.Wall1 } }, false),
        "manage_fill_patterns" => (new() { ["operations"] = new object[] { new Dictionary<string, object?> { ["op"] = "create", ["name"] = "Strict pattern", ["target"] = "drafting", ["angle"] = 45.0, ["spacing"] = 0.003 } } }, true),
        "manage_phase_filters" => (new() { ["operations"] = new object[] { new Dictionary<string, object?> { ["op"] = "create", ["name"] = "Strict phase filter", ["presentation"] = new Dictionary<string, object?> { ["demolished"] = "by_category" } } } }, true),
        "manage_units" => (new() { ["operation"] = "list" }, false),
        "manage_energy_settings" => (new() { ["operation"] = "list" }, false),
        "manage_parts" => (new() { ["operation"] = "list" }, false),
        "edit_slab_shape" => (new() { ["id"] = floor, ["operation"] = "list" }, false),
        "modify_grid" => (new() { ["id"] = grid, ["name"] = "Strict grid" }, true),
        "manage_export_setups" => (new() { ["operation"] = "create", ["kind"] = "dwg", ["name"] = "Strict setup" }, true),
        _ => throw new ArgumentOutOfRangeException(nameof(tool), tool, "No arguments are defined for this tool."),
    };

    private static string? StampOf(string text)
    {
        using JsonDocument document = JsonDocument.Parse(text);
        return document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty("privacy", out JsonElement stamp) && stamp.ValueKind == JsonValueKind.String
            ? stamp.GetString()
            : null;
    }

    private static async Task<JsonElement> InventoryAsync(ClientSession dev, Dictionary<string, object?> arguments) =>
        await dev.Connection.SendRequestAsync(IpcProtocol.DevMethodPrefix + "canaryInventory", Json(JsonSerializer.Serialize(arguments)), Ct);
}
