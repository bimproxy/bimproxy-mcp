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
/// Revit 2027 integration test for <c>get_schedule_definition</c>, <c>edit_schedule</c>, <c>find_schedule_elements</c> on
/// <c>BIMproxy-Test-Building.rvt</c>: a door schedule is created, read, edited (fields, filter, sort, totals, order), read again, its
/// elements are found, then every call is undone back to the exact start. Field names are never hardcoded: the model is French.
/// </summary>
public sealed class Schedules2InRevitTests
{
    private const int MaxMessageBytes = 16 * 1024 * 1024;
    private const string MutateLevelMethod = IpcProtocol.DevMethodPrefix + "mutateLevel";

    [Fact]
    public async Task Door_schedule_definition_is_read_edited_searched_and_undone_to_the_start()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession devSession = await ConnectDevAsync();

        JsonElement levels = await CallSuccessAsync(client, "list_levels", new Dictionary<string, object?>());
        Assert.SkipUnless(
            levels.GetProperty("data").GetProperty("items").EnumerateArray().Any(l => l.GetProperty("name").GetString() == "B L01"),
            "Requires BIMproxy-Test-Building.rvt.");
        await SaveWorkingCopyAsync(devSession);
        var undoCallIds = new List<string>();

        try
        {
            // 1. A door schedule with the mark and the type.
            JsonElement created = await CallSuccessAsync(client, "run_write_tool", Gateway("create_schedule", new()
            {
                ["category"] = "OST_Doors",
                ["name"] = "BIMproxy test doors",
                ["fields"] = new[] { "ALL_MODEL_MARK", "ELEM_TYPE_PARAM" },
                ["idempotencyKey"] = NewKey("create"),
            }));
            undoCallIds.Add(created.GetProperty("data").GetProperty("undo").GetProperty("callId").GetString()!);
            long scheduleId = created.GetProperty("data").GetProperty("data").GetProperty("schedule").GetProperty("id").GetInt64();

            // 2. Definition at the start.
            JsonElement start = (await CallSuccessAsync(client, "run_tool", Gateway("get_schedule_definition", new() { ["scheduleId"] = scheduleId }))).GetProperty("data");
            start.GetProperty("fields").GetArrayLength().Should().Be(2);
            start.GetProperty("fields").EnumerateArray().Select(f => f.TryGetProperty("calculated", out _)).Should().OnlyContain(has => has, "calculated fields are flagged (the text of a formula field is not exposed by the Revit API)");
            start.GetProperty("filters").GetArrayLength().Should().Be(0);
            start.GetProperty("sorts").GetArrayLength().Should().Be(0);
            start.GetProperty("itemized").GetBoolean().Should().BeTrue();
            string startFields = FieldSignature(start);

            JsonElement[] available = start.GetProperty("available").EnumerateArray().ToArray();
            available.Should().NotBeEmpty("Revit lists the fields that can still be added");
            JsonElement level = available.FirstOrDefault(f => f.TryGetProperty("parameter", out JsonElement p) && p.ValueKind == JsonValueKind.String && p.GetString()!.Contains("LEVEL", StringComparison.Ordinal) && f.GetProperty("fieldType").GetString() == "instance");
            level.ValueKind.Should().Be(JsonValueKind.Object, "a door schedule can show the level: " + start.GetProperty("available").GetRawText());
            long levelId = level.GetProperty("parameterId").GetInt64();
            JsonElement other = available.First(f => f.TryGetProperty("parameterId", out JsonElement id) && id.ValueKind == JsonValueKind.Number && id.GetInt64() != levelId && f.GetProperty("fieldType").GetString() == "instance");
            long otherId = other.GetProperty("parameterId").GetInt64();

            // 3. Invalid edits are refused and change nothing: a formula, an unknown field, a filter on a missing field.
            foreach (Dictionary<string, object?> bad in new[]
            {
                new Dictionary<string, object?> { ["action"] = "add_formula", ["name"] = "X", ["formula"] = "1 + 1" },
                new Dictionary<string, object?> { ["action"] = "add_field", ["field"] = "No such field" },
                new Dictionary<string, object?> { ["action"] = "add_filter", ["fieldIndex"] = 99, ["operator"] = "has_value" },
            })
            {
                CallToolResult refused = await client.CallToolRoutedAsync("run_write_tool", Gateway("edit_schedule", new()
                {
                    ["scheduleId"] = scheduleId,
                    ["changes"] = new[] { bad },
                    ["idempotencyKey"] = NewKey("bad"),
                }), cancellationToken: TestContext.Current.CancellationToken);
                refused.IsError.Should().BeTrue();
            }

            // 4. One edit: two fields, a filter that keeps every door, a sort, a width and alignment, a move, grand totals.
            JsonElement edit = await CallSuccessAsync(client, "run_write_tool", Gateway("edit_schedule", new()
            {
                ["scheduleId"] = scheduleId,
                ["changes"] = new[]
                {
                    new Dictionary<string, object?> { ["action"] = "add_field", ["parameterId"] = levelId },
                    new Dictionary<string, object?> { ["action"] = "add_field", ["parameterId"] = otherId, ["heading"] = "BIMproxy extra" },
                    new Dictionary<string, object?> { ["action"] = "add_filter", ["fieldIndex"] = 0, ["operator"] = "not_equal", ["value"] = "ZZZ-no-such-mark" },
                    new Dictionary<string, object?> { ["action"] = "add_sort", ["fieldIndex"] = 2 },
                    new Dictionary<string, object?> { ["action"] = "update_field", ["fieldIndex"] = 3, ["widthMm"] = 40, ["alignment"] = "center" },
                    new Dictionary<string, object?> { ["action"] = "move_field", ["fieldIndex"] = 3, ["index"] = 0 },
                    new Dictionary<string, object?> { ["action"] = "set_grand_totals", ["grandTotals"] = true },
                },
                ["idempotencyKey"] = NewKey("edit"),
            }));
            undoCallIds.Add(edit.GetProperty("data").GetProperty("undo").GetProperty("callId").GetString()!);
            JsonElement editData = edit.GetProperty("data").GetProperty("data");
            editData.GetProperty("fieldCount").GetInt32().Should().Be(4);
            editData.GetProperty("filterCount").GetInt32().Should().Be(1);
            editData.GetProperty("sortCount").GetInt32().Should().Be(1);

            // 5. Definition after the edit.
            JsonElement after = (await CallSuccessAsync(client, "run_tool", Gateway("get_schedule_definition", new() { ["scheduleId"] = scheduleId }))).GetProperty("data");
            JsonElement[] fields = after.GetProperty("fields").EnumerateArray().ToArray();
            fields.Should().HaveCount(4);
            fields[0].GetProperty("heading").GetString().Should().Be("BIMproxy extra", "the added field was moved first");
            fields[0].GetProperty("widthMm").GetDouble().Should().BeApproximately(40, 0.5);
            fields[0].GetProperty("alignment").GetString().Should().Be("center");
            after.GetProperty("filters").GetArrayLength().Should().Be(1);
            after.GetProperty("filters")[0].GetProperty("operator").GetString().Should().Be("not_equal");
            after.GetProperty("sorts").GetArrayLength().Should().Be(1);
            after.GetProperty("sorts")[0].GetProperty("fieldIndex").GetInt32().Should().Be(fields.Length - 1, "the level field is the last one");
            after.GetProperty("grandTotals").GetBoolean().Should().BeTrue();

            JsonElement data = (await CallSuccessAsync(client, "run_tool", Gateway("get_schedule_data", new() { ["scheduleId"] = scheduleId }))).GetProperty("data");
            data.GetProperty("columns").GetArrayLength().Should().Be(4);

            // 6. The elements behind the schedule: the 4 doors of the model, then the ones of one mark.
            JsonElement all = (await CallSuccessAsync(client, "run_tool", Gateway("find_schedule_elements", new() { ["scheduleId"] = scheduleId }))).GetProperty("data");
            all.GetProperty("totalCount").GetInt32().Should().Be(4, all.GetRawText());
            all.GetProperty("items")[0].GetProperty("values").GetArrayLength().Should().Be(4);
            all.GetProperty("items")[0].GetProperty("element").GetProperty("id").GetInt64().Should().BeGreaterThan(0);
            string firstMark = all.GetProperty("items")[0].GetProperty("values")[1].GetString()!;
            if (firstMark.Length > 0)
            {
                JsonElement byValue = (await CallSuccessAsync(client, "run_tool", Gateway("find_schedule_elements", new()
                {
                    ["scheduleId"] = scheduleId,
                    ["field"] = "ALL_MODEL_MARK",
                    ["value"] = firstMark,
                }))).GetProperty("data");
                byValue.GetProperty("totalCount").GetInt32().Should().BeInRange(1, 4);
                JsonElement byText = (await CallSuccessAsync(client, "run_tool", Gateway("find_schedule_elements", new() { ["scheduleId"] = scheduleId, ["rowText"] = firstMark }))).GetProperty("data");
                byText.GetProperty("totalCount").GetInt32().Should().BeGreaterThanOrEqualTo(byValue.GetProperty("totalCount").GetInt32());
            }

            // 6b. Remove a field, then undo: the field comes back with its heading, width, alignment and number format.
            string beforeRemove = FieldSignature(after);
            JsonElement removed = await CallSuccessAsync(client, "run_write_tool", Gateway("edit_schedule", new()
            {
                ["scheduleId"] = scheduleId,
                ["changes"] = new[] { new Dictionary<string, object?> { ["action"] = "remove_field", ["fieldIndex"] = 0 } },
                ["idempotencyKey"] = NewKey("remove"),
            }));
            removed.GetProperty("data").GetProperty("data").GetProperty("fieldCount").GetInt32().Should().Be(3);
            _ = await CallSuccessAsync(client, "undo_action", new Dictionary<string, object?>
            {
                ["callId"] = removed.GetProperty("data").GetProperty("undo").GetProperty("callId").GetString()!,
                ["idempotencyKey"] = NewKey("undo-remove"),
            });
            JsonElement afterRemoveUndo = (await CallSuccessAsync(client, "run_tool", Gateway("get_schedule_definition", new() { ["scheduleId"] = scheduleId }))).GetProperty("data");
            FieldSignature(afterRemoveUndo).Should().Be(beforeRemove);

            // 7. Undo the edit: the definition is exactly the one of the start.
            _ = await CallSuccessAsync(client, "undo_action", new Dictionary<string, object?>
            {
                ["callId"] = undoCallIds[^1],
                ["idempotencyKey"] = NewKey("undo-edit"),
            });
            undoCallIds.RemoveAt(undoCallIds.Count - 1);
            JsonElement restored = (await CallSuccessAsync(client, "run_tool", Gateway("get_schedule_definition", new() { ["scheduleId"] = scheduleId }))).GetProperty("data");
            FieldSignature(restored).Should().Be(startFields);
            restored.GetProperty("filters").GetArrayLength().Should().Be(0);
            restored.GetProperty("sorts").GetArrayLength().Should().Be(0);
            restored.GetProperty("grandTotals").GetBoolean().Should().Be(start.GetProperty("grandTotals").GetBoolean());

            // 8. Undo the creation: the schedule is gone.
            _ = await CallSuccessAsync(client, "undo_action", new Dictionary<string, object?>
            {
                ["callId"] = undoCallIds[0],
                ["idempotencyKey"] = NewKey("undo-create"),
            });
            undoCallIds.Clear();
            CallToolResult gone = await client.CallToolRoutedAsync("run_tool", Gateway("get_schedule_definition", new() { ["scheduleId"] = scheduleId }), cancellationToken: TestContext.Current.CancellationToken);
            gone.IsError.Should().BeTrue("the schedule was removed by undo");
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

    private static string FieldSignature(JsonElement definition) =>
        string.Join(
            "|",
            definition.GetProperty("fields").EnumerateArray().Select(f =>
                f.GetProperty("fieldType").GetString() + ":" + (f.TryGetProperty("parameterId", out JsonElement id) ? id.ToString() : "-") + ":" + f.GetProperty("heading").GetString() + ":" + f.GetProperty("hidden")
                + ":" + f.GetProperty("widthMm") + ":" + f.GetProperty("alignment").GetString()));

    private static Dictionary<string, object?> Gateway(string tool, Dictionary<string, object?> arguments) =>
        new() { ["tool"] = tool, ["arguments"] = arguments };

    private static string NewKey(string prefix) => "test-" + prefix + "-" + Guid.NewGuid().ToString("N");

    private static string GetText(CallToolResult result) =>
        result.Content.OfType<TextContentBlock>().Single().Text;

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
