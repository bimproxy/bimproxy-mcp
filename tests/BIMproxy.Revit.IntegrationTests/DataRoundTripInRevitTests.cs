// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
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
/// Revit 2027 integration tests for data round trip on <c>BIMproxy-Test-Building.rvt</c>, with a temporary allowed
/// folder set through the Debug dev method <c>bimproxy/dev/files</c> (restored after): export of the comments of walls as CSV
/// and JSON (id, uniqueId, values, the file lands in the allowed folder only), then <c>apply_parameter_table</c>: dry run diff
/// that writes nothing, a real apply that is one undo entry and returns to the exact start, per-row errors with their index,
/// a masked placeholder that is refused, and the model left as it was.
/// </summary>
public sealed class DataRoundTripInRevitTests
{
    private const int MaxMessageBytes = 16 * 1024 * 1024;
    private const string FilesMethod = IpcProtocol.DevMethodPrefix + "files";
    private const string MutateLevelMethod = IpcProtocol.DevMethodPrefix + "mutateLevel";
    private const string CommentsParameter = "ALL_MODEL_INSTANCE_COMMENTS";

    [Fact]
    public async Task Elements_data_export_then_parameter_table_apply_round_trips_with_dry_run_errors_and_one_undo()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();

        JsonElement walls = await CallAsync(client, "query_elements", new() { ["classes"] = new[] { "Wall" }, ["fields"] = new[] { "uniqueId" }, ["limit"] = 3 });
        JsonElement[] items = walls.GetProperty("data").GetProperty("items").EnumerateArray().ToArray();
        Assert.SkipUnless(items.Length >= 2, "Requires BIMproxy-Test-Building.rvt with at least 2 walls.");
        long[] ids = items.Take(2).Select(w => w.GetProperty("element").GetProperty("id").GetInt64()).ToArray();
        string[] uniqueIds = items.Take(2).Select(w => w.GetProperty("element").GetProperty("uniqueId").GetString()!).ToArray();
        string[] original = await ReadCommentsAsync(client, ids);

        string root = Path.Combine(Path.GetTempPath(), "bimproxy-test-" + Guid.NewGuid().ToString("N"));
        _ = Directory.CreateDirectory(root);
        JsonElement previous = await dev.Connection.SendRequestAsync(FilesMethod, Json("{}"), Ct);
        string previousFolders = previous.GetProperty("folders").GetRawText();
        string folders = "{\"folders\":[{\"alias\":\"test\",\"path\":" + JsonSerializer.Serialize(root) + ",\"write\":true}]}";
        _ = await dev.Connection.SendRequestAsync(FilesMethod, Json(folders), Ct);
        string marker = "test-" + Guid.NewGuid().ToString("N")[..8];

        try
        {
            // CSV: id, uniqueId, then the requested parameter; the file is in the allowed folder and the response has no path.
            JsonElement csvResult = await ExportAsync(client, new()
            {
                ["format"] = "elements-data",
                ["folder"] = "test",
                ["elementIds"] = ids,
                ["parameters"] = new[] { CommentsParameter },
                ["fileName"] = "walls",
            });
            csvResult.GetRawText().Should().NotContain(root.Replace("\\", "\\\\", StringComparison.Ordinal));
            string csvPath = Path.Combine(root, "walls.csv");
            File.Exists(csvPath).Should().BeTrue();
            string[] lines = File.ReadAllText(csvPath, Encoding.UTF8).TrimStart('﻿').Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
            lines[0].Should().Be("id,uniqueId," + CommentsParameter);
            lines.Length.Should().Be(1 + ids.Length);
            foreach (long id in ids)
            {
                lines.Skip(1).Should().Contain(line => line.StartsWith(id.ToString(System.Globalization.CultureInfo.InvariantCulture) + ",", StringComparison.Ordinal));
            }

            // A second export of the same name is refused without confirm (same rule as the other formats).
            CallToolResult again = await ExportRawAsync(client, new()
            {
                ["format"] = "elements-data",
                ["folder"] = "test",
                ["elementIds"] = ids,
                ["parameters"] = new[] { CommentsParameter },
                ["fileName"] = "walls",
            });
            again.IsError.Should().BeTrue();
            Text(again).Should().Contain("confirmation_required");

            // JSON: the same elements with their values keyed by the requested parameter.
            _ = await ExportAsync(client, new()
            {
                ["format"] = "elements-data",
                ["folder"] = "test",
                ["elementIds"] = ids,
                ["parameters"] = new[] { CommentsParameter },
                ["dataFormat"] = "json",
                ["fileName"] = "walls",
            });
            using (JsonDocument json = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(root, "walls.json"))))
            {
                JsonElement[] exported = json.RootElement.GetProperty("elements").EnumerateArray().ToArray();
                exported.Select(e => e.GetProperty("uniqueId").GetString()).Should().BeEquivalentTo(uniqueIds);
                exported.Select(e => e.GetProperty("values").EnumerateObject().Select(p => p.Name).Contains(CommentsParameter)).Should().AllBeEquivalentTo(true);
            }

            // A scope of categories works as well, and an unknown parameter leaves empty cells and a reported problem.
            JsonElement byCategory = await ExportAsync(client, new()
            {
                ["format"] = "elements-data",
                ["folder"] = "test",
                ["categories"] = new[] { "OST_Walls" },
                ["parameters"] = new[] { CommentsParameter, "No such parameter 109" },
                ["fileName"] = "walls-by-category",
            });
            byCategory.GetProperty("data").GetProperty("problems").GetArrayLength().Should().BeGreaterThan(0);

            // The table: two valid rows, one unknown uniqueId, one unknown parameter, one masked placeholder.
            Dictionary<string, object?>[] RowsFor(string suffix) =>
            [
                Row(uniqueIds[0], CommentsParameter, marker + "-A" + suffix),
                Row(uniqueIds[1], CommentsParameter, marker + "-B" + suffix),
                Row("00000000-0000-0000-0000-000000000000-0000ffff", CommentsParameter, "x"),
                Row(uniqueIds[0] + "x", CommentsParameter, "x"),
                Row(uniqueIds[1], "No such parameter 109", "x"), // also a uniqueId already used by row 1: refused either way
            ];

            // Dry run: the diff and the per-row errors, nothing written.
            JsonElement dry = await TableAsync(client, new()
            {
                ["rows"] = RowsFor("-dry").Take(2).Concat([Row("00000000-0000-0000-0000-000000000000-0000ffff", CommentsParameter, "x")]).ToArray(),
                ["dryRun"] = true,
            });
            JsonElement dryData = dry.GetProperty("data");
            dryData.GetProperty("dryRun").GetBoolean().Should().BeTrue();
            JsonElement dryTable = dryData.GetProperty("data");
            dryTable.GetProperty("rowCount").GetInt32().Should().Be(3);
            dryTable.GetProperty("changedRowCount").GetInt32().Should().Be(2);
            dryTable.GetProperty("errorRowCount").GetInt32().Should().Be(1);
            dryTable.GetProperty("errors")[0].GetProperty("row").GetInt32().Should().Be(2);
            dryTable.GetProperty("rows").EnumerateArray().First().GetProperty("cells")[0].GetProperty("after").GetString().Should().EndWith("-dry");
            (await ReadCommentsAsync(client, ids)).Should().Equal(original, "a dry run writes nothing");

            // Real apply with 'skip': valid rows written, bad rows listed with their index, one undo entry.
            JsonElement applied = await TableAsync(client, new() { ["rows"] = RowsFor(string.Empty) });
            JsonElement appliedData = applied.GetProperty("data");
            appliedData.GetProperty("dryRun").GetBoolean().Should().BeFalse();
            JsonElement appliedTable = appliedData.GetProperty("data");
            appliedTable.GetProperty("changedRowCount").GetInt32().Should().Be(2);
            appliedTable.GetProperty("errorRowCount").GetInt32().Should().Be(3);
            appliedTable.GetProperty("errors").EnumerateArray().Select(e => e.GetProperty("row").GetInt32()).Should().Equal(2, 3, 4);
            (await ReadCommentsAsync(client, ids)).Should().Equal(marker + "-A", marker + "-B");
            appliedData.GetProperty("undo").GetProperty("available").GetBoolean().Should().BeTrue();

            // The same table again changes nothing.
            JsonElement unchanged = await TableAsync(client, new() { ["rows"] = RowsFor(string.Empty).Take(2).ToArray() });
            unchanged.GetProperty("data").GetProperty("data").GetProperty("unchangedRowCount").GetInt32().Should().Be(2);

            // One undo brings every value back to the exact start.
            string callId = appliedData.GetProperty("undo").GetProperty("callId").GetString()!;
            _ = await CallAsync(client, "undo_action", new() { ["idempotencyKey"] = Key("undo"), ["callId"] = callId });
            (await ReadCommentsAsync(client, ids)).Should().Equal(original);

            // 'abort' writes nothing when a row is wrong.
            CallToolResult aborted = await TableRawAsync(client, new() { ["rows"] = RowsFor("-abort"), ["onError"] = "abort" });
            aborted.IsError.Should().BeTrue();
            Text(aborted).Should().Contain("nothing was written");
            (await ReadCommentsAsync(client, ids)).Should().Equal(original);

            // A masked placeholder is never written back.
            JsonElement masked = await TableAsync(client, new()
            {
                ["rows"] = new[] { Row(uniqueIds[0], CommentsParameter, "[MASKED:FreeText:12]") },
            });
            masked.GetProperty("data").GetProperty("data").GetProperty("errorRowCount").GetInt32().Should().Be(1);
            (await ReadCommentsAsync(client, ids)).Should().Equal(original);
        }
        finally
        {
            _ = await dev.Connection.SendRequestAsync(FilesMethod, Json("{\"folders\":" + previousFolders + "}"), Ct);
            _ = await dev.Connection.SendRequestAsync(MutateLevelMethod, Json("{\"action\":\"save\"}"), Ct);
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    private static System.Threading.CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Key(string prefix) => "test-" + prefix + "-" + Guid.NewGuid().ToString("N");

    private static Dictionary<string, object?> Row(string uniqueId, string parameter, object? value) =>
        new() { ["uniqueId"] = uniqueId, ["values"] = new Dictionary<string, object?> { [parameter] = value } };

    private static Dictionary<string, object?> Gateway(string tool, Dictionary<string, object?> arguments) =>
        new() { ["tool"] = tool, ["arguments"] = arguments };

    private static string Text(CallToolResult result) => result.Content.OfType<TextContentBlock>().Single().Text;

    private static Task<CallToolResult> ExportRawAsync(McpClient client, Dictionary<string, object?> arguments) =>
        client.CallToolRoutedAsync("run_write_tool", Gateway("export", arguments), cancellationToken: Ct).AsTask();

    private static Task<JsonElement> ExportAsync(McpClient client, Dictionary<string, object?> arguments) =>
        CallAsync(client, "run_write_tool", Gateway("export", arguments));

    private static Task<CallToolResult> TableRawAsync(McpClient client, Dictionary<string, object?> arguments)
    {
        arguments["idempotencyKey"] = Key("table");
        return client.CallToolRoutedAsync("run_write_tool", Gateway("apply_parameter_table", arguments), cancellationToken: Ct).AsTask();
    }

    private static async Task<JsonElement> TableAsync(McpClient client, Dictionary<string, object?> arguments)
    {
        CallToolResult result = await TableRawAsync(client, arguments);
        result.IsError.Should().NotBe(true, Text(result));
        using JsonDocument document = JsonDocument.Parse(Text(result));
        return document.RootElement.Clone();
    }

    private static async Task<string[]> ReadCommentsAsync(McpClient client, long[] ids)
    {
        var comments = new List<string>(ids.Length);
        foreach (long id in ids)
        {
            JsonElement parameters = await CallAsync(client, "get_parameters", new() { ["id"] = id, ["parameters"] = new[] { CommentsParameter } });
            JsonElement item = parameters.GetProperty("data").GetProperty("items")[0];
            comments.Add(item.TryGetProperty("value", out JsonElement value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : string.Empty);
        }

        return [.. comments];
    }

    private static async Task<JsonElement> CallAsync(McpClient client, string tool, Dictionary<string, object?> arguments)
    {
        CallToolResult result = await client.CallToolRoutedAsync(tool, arguments, cancellationToken: Ct);
        string text = Text(result);
        result.IsError.Should().NotBe(true, tool + ": " + text);
        using JsonDocument document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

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
