// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Transport.Discovery;
using BIMproxy.Transport.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace BIMproxy.Revit.IntegrationTests;

/// <summary>
/// Revit 2027 integration tests for <c>create_sheet</c>, <c>place_view_on_sheet</c> on
/// <c>BIMproxy-Test-Building.rvt</c>, called like a real client through the optional tools gateway (ADR 0022).
/// </summary>
public sealed class SheetsInRevitTests
{
    private const int MaxMessageBytes = 16 * 1024 * 1024;
    private const string MutateLevelMethod = IpcProtocol.DevMethodPrefix + "mutateLevel";

    [Fact]
    public async Task Building_model_creates_a_sheet_places_a_plan_and_a_schedule_through_the_gateway_then_undoes()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession devSession = await ConnectDevAsync();

        JsonElement views = await CallSuccessAsync(client, "list_views", new Dictionary<string, object?> { ["limit"] = 200 });
        JsonElement[] viewItems = views.GetProperty("data").GetProperty("items").EnumerateArray().ToArray();
        JsonElement planL00 = viewItems.FirstOrDefault(v => v.GetProperty("viewType").GetString() == "FloorPlan" && v.GetProperty("name").GetString() == "B L00");
        Assert.SkipUnless(planL00.ValueKind == JsonValueKind.Object, "Requires BIMproxy-Test-Building.rvt (floor plan B L00).");
        long planL00Id = planL00.GetProperty("element").GetProperty("id").GetInt64();
        long planL01Id = viewItems.Single(v => v.GetProperty("viewType").GetString() == "FloorPlan" && v.GetProperty("name").GetString() == "B L01")
            .GetProperty("element").GetProperty("id").GetInt64();
        long scheduleId = viewItems.First(v => v.GetProperty("viewType").GetString() == "Schedule").GetProperty("element").GetProperty("id").GetInt64();

        int sheetCountBefore = (await CallSuccessAsync(client, "list_sheets", new Dictionary<string, object?>())).GetProperty("data").GetProperty("totalCount").GetInt32();
        await SaveWorkingCopyAsync(devSession);
        var undoCallIds = new List<string>();

        try
        {
            // 1. The tool is optional: describe_tool says to call it through run_write_tool; run_tool refuses it.
            JsonElement described = await CallSuccessAsync(client, "describe_tool", new Dictionary<string, object?> { ["tool"] = "create_sheet" });
            described.GetProperty("data").GetProperty("callWith").GetString().Should().Be("run_write_tool");
            described.GetProperty("data").GetProperty("toolset").GetString().Should().Be("sheets");
            CallToolResult wrongGateway = await client.CallToolRoutedAsync("run_tool", Gateway("create_sheet", new() { ["name"] = "x" }), cancellationToken: TestContext.Current.CancellationToken);
            wrongGateway.IsError.Should().BeTrue();

            // 2. Dry run: counts the sheet and its title block, model unchanged.
            JsonElement dry = await CallSuccessAsync(client, "run_write_tool", Gateway("create_sheet", new()
            {
                ["number"] = "A-102",
                ["name"] = "Ground floor plan",
                ["dryRun"] = true,
                ["idempotencyKey"] = NewKey("dry-sheet"),
            }));
            dry.GetProperty("data").GetProperty("dryRun").GetBoolean().Should().BeTrue();
            (await GetActiveDocumentIsModifiedAsync(devSession)).Should().BeFalse("dryRun must roll back cleanly");

            // 3. Real sheet with the model's title block.
            JsonElement created = await CallSuccessAsync(client, "run_write_tool", Gateway("create_sheet", new()
            {
                ["number"] = "A-102",
                ["name"] = "Ground floor plan",
                ["idempotencyKey"] = NewKey("sheet"),
            }));
            AssertNoCanaryLeak(created.GetRawText());
            JsonElement createdWrite = created.GetProperty("data");
            undoCallIds.Add(createdWrite.GetProperty("undo").GetProperty("callId").GetString()!);
            JsonElement sheet = createdWrite.GetProperty("data").GetProperty("sheet");
            long sheetId = sheet.GetProperty("element").GetProperty("id").GetInt64();
            sheet.GetProperty("number").GetString().Should().Be("A-102");
            sheet.GetProperty("name").GetString().Should().Be("Ground floor plan");
            createdWrite.GetProperty("data").GetProperty("titleBlock").ValueKind.Should().Be(JsonValueKind.Object);
            createdWrite.GetProperty("data").GetProperty("outline")[0].GetDouble().Should().BeGreaterThan(0.3);

            // 4. Same number again: refused with an actionable hint.
            CallToolResult duplicate = await client.CallToolRoutedAsync("run_write_tool", Gateway("create_sheet", new()
            {
                ["number"] = "a-102",
                ["name"] = "Copy",
                ["idempotencyKey"] = NewKey("dup-sheet"),
            }), cancellationToken: TestContext.Current.CancellationToken);
            duplicate.IsError.Should().BeTrue();
            GetText(duplicate).Should().Contain("invalid_arguments").And.Contain("list_sheets");

            // 5. Place the B L00 plan, centred.
            JsonElement placed = await CallSuccessAsync(client, "run_write_tool", Gateway("place_view_on_sheet", new()
            {
                ["sheetId"] = sheetId,
                ["viewId"] = planL00Id,
                ["idempotencyKey"] = NewKey("place-plan"),
            }));
            JsonElement placedWrite = placed.GetProperty("data");
            undoCallIds.Add(placedWrite.GetProperty("undo").GetProperty("callId").GetString()!);
            placedWrite.GetProperty("data").GetProperty("kind").GetString().Should().Be("viewport");
            placedWrite.GetProperty("data").GetProperty("sheet").GetProperty("placedViewCount").GetInt32().Should().Be(1);

            // 6. The B L01 plan is already on A-101: refused, with the sheet that holds it.
            CallToolResult alreadyPlaced = await client.CallToolRoutedAsync("run_write_tool", Gateway("place_view_on_sheet", new()
            {
                ["sheetId"] = sheetId,
                ["viewId"] = planL01Id,
                ["idempotencyKey"] = NewKey("place-l01"),
            }), cancellationToken: TestContext.Current.CancellationToken);
            alreadyPlaced.IsError.Should().BeTrue();
            GetText(alreadyPlaced).Should().Contain("duplicate_view");

            // 7. A schedule without position: top-left corner of the sheet, 3 cm inside the outline.
            double outlineHeight = createdWrite.GetProperty("data").GetProperty("outline")[1].GetDouble();
            JsonElement schedule = await CallSuccessAsync(client, "run_write_tool", Gateway("place_view_on_sheet", new()
            {
                ["sheetId"] = sheetId,
                ["viewId"] = scheduleId,
                ["idempotencyKey"] = NewKey("place-schedule"),
            }));
            JsonElement scheduleWrite = schedule.GetProperty("data");
            undoCallIds.Add(scheduleWrite.GetProperty("undo").GetProperty("callId").GetString()!);
            scheduleWrite.GetProperty("data").GetProperty("kind").GetString().Should().Be("schedule");
            scheduleWrite.GetProperty("data").GetProperty("sheet").GetProperty("placedViewCount").GetInt32().Should().Be(2, "the plan and the schedule");
            JsonElement schedulePosition = scheduleWrite.GetProperty("data").GetProperty("position");
            schedulePosition[0].GetDouble().Should().BeInRange(0, 0.1, "the schedule goes to the left edge");
            schedulePosition[1].GetDouble().Should().BeGreaterThan(outlineHeight / 2, "the schedule goes to the top edge");

            JsonElement sheets = await CallSuccessAsync(client, "list_sheets", new Dictionary<string, object?>());
            sheets.GetProperty("data").GetProperty("totalCount").GetInt32().Should().Be(sheetCountBefore + 1);

            // 8. Undo the three actions, newest first: the model has its sheets back as before.
            for (int i = undoCallIds.Count - 1; i >= 0; i--)
            {
                _ = await CallSuccessAsync(client, "undo_action", new Dictionary<string, object?>
                {
                    ["callId"] = undoCallIds[i],
                    ["idempotencyKey"] = NewKey("undo-" + i),
                });
            }

            undoCallIds.Clear();
            (await CallSuccessAsync(client, "list_sheets", new Dictionary<string, object?>())).GetProperty("data").GetProperty("totalCount").GetInt32()
                .Should().Be(sheetCountBefore);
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

    private static async Task<bool> GetActiveDocumentIsModifiedAsync(ClientSession session)
    {
        JsonElement raw = await session.Connection.SendRequestAsync(IpcProtocol.HostStatusMethod, ParseJson("{}"), TestContext.Current.CancellationToken);
        HostStatusResult status = raw.Deserialize(ContractsJsonContext.Default.HostStatusResult)!;
        return status.Documents.Single(d => d.IsActive).IsModified;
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
