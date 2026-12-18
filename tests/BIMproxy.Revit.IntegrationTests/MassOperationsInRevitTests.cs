// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using BIMproxy.Transport.Hosting;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using static BIMproxy.Revit.IntegrationTests.AcceptanceSupport;

namespace BIMproxy.Revit.IntegrationTests;

/// <summary>
/// Revit 2027 integration tests for <c>rename_elements</c>, <c>renumber</c> on <c>BIMproxy-Test-Building.rvt</c>:
/// rule and explicit renaming with a name swap, duplicate refused, door marks and sheet numbers renumbered (swap inside
/// the list, clash outside the list refused), everything undone.
/// </summary>
public sealed class MassOperationsInRevitTests
{
    [Fact]
    public async Task Building_model_renames_views_renumbers_doors_and_sheets_then_undoes()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession devSession = await ConnectDevAsync();

        Dictionary<string, long> plans = await FloorPlansAsync(client);
        Assert.SkipUnless(plans.ContainsKey("B L00") && plans.ContainsKey("B L01"), "Requires BIMproxy-Test-Building.rvt (floor plans B L00, B L01).");
        await SaveAsync(devSession);
        var undoCallIds = new List<string>();

        try
        {
            long[] planIds = [plans["B L00"], plans["B L01"], plans["B Roof"]];

            // 1. Rule: dry run previews, then "B " becomes "Niveau ".
            JsonElement dry = await CallSuccessAsync(client, "rename_elements", new Dictionary<string, object?>
            {
                ["ids"] = planIds,
                ["find"] = "B ",
                ["replace"] = "Niveau ",
                ["dryRun"] = true,
                ["idempotencyKey"] = NewKey("dry-rename"),
            });
            dry.GetProperty("data").GetProperty("data").GetProperty("items").EnumerateArray().Select(i => i.GetProperty("name").GetString())
                .Should().Equal("Niveau L00", "Niveau L01", "Niveau Roof");
            (await FloorPlansAsync(client)).Should().ContainKey("B L00", "dry run changes nothing");

            JsonElement renamed = await CallSuccessAsync(client, "rename_elements", new Dictionary<string, object?>
            {
                ["ids"] = planIds,
                ["find"] = "B ",
                ["replace"] = "Niveau ",
                ["idempotencyKey"] = NewKey("rename"),
            });
            AssertNoCanaryLeak(renamed.GetRawText());
            undoCallIds.Add(renamed.GetProperty("data").GetProperty("undo").GetProperty("callId").GetString()!);
            renamed.GetProperty("data").GetProperty("data").GetProperty("changedCount").GetInt32().Should().Be(3);
            (await FloorPlansAsync(client)).Keys.Should().Contain(["Niveau L00", "Niveau L01", "Niveau Roof"]);

            // 2. Explicit names swapped between two plans.
            JsonElement swapped = await CallSuccessAsync(client, "rename_elements", new Dictionary<string, object?>
            {
                ["items"] = new[]
                {
                    new Dictionary<string, object?> { ["id"] = plans["B L00"], ["name"] = "Niveau L01" },
                    new Dictionary<string, object?> { ["id"] = plans["B L01"], ["name"] = "Niveau L00" },
                },
                ["idempotencyKey"] = NewKey("swap"),
            });
            undoCallIds.Add(swapped.GetProperty("data").GetProperty("undo").GetProperty("callId").GetString()!);
            (await FloorPlansAsync(client))["Niveau L01"].Should().Be(plans["B L00"]);

            // 3. Two plans with the same new name: refused.
            CallToolResult duplicate = await client.CallToolRoutedAsync("rename_elements", new Dictionary<string, object?>
            {
                ["items"] = new[]
                {
                    new Dictionary<string, object?> { ["id"] = plans["B L00"], ["name"] = "Same" },
                    new Dictionary<string, object?> { ["id"] = plans["B L01"], ["name"] = "Same" },
                },
                ["idempotencyKey"] = NewKey("dup"),
            }, cancellationToken: TestContext.Current.CancellationToken);
            duplicate.IsError.Should().BeTrue();

            // 4. Door marks D01..D04 in id order.
            JsonElement doors = await CallSuccessAsync(client, "query_elements", new Dictionary<string, object?> { ["categories"] = new[] { "OST_Doors" }, ["fields"] = Array.Empty<string>() });
            long[] doorIds = doors.GetProperty("data").GetProperty("items").EnumerateArray().Select(d => d.GetProperty("element").GetProperty("id").GetInt64()).ToArray();
            doorIds.Should().HaveCount(4);
            JsonElement marks = await CallSuccessAsync(client, "renumber", new Dictionary<string, object?>
            {
                ["ids"] = doorIds,
                ["target"] = "mark",
                ["prefix"] = "D",
                ["digits"] = 2,
                ["idempotencyKey"] = NewKey("marks"),
            });
            undoCallIds.Add(marks.GetProperty("data").GetProperty("undo").GetProperty("callId").GetString()!);
            marks.GetProperty("data").GetProperty("data").GetProperty("parameter").GetString().Should().Be("ALL_MODEL_MARK");
            marks.GetProperty("data").GetProperty("data").GetProperty("items").EnumerateArray().Select(i => i.GetProperty("value").GetString())
                .Should().Equal("D01", "D02", "D03", "D04");

            // 5. Sheets: a second sheet A-102, a clash outside the list is refused, then the two numbers are swapped.
            JsonElement sheets = await CallSuccessAsync(client, "list_sheets", new Dictionary<string, object?>());
            long a101 = sheets.GetProperty("data").GetProperty("items").EnumerateArray().Single(s => s.GetProperty("number").GetString() == "A-101").GetProperty("element").GetProperty("id").GetInt64();
            JsonElement created = await CallSuccessAsync(client, "run_write_tool", Gateway("create_sheet", new()
            {
                ["number"] = "A-102",
                ["name"] = "Second",
                ["noTitleBlock"] = true,
                ["idempotencyKey"] = NewKey("sheet"),
            }));
            undoCallIds.Add(created.GetProperty("data").GetProperty("undo").GetProperty("callId").GetString()!);
            long a102 = created.GetProperty("data").GetProperty("data").GetProperty("sheet").GetProperty("element").GetProperty("id").GetInt64();

            CallToolResult clash = await client.CallToolRoutedAsync("renumber", new Dictionary<string, object?>
            {
                ["ids"] = new[] { a101 },
                ["target"] = "number",
                ["prefix"] = "A-",
                ["start"] = 102,
                ["idempotencyKey"] = NewKey("clash"),
            }, cancellationToken: TestContext.Current.CancellationToken);
            clash.IsError.Should().BeTrue();
            Text(clash).Should().Contain("outside the list");

            JsonElement swappedSheets = await CallSuccessAsync(client, "renumber", new Dictionary<string, object?>
            {
                ["ids"] = new[] { a102, a101 },
                ["target"] = "number",
                ["prefix"] = "A-",
                ["start"] = 101,
                ["idempotencyKey"] = NewKey("sheets"),
            });
            undoCallIds.Add(swappedSheets.GetProperty("data").GetProperty("undo").GetProperty("callId").GetString()!);
            JsonElement after = await CallSuccessAsync(client, "list_sheets", new Dictionary<string, object?>());
            after.GetProperty("data").GetProperty("items").EnumerateArray()
                .Single(s => s.GetProperty("element").GetProperty("id").GetInt64() == a101).GetProperty("number").GetString().Should().Be("A-102");

            // 6. Undo everything, newest first: names and numbers are back.
            for (int i = undoCallIds.Count - 1; i >= 0; i--)
            {
                _ = await CallSuccessAsync(client, "undo_action", new Dictionary<string, object?>
                {
                    ["callId"] = undoCallIds[i],
                    ["idempotencyKey"] = NewKey("undo-" + i),
                });
            }

            undoCallIds.Clear();
            (await FloorPlansAsync(client)).Keys.Should().Contain(["B L00", "B L01", "B Roof"]);
            JsonElement restored = await CallSuccessAsync(client, "list_sheets", new Dictionary<string, object?>());
            restored.GetProperty("data").GetProperty("items").EnumerateArray().Select(s => s.GetProperty("number").GetString()).Should().Equal("A-101");
        }
        finally
        {
            for (int i = undoCallIds.Count - 1; i >= 0; i--)
            {
                _ = await client.CallToolRoutedAsync(
                    "undo_action",
                    new Dictionary<string, object?> { ["callId"] = undoCallIds[i], ["idempotencyKey"] = NewKey("cleanup-" + i) },
                    cancellationToken: TestContext.Current.CancellationToken);
            }

            await SaveAsync(devSession);
        }
    }

    private static async Task<Dictionary<string, long>> FloorPlansAsync(McpClient client)
    {
        JsonElement views = await CallSuccessAsync(client, "list_views", new Dictionary<string, object?> { ["limit"] = 200 });
        return views.GetProperty("data").GetProperty("items").EnumerateArray()
            .Where(v => v.GetProperty("viewType").GetString() == "FloorPlan")
            .ToDictionary(v => v.GetProperty("name").GetString()!, v => v.GetProperty("element").GetProperty("id").GetInt64());
    }

    private static string NewKey(string prefix) => "test-" + prefix + "-" + Guid.NewGuid().ToString("N");

    private static void AssertNoCanaryLeak(string rawJson) =>
        rawJson.Should().NotContainEquivalentOf("Canary").And.NotContainEquivalentOf("Canari");

    private static async Task<JsonElement> CallSuccessAsync(McpClient client, string tool, Dictionary<string, object?> arguments)
    {
        CallToolResult result = await client.CallToolRoutedAsync(tool, arguments, cancellationToken: TestContext.Current.CancellationToken);
        string text = Text(result);
        result.IsError.Should().NotBe(true, text);
        using JsonDocument document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }
}
