// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using BIMproxy.Transport.Hosting;
using ModelContextProtocol.Client;
using static BIMproxy.Revit.IntegrationTests.AcceptanceSupport;

namespace BIMproxy.Revit.IntegrationTests;

/// <summary>
/// Revit 2027 integration tests for fill patterns (<c>list_fill_patterns</c>, <c>manage_fill_patterns</c>), the object styles of
/// a category (<c>list_line_styles</c> with a category, <c>manage_line_styles</c> category operations) and the options of
/// <c>create_text_note</c>. Every write is undone back to the exact start.
/// </summary>
public sealed class AnnotationStylesInRevitTests
{
    [Fact]
    public async Task Fill_patterns_are_created_read_back_changed_and_undone_in_one_action()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        await SaveAsync(dev);
        string suffix = Guid.NewGuid().ToString("N")[..6];
        string hatch = "BIMproxy hatch " + suffix;
        string cross = "BIMproxy cross " + suffix;
        string custom = "BIMproxy custom " + suffix;
        int start = await CountAsync(client);
        var pending = new List<JsonElement>();

        try
        {
            // A dry run changes nothing.
            JsonElement dry = await WriteJsonAsync(client, "manage_fill_patterns", new()
            {
                ["operations"] = new object[] { Hatch(hatch) },
                ["dryRun"] = true,
            });
            dry.GetProperty("data").GetProperty("data").GetProperty("createdCount").GetInt32().Should().Be(1);
            (await CountAsync(client)).Should().Be(start);

            JsonElement created = await WriteJsonAsync(client, "manage_fill_patterns", new()
            {
                ["operations"] = new object[]
                {
                    Hatch(hatch),
                    new Dictionary<string, object?> { ["op"] = "create", ["name"] = cross, ["target"] = "model", ["angle"] = 30.0, ["spacing"] = 0.2, ["spacing2"] = 0.2 },
                    new Dictionary<string, object?>
                    {
                        ["op"] = "create",
                        ["name"] = custom,
                        ["target"] = "drafting",
                        ["grids"] = new object[]
                        {
                            new Dictionary<string, object?> { ["angle"] = 0.0, ["offset"] = 0.004, ["segments"] = new[] { 0.006, 0.002 } },
                            new Dictionary<string, object?> { ["angle"] = 90.0, ["offset"] = 0.004, ["shift"] = 0.001 },
                        },
                    },
                },
            });
            pending.Add(created);
            (await CountAsync(client)).Should().Be(start + 3);

            JsonElement listed = await ReadJsonAsync(client, "list_fill_patterns", new() { ["nameContains"] = suffix, ["includeGrids"] = true, ["includeUsage"] = true });
            JsonElement[] items = listed.GetProperty("data").GetProperty("items").EnumerateArray().ToArray();
            items.Should().HaveCount(3);
            JsonElement hatchItem = items.Single(i => i.GetProperty("name").GetString() == hatch);
            hatchItem.GetProperty("kind").GetString().Should().Be("parallel");
            hatchItem.GetProperty("target").GetString().Should().Be("drafting");
            JsonElement grid = hatchItem.GetProperty("grids")[0];
            grid.GetProperty("angle").GetDouble().Should().BeApproximately(45, 1e-6);
            grid.GetProperty("offset").GetDouble().Should().BeApproximately(0.003, 1e-6);
            items.Single(i => i.GetProperty("name").GetString() == cross).GetProperty("kind").GetString().Should().Be("crosshatch");
            items.Single(i => i.GetProperty("name").GetString() == custom).GetProperty("kind").GetString().Should().Be("custom");

            // Update, rename and duplicate in one request; the same name twice is refused.
            JsonElement changed = await WriteJsonAsync(client, "manage_fill_patterns", new()
            {
                ["operations"] = new object[]
                {
                    new Dictionary<string, object?> { ["op"] = "update", ["name"] = hatch, ["target"] = "drafting", ["angle"] = 60.0, ["spacing"] = 0.005 },
                    new Dictionary<string, object?> { ["op"] = "rename", ["name"] = hatch, ["target"] = "drafting", ["newName"] = hatch + " renamed" },
                    new Dictionary<string, object?> { ["op"] = "duplicate", ["name"] = hatch + " renamed", ["target"] = "drafting", ["newName"] = hatch + " copy" },
                },
            });
            pending.Add(changed);
            (await CountAsync(client)).Should().Be(start + 4);
            JsonElement renamed = (await ReadJsonAsync(client, "list_fill_patterns", new() { ["nameContains"] = hatch + " renamed", ["includeGrids"] = true }))
                .GetProperty("data").GetProperty("items")[0];
            renamed.GetProperty("grids")[0].GetProperty("angle").GetDouble().Should().BeApproximately(60, 1e-6);

            CallToolResultProbe duplicate = await ProbeAsync(client, new Dictionary<string, object?> { ["op"] = "create", ["name"] = cross, ["target"] = "model", ["angle"] = 10.0, ["spacing"] = 0.1 });
            duplicate.IsError.Should().BeTrue();
            duplicate.Text.Should().Contain("Operation 0");

            // Undo in reverse order: back to the start.
            await UndoAsync(client, pending[^1]);
            pending.RemoveAt(pending.Count - 1);
            await UndoAsync(client, pending[^1]);
            pending.RemoveAt(pending.Count - 1);
            (await CountAsync(client)).Should().Be(start);
        }
        finally
        {
            for (int i = pending.Count - 1; i >= 0; i--)
            {
                _ = await client.CallToolRoutedAsync("undo_action", new Dictionary<string, object?> { ["callId"] = UndoId(pending[i]), ["idempotencyKey"] = Key("cleanup") }, cancellationToken: Ct);
            }

            await SaveAsync(dev);
        }
    }

    [Fact]
    public async Task A_subcategory_is_created_with_weights_and_a_category_colour_is_restored_by_undo()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        await SaveAsync(dev);
        string name = "BIMproxy subcategory " + Guid.NewGuid().ToString("N")[..6];
        var pending = new List<JsonElement>();

        try
        {
            JsonElement before = await ReadJsonAsync(client, "list_line_styles", new() { ["category"] = "OST_Walls", ["limit"] = 500 });
            JsonElement wallStyle = before.GetProperty("data").GetProperty("items")[0];
            string originalColor = wallStyle.GetProperty("color").GetString()!;
            int count = before.GetProperty("data").GetProperty("totalCount").GetInt32();

            JsonElement created = await WriteJsonAsync(client, "manage_line_styles", new()
            {
                ["operations"] = new object[]
                {
                    new Dictionary<string, object?> { ["op"] = "create_subcategory", ["category"] = "OST_Walls", ["name"] = name, ["color"] = "#336699", ["weight"] = 3, ["cutWeight"] = 5 },
                    new Dictionary<string, object?> { ["op"] = "update_category_style", ["category"] = "OST_Walls", ["color"] = "#112233" },
                },
            });
            pending.Add(created);

            JsonElement after = await ReadJsonAsync(client, "list_line_styles", new() { ["category"] = "OST_Walls", ["limit"] = 500 });
            after.GetProperty("data").GetProperty("totalCount").GetInt32().Should().Be(count + 1);
            JsonElement sub = after.GetProperty("data").GetProperty("items").EnumerateArray().Single(i => i.GetProperty("name").GetString() == name);
            sub.GetProperty("color").GetString().Should().Be("#336699");
            sub.GetProperty("projectionWeight").GetInt32().Should().Be(3);
            after.GetProperty("data").GetProperty("items")[0].GetProperty("color").GetString().Should().Be("#112233");

            await UndoAsync(client, pending[^1]);
            pending.RemoveAt(pending.Count - 1);
            JsonElement restored = await ReadJsonAsync(client, "list_line_styles", new() { ["category"] = "OST_Walls", ["limit"] = 500 });
            restored.GetProperty("data").GetProperty("totalCount").GetInt32().Should().Be(count);
            restored.GetProperty("data").GetProperty("items")[0].GetProperty("color").GetString().Should().Be(originalColor);
        }
        finally
        {
            for (int i = pending.Count - 1; i >= 0; i--)
            {
                _ = await client.CallToolRoutedAsync("undo_action", new Dictionary<string, object?> { ["callId"] = UndoId(pending[i]), ["idempotencyKey"] = Key("cleanup") }, cancellationToken: Ct);
            }

            await SaveAsync(dev);
        }
    }

    [Fact]
    public async Task A_text_note_takes_a_width_a_rotation_and_leaders()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        JsonElement views = await CallJsonAsync(client, "list_views", new() { ["viewType"] = "FloorPlan" });
        JsonElement plan = views.GetProperty("data").GetProperty("items").EnumerateArray().FirstOrDefault();
        Assert.SkipUnless(plan.ValueKind == JsonValueKind.Object, "Requires a model with a floor plan view.");
        long planId = plan.GetProperty("element").GetProperty("id").GetInt64();
        await SaveAsync(dev);

        JsonElement note = await WriteJsonAsync(client, "create_text_note", new()
        {
            ["viewId"] = planId,
            ["text"] = "BIMproxy text note with a leader",
            ["position"] = new[] { 2.0, 2.0 },
            ["width"] = 0.06,
            ["rotation"] = 90.0,
            ["leaders"] = new object[] { new Dictionary<string, object?> { ["side"] = "left", ["end"] = new[] { 4.0, 4.0 } } },
        });
        try
        {
            note.GetProperty("data").GetProperty("data").GetProperty("note").GetProperty("id").GetInt64().Should().BeGreaterThan(0);
        }
        finally
        {
            _ = await client.CallToolRoutedAsync("undo_action", new Dictionary<string, object?> { ["callId"] = UndoId(note), ["idempotencyKey"] = Key("cleanup") }, cancellationToken: Ct);
            await SaveAsync(dev);
        }
    }

    private static Dictionary<string, object?> Hatch(string name) =>
        new() { ["op"] = "create", ["name"] = name, ["target"] = "drafting", ["angle"] = 45.0, ["spacing"] = 0.003 };

    private static async Task<int> CountAsync(McpClient client) =>
        (await ReadJsonAsync(client, "list_fill_patterns", new() { ["limit"] = 500 })).GetProperty("data").GetProperty("totalCount").GetInt32();

    private static async Task UndoAsync(McpClient client, JsonElement write) =>
        _ = await CallJsonAsync(client, "undo_action", new() { ["callId"] = UndoId(write), ["idempotencyKey"] = Key("undo") });

    private static async Task<CallToolResultProbe> ProbeAsync(McpClient client, Dictionary<string, object?> operation)
    {
        var arguments = new Dictionary<string, object?> { ["operations"] = new[] { operation }, ["idempotencyKey"] = Key("probe") };
        ModelContextProtocol.Protocol.CallToolResult result = await client.CallToolRoutedAsync("run_write_tool", Gateway("manage_fill_patterns", arguments), cancellationToken: Ct);
        return new CallToolResultProbe(result.IsError == true, Text(result));
    }

    private sealed record CallToolResultProbe(bool IsError, string Text);
}
