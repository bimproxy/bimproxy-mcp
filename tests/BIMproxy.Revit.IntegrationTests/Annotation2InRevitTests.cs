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
/// Revit 2027 integration tests for annotation 2 on <c>BIMproxy-Test-Building.rvt</c> (plan B L01, sheet A-101),
/// through the optional tools gateway: tag rooms and doors in one call, find the gaps before and after, draw a line and a
/// filled region, create a revision, assign it to a sheet, draw a revision cloud on the sheet, then undo everything back
/// to the start. <c>clean_annotations</c> only runs as a dry run.
/// </summary>
public sealed class Annotation2InRevitTests
{
    private const int MaxMessageBytes = 16 * 1024 * 1024;
    private const string MutateLevelMethod = IpcProtocol.DevMethodPrefix + "mutateLevel";

    [Fact]
    public async Task Building_model_tags_gaps_details_and_revisions_are_each_undone()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();

        JsonElement views = await CallAsync(client, "list_views", new() { ["viewType"] = "FloorPlan" });
        JsonElement plan = views.GetProperty("data").GetProperty("items").EnumerateArray().FirstOrDefault(v => v.GetProperty("name").GetString() == "B L01");
        JsonElement sheets = await CallAsync(client, "list_sheets", new());
        JsonElement sheet = sheets.GetProperty("data").GetProperty("items").EnumerateArray().FirstOrDefault(s => s.GetProperty("number").GetString() == "A-101");
        Assert.SkipUnless(plan.ValueKind == JsonValueKind.Object && sheet.ValueKind == JsonValueKind.Object, "Requires BIMproxy-Test-Building.rvt (plan B L01 and sheet A-101).");
        long planId = plan.GetProperty("element").GetProperty("id").GetInt64();
        long sheetId = sheet.GetProperty("element").GetProperty("id").GetInt64();
        await SaveAsync(dev);
        var pending = new List<string>();

        try
        {
            // 1. Gaps before: the doors and rooms of the plan have no tag yet.
            JsonElement before = await GapsAsync(client, planId);
            int untaggedBefore = before.GetProperty("data").GetProperty("untaggedCount").GetInt32();
            untaggedBefore.Should().BeGreaterThanOrEqualTo(5);

            // 2. Rooms and doors tagged in one call; the result counts per category.
            JsonElement tagged = await WriteAsync(client, "tag_elements", new()
            {
                ["viewId"] = planId,
                ["categories"] = new[] { "OST_Rooms", "OST_Doors" },
            });
            pending.Add(UndoId(tagged));
            JsonElement tagData = tagged.GetProperty("data").GetProperty("data");
            tagData.GetProperty("taggedCount").GetInt32().Should().Be(5);
            tagData.GetProperty("byCategory").EnumerateArray().Select(c => c.GetProperty("category").GetString()).Should().BeEquivalentTo(["OST_Rooms", "OST_Doors"]);
            (await GapsAsync(client, planId)).GetProperty("data").GetProperty("untaggedCount").GetInt32().Should().Be(untaggedBefore - 5);

            // 3. A detail line (2 segments) and a filled region.
            JsonElement line = await WriteAsync(client, "draw_detail", new()
            {
                ["viewId"] = planId,
                ["kind"] = "line",
                ["points"] = new[] { new[] { 0.0, 0.0 }, new[] { 3.0, 0.0 }, new[] { 3.0, 3.0 } },
            });
            pending.Add(UndoId(line));
            line.GetProperty("data").GetProperty("data").GetProperty("created").GetArrayLength().Should().Be(2);

            JsonElement region = await WriteAsync(client, "draw_detail", new()
            {
                ["viewId"] = planId,
                ["kind"] = "filled_region",
                ["points"] = new[] { new[] { 10.0, 10.0 }, new[] { 12.0, 10.0 }, new[] { 12.0, 12.0 }, new[] { 10.0, 12.0 } },
            });
            pending.Add(UndoId(region));
            region.GetProperty("data").GetProperty("data").GetProperty("created").GetArrayLength().Should().Be(1);

            // 4. A revision, assigned to the sheet.
            int revisionsBefore = (await ReadAsync(client, "list_revisions", new())).GetProperty("data").GetProperty("totalCount").GetInt32();
            JsonElement created = await WriteAsync(client, "manage_revisions", new()
            {
                ["operation"] = "create",
                ["description"] = "test revision",
                ["date"] = "2026-11-30",
            });
            pending.Add(UndoId(created));
            long revisionId = created.GetProperty("data").GetProperty("data").GetProperty("revision").GetProperty("id").GetInt64();
            (await ReadAsync(client, "list_revisions", new())).GetProperty("data").GetProperty("totalCount").GetInt32().Should().Be(revisionsBefore + 1);

            JsonElement assigned = await WriteAsync(client, "manage_revisions", new()
            {
                ["operation"] = "assign",
                ["revisionId"] = revisionId,
                ["sheetIds"] = new[] { sheetId },
            });
            pending.Add(UndoId(assigned));
            assigned.GetProperty("data").GetProperty("data").GetProperty("sheets").GetArrayLength().Should().Be(1);
            SheetsOf(await ReadAsync(client, "list_revisions", new()), revisionId).Should().Contain(sheetId);

            // 5. A revision cloud on the sheet.
            JsonElement cloud = await WriteAsync(client, "draw_detail", new()
            {
                ["viewId"] = sheetId,
                ["kind"] = "revision_cloud",
                ["points"] = new[] { new[] { 0.05, 0.05 }, new[] { 0.12, 0.05 }, new[] { 0.12, 0.10 }, new[] { 0.05, 0.10 } },
                ["revisionId"] = revisionId,
            });
            pending.Add(UndoId(cloud));
            cloud.GetProperty("data").GetProperty("data").GetProperty("created").GetArrayLength().Should().Be(1);

            // 6. The description changes, then goes back with undo.
            JsonElement modified = await WriteAsync(client, "manage_revisions", new()
            {
                ["operation"] = "modify",
                ["revisionId"] = revisionId,
                ["description"] = "changed",
            });
            await UndoAsync(client, modified);

            // 7. The keynote table reads (it may be empty); clean_annotations only as a dry run.
            _ = await ReadAsync(client, "list_keynotes", new());
            JsonElement clean = await WriteAsync(client, "clean_annotations", new() { ["viewId"] = planId, ["dryRun"] = true });
            JsonElement cleanData = clean.GetProperty("data").GetProperty("data");
            cleanData.GetProperty("deletedCount").GetInt32().Should().Be(0);
            cleanData.GetProperty("ids").GetArrayLength().Should().Be(cleanData.GetProperty("orphanTags").GetInt32() + cleanData.GetProperty("emptyTextNotes").GetInt32());

            // 8. Undo everything, last action first: back to the start.
            pending.Reverse();
            foreach (string callId in pending)
            {
                _ = await CallAsync(client, "undo_action", new() { ["callId"] = callId, ["idempotencyKey"] = Key("undo") });
            }

            pending.Clear();
            (await GapsAsync(client, planId)).GetProperty("data").GetProperty("untaggedCount").GetInt32().Should().Be(untaggedBefore);
            (await ReadAsync(client, "list_revisions", new())).GetProperty("data").GetProperty("totalCount").GetInt32().Should().Be(revisionsBefore);
        }
        finally
        {
            pending.Reverse();
            foreach (string callId in pending)
            {
                _ = await client.CallToolRoutedAsync("undo_action", new Dictionary<string, object?> { ["callId"] = callId, ["idempotencyKey"] = Key("cleanup") }, cancellationToken: Ct);
            }

            await SaveAsync(dev);
        }
    }

    private static System.Threading.CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Key(string prefix) => "test-" + prefix + "-" + Guid.NewGuid().ToString("N");

    private static string UndoId(JsonElement write) => write.GetProperty("data").GetProperty("undo").GetProperty("callId").GetString()!;

    private static string Text(CallToolResult result) => result.Content.OfType<TextContentBlock>().Single().Text;

    private static List<long> SheetsOf(JsonElement revisions, long revisionId) =>
        revisions.GetProperty("data").GetProperty("items").EnumerateArray()
            .Single(r => r.GetProperty("element").GetProperty("id").GetInt64() == revisionId)
            .GetProperty("sheetIds").EnumerateArray().Select(s => s.GetInt64()).ToList();

    private static Task<JsonElement> GapsAsync(McpClient client, long viewId) =>
        ReadAsync(client, "find_annotation_gaps", new() { ["viewId"] = viewId, ["check"] = "untagged", ["limit"] = 500 });

    private static async Task<JsonElement> ReadAsync(McpClient client, string tool, Dictionary<string, object?> arguments) =>
        await CallAsync(client, "run_tool", new() { ["tool"] = tool, ["arguments"] = arguments });

    private static async Task<JsonElement> WriteAsync(McpClient client, string tool, Dictionary<string, object?> arguments)
    {
        if (!arguments.ContainsKey("idempotencyKey"))
        {
            arguments["idempotencyKey"] = Key(tool);
        }

        return await CallAsync(client, "run_write_tool", new() { ["tool"] = tool, ["arguments"] = arguments });
    }

    private static async Task UndoAsync(McpClient client, JsonElement write) =>
        _ = await CallAsync(client, "undo_action", new() { ["callId"] = UndoId(write), ["idempotencyKey"] = Key("undo") });

    private static async Task<JsonElement> CallAsync(McpClient client, string tool, Dictionary<string, object?> arguments)
    {
        CallToolResult result = await client.CallToolRoutedAsync(tool, arguments, cancellationToken: Ct);
        string text = Text(result);
        result.IsError.Should().NotBe(true, tool + ": " + text);
        using JsonDocument document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    private static async Task SaveAsync(ClientSession dev) =>
        _ = await dev.Connection.SendRequestAsync(MutateLevelMethod, Json("{\"action\":\"save\"}"), Ct);

    private static JsonElement Json(string text)
    {
        using JsonDocument document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    private static async Task<ClientSession> ConnectDevAsync()
    {
        IReadOnlyList<SessionInfo> sessions = new SessionStore().ListLive();
        sessions.Should().NotBeEmpty("Revit 2027 must be running with the deployed Debug add-in");
        return await PipeClient.ConnectAsync(sessions[0], "BIMproxy.IntegrationTests", "0", MaxMessageBytes, TimeSpan.FromSeconds(10), NullLogger.Instance, Ct);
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
        return McpClient.CreateAsync(transport, cancellationToken: Ct);
    }
}
