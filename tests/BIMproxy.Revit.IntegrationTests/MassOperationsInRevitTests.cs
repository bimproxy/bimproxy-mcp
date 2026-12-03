// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Transport.Discovery;
using BIMproxy.Transport.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace BIMproxy.Revit.IntegrationTests;

/// <summary>
/// Revit 2027 integration tests for <c>rename_elements</c>, <c>renumber</c> on <c>BIMproxy-Test-Building.rvt</c>:
/// rule and explicit renaming with a name swap, duplicate refused, door marks and sheet numbers renumbered (swap inside
/// the list, clash outside the list refused), everything undone.
/// </summary>
public sealed class MassOperationsInRevitTests
{
    private const int MaxMessageBytes = 16 * 1024 * 1024;
    private const string MutateLevelMethod = IpcProtocol.DevMethodPrefix + "mutateLevel";

    [Fact]
    public async Task Building_model_renames_views_renumbers_doors_and_sheets_then_undoes()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession devSession = await ConnectDevAsync();

        Dictionary<string, long> plans = await FloorPlansAsync(client);
        Assert.SkipUnless(plans.ContainsKey("B L00") && plans.ContainsKey("B L01"), "Requires BIMproxy-Test-Building.rvt (floor plans B L00, B L01).");
        await SaveWorkingCopyAsync(devSession);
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
            GetText(clash).Should().Contain("outside the list");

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

            await SaveWorkingCopyAsync(devSession);
        }
    }

    private static async Task<Dictionary<string, long>> FloorPlansAsync(McpClient client)
    {
        JsonElement views = await CallSuccessAsync(client, "list_views", new Dictionary<string, object?> { ["limit"] = 200 });
        return views.GetProperty("data").GetProperty("items").EnumerateArray()
            .Where(v => v.GetProperty("viewType").GetString() == "FloorPlan")
            .ToDictionary(v => v.GetProperty("name").GetString()!, v => v.GetProperty("element").GetProperty("id").GetInt64());
    }

    private static Dictionary<string, object?> Gateway(string tool, Dictionary<string, object?> arguments) =>
        new() { ["tool"] = tool, ["arguments"] = arguments };

    private static string NewKey(string prefix) => "test-" + prefix + "-" + Guid.NewGuid().ToString("N");

    private static string GetText(CallToolResult result) =>
        result.Content.OfType<TextContentBlock>().Single().Text;

    private static void AssertNoCanaryLeak(string rawJson) =>
        rawJson.Should().NotContainEquivalentOf("Canary").And.NotContainEquivalentOf("Canari");

    private static async Task<JsonElement> CallSuccessAsync(McpClient client, string tool, Dictionary<string, object?> arguments)
    {
        CallToolResult result = await client.CallToolRoutedAsync(tool, arguments, cancellationToken: TestContext.Current.CancellationToken);
        string text = GetText(result);
        result.IsError.Should().NotBe(true, text);
        using JsonDocument document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    private static async Task SaveWorkingCopyAsync(ClientSession session) =>
        await session.Connection.SendRequestAsync(MutateLevelMethod, ParseJson("{\"action\":\"save\"}"), TestContext.Current.CancellationToken);

    private static async Task<ClientSession> ConnectDevAsync()
    {
        IReadOnlyList<SessionInfo> sessions = new SessionStore().ListLive();
        sessions.Should().NotBeEmpty("Revit 2027 must be running with the deployed Debug add-in");
        return await PipeClient.ConnectAsync(
            sessions[0],
            "BIMproxy.IntegrationTests",
            "0",
            MaxMessageBytes,
            TimeSpan.FromSeconds(10),
            NullLogger.Instance,
            TestContext.Current.CancellationToken);
    }

    private static JsonElement ParseJson(string json)
    {
        using JsonDocument doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    private static Task<McpClient> StartServerAsync()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("BIMPROXY_INTEGRATION") == "1", "Integration tests run with scripts/test.ps1 -Integration, against Revit 2027.");
        var transport = new StdioClientTransport(new StdioClientTransportOptions
        {
            Name = "bimproxy-integration",
            Command = "dotnet",
            Arguments = [Path.Combine(AppContext.BaseDirectory, "BIMproxy.Server.dll")],
        });
        return McpClient.CreateAsync(transport, cancellationToken: TestContext.Current.CancellationToken);
    }
}
