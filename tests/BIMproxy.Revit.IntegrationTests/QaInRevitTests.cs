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
/// Revit 2027 integration tests for <c>qa_check</c> on <c>BIMproxy-Test-Building.rvt</c>: summary, duplicate
/// marks made on purpose then undone, empty parameters, unused types, warnings without leak.
/// </summary>
public sealed class QaInRevitTests
{
    private const int MaxMessageBytes = 16 * 1024 * 1024;
    private const string MutateLevelMethod = IpcProtocol.DevMethodPrefix + "mutateLevel";

    [Fact]
    public async Task Building_model_quality_checks_find_issues_and_suggest_fixes()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession devSession = await ConnectDevAsync();

        JsonElement doors = await CallSuccessAsync(client, "query_elements", new Dictionary<string, object?> { ["categories"] = new[] { "OST_Doors" }, ["fields"] = Array.Empty<string>() });
        long[] doorIds = doors.GetProperty("data").GetProperty("items").EnumerateArray().Select(d => d.GetProperty("element").GetProperty("id").GetInt64()).ToArray();
        Assert.SkipUnless(doorIds.Length == 4, "Requires BIMproxy-Test-Building.rvt (4 doors).");
        await SaveWorkingCopyAsync(devSession);
        string? undoCallId = null;

        try
        {
            // 1. Summary: counts of every check; the generated model has views not on a sheet and no unloaded link.
            JsonElement summary = await CallSuccessAsync(client, "run_tool", Gateway("qa_check", new() { ["check"] = "summary" }));
            Dictionary<string, int> counts = summary.GetProperty("data").GetProperty("counts").EnumerateArray()
                .ToDictionary(c => c.GetProperty("check").GetString()!, c => c.GetProperty("count").GetInt32());
            counts.Keys.Should().BeEquivalentTo(["warnings", "rooms", "duplicate_marks", "elements_without_level", "unused_types", "views_not_on_sheets", "unloaded_links"]);
            counts["views_not_on_sheets"].Should().BeGreaterThan(0);
            counts["unloaded_links"].Should().Be(0);
            counts["rooms"].Should().Be(0, "the 6 rooms are placed and enclosed");
            int duplicatesBefore = counts["duplicate_marks"];

            // 2. Two doors with the same mark: found, with renumber as the fix.
            JsonElement set = await CallSuccessAsync(client, "set_parameters", new Dictionary<string, object?>
            {
                ["changes"] = new[]
                {
                    new Dictionary<string, object?> { ["id"] = doorIds[0], ["parameter"] = "ALL_MODEL_MARK", ["value"] = "QA-DUP" },
                    new Dictionary<string, object?> { ["id"] = doorIds[1], ["parameter"] = "ALL_MODEL_MARK", ["value"] = "QA-DUP" },
                },
                ["idempotencyKey"] = NewKey("dup-marks"),
            });
            undoCallId = set.GetProperty("data").GetProperty("undo").GetProperty("callId").GetString();

            JsonElement duplicates = await CallSuccessAsync(client, "run_tool", Gateway("qa_check", new() { ["check"] = "duplicate_marks", ["category"] = "Doors" }));
            JsonElement[] items = duplicates.GetProperty("data").GetProperty("items").EnumerateArray().ToArray();
            items.Should().HaveCount(2);
            items.Should().OnlyContain(i => i.GetProperty("problem").GetString() == "duplicate_mark" && i.GetProperty("fixTool").GetString() == "renumber");
            items.Select(i => i.GetProperty("element").GetProperty("id").GetInt64()).Should().BeEquivalentTo(doorIds.Take(2));

            // 2b. The failures and warnings of the last BIMproxy write: the set_parameters above, applied; the duplicate
            // marks may or may not raise a Revit warning, but anything listed is one of the two documented problems and leaks nothing.
            JsonElement lastWrite = await CallSuccessAsync(client, "run_tool", Gateway("qa_check", new() { ["check"] = "last_write" }));
            JsonElement lastWriteData = lastWrite.GetProperty("data");
            lastWriteData.GetProperty("lastWrite").GetProperty("tool").GetString().Should().Be("set_parameters");
            lastWriteData.GetProperty("lastWrite").GetProperty("outcome").GetString().Should().Be("applied");
            lastWriteData.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("problem").GetString())
                .Should().OnlyContain(p => p == "revit_warning_handled" || p == "revit_failure_blocking");
            AssertNoCanaryLeak(lastWrite.GetRawText());

            // 3. Empty comments on doors, unused types with delete_elements as the fix.
            JsonElement empty = await CallSuccessAsync(client, "run_tool", Gateway("qa_check", new()
            {
                ["check"] = "empty_parameters",
                ["category"] = "OST_Doors",
                ["parameter"] = "ALL_MODEL_INSTANCE_COMMENTS",
            }));
            empty.GetProperty("data").GetProperty("count").GetInt32().Should().Be(4);
            CallToolResult missing = await client.CallToolRoutedAsync("run_tool", Gateway("qa_check", new() { ["check"] = "empty_parameters" }), cancellationToken: TestContext.Current.CancellationToken);
            missing.IsError.Should().BeTrue();

            JsonElement unused = await CallSuccessAsync(client, "run_tool", Gateway("qa_check", new() { ["check"] = "unused_types", ["limit"] = 5 }));
            unused.GetProperty("data").GetProperty("count").GetInt32().Should().BeGreaterThan(0);
            unused.GetProperty("data").GetProperty("items")[0].GetProperty("fixTool").GetString().Should().Be("delete_elements");

            // 4. Warnings: Revit texts reach the AI only through the leak filter.
            JsonElement warnings = await CallSuccessAsync(client, "run_tool", Gateway("qa_check", new() { ["check"] = "warnings" }));
            AssertNoCanaryLeak(warnings.GetRawText());

            // 5. Undo the marks: duplicates back to the initial count.
            _ = await CallSuccessAsync(client, "undo_action", new Dictionary<string, object?> { ["callId"] = undoCallId, ["idempotencyKey"] = NewKey("undo") });
            undoCallId = null;
            JsonElement after = await CallSuccessAsync(client, "run_tool", Gateway("qa_check", new() { ["check"] = "duplicate_marks" }));
            after.GetProperty("data").GetProperty("count").GetInt32().Should().Be(duplicatesBefore);
        }
        finally
        {
            if (undoCallId is not null)
            {
                _ = await client.CallToolRoutedAsync(
                    "undo_action",
                    new Dictionary<string, object?> { ["callId"] = undoCallId, ["idempotencyKey"] = NewKey("cleanup") },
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
