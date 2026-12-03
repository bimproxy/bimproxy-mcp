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
/// <c>create_line_based</c> really committed in Revit 2027 on <c>BIMproxy-Test-Building.rvt</c>: a dry run changes nothing, the real call creates
/// one instance per segment with the right total length, and <c>undo_action</c> brings the model back to its exact start.
/// The other tests only reach this handler through refusals, so its commit path was never run before this one.
/// </summary>
public sealed class LineBasedInRevitTests
{
    private const int MaxMessageBytes = 16 * 1024 * 1024;
    private const string MutateLevelMethod = IpcProtocol.DevMethodPrefix + "mutateLevel";
    private const string FramingCategory = "OST_StructuralFraming";

    [Fact]
    public async Task Line_based_instances_are_created_along_a_polyline_and_undone_to_the_exact_start()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession devSession = await ConnectDevAsync();

        JsonElement levels = await CallSuccessAsync(client, "list_levels", new Dictionary<string, object?>());
        JsonElement[] levelItems = levels.GetProperty("data").GetProperty("items").EnumerateArray().ToArray();
        JsonElement l01 = levelItems.FirstOrDefault(l => l.GetProperty("name").GetString() == "B L01");
        Assert.SkipUnless(l01.ValueKind == JsonValueKind.Object, "Requires BIMproxy-Test-Building.rvt (level B L01).");
        long levelId = l01.GetProperty("element").GetProperty("id").GetInt64();

        // A structural framing type is a curve-driven family: the handler places it along a line like any line-based family.
        JsonElement types = await CallSuccessAsync(client, "list_types", new Dictionary<string, object?> { ["category"] = FramingCategory });
        JsonElement typeItems = types.GetProperty("data").GetProperty("items");
        Assert.SkipUnless(typeItems.GetArrayLength() > 0, "Requires a structural framing type in the test model.");
        long typeId = typeItems[0].GetProperty("element").GetProperty("id").GetInt64();

        int before = await CountAsync(client, FramingCategory);
        await SaveWorkingCopyAsync(devSession);
        string? undoCallId = null;

        try
        {
            var arguments = new Dictionary<string, object?>
            {
                ["typeId"] = typeId,
                ["levelId"] = levelId,
                ["points"] = new[] { new[] { 70.0, 70.0 }, new[] { 74.0, 70.0 }, new[] { 74.0, 73.0 } },
                ["elevation"] = 3.0,
            };

            // 1. The dry run plans two instances and changes nothing.
            JsonElement dry = await CallSuccessAsync(client, "run_write_tool", Gateway("create_line_based", With(arguments, "dryRun", true, "idempotencyKey", NewKey("dry"))));
            dry.GetProperty("data").GetProperty("dryRun").GetBoolean().Should().BeTrue();
            (await CountAsync(client, FramingCategory)).Should().Be(before, "a dry run rolls everything back");

            // 2. The real call commits: one instance per segment, 4 m + 3 m.
            JsonElement created = await CallSuccessAsync(client, "run_write_tool", Gateway("create_line_based", With(arguments, "idempotencyKey", NewKey("create"))));
            undoCallId = created.GetProperty("data").GetProperty("undo").GetProperty("callId").GetString();
            JsonElement data = created.GetProperty("data").GetProperty("data");
            JsonElement[] instances = data.GetProperty("instances").EnumerateArray().ToArray();
            instances.Should().HaveCount(2);
            data.GetProperty("totalLength").GetDouble().Should().BeApproximately(7.0, 0.001);
            (await CountAsync(client, FramingCategory)).Should().Be(before + 2, "the two instances are really in the model");
            created.GetProperty("data").GetProperty("created").GetArrayLength().Should().Be(2);

            // 3. Undo restores the exact start.
            _ = await CallSuccessAsync(client, "undo_action", new Dictionary<string, object?>
            {
                ["callId"] = undoCallId,
                ["idempotencyKey"] = NewKey("undo"),
            });
            undoCallId = null;
            (await CountAsync(client, FramingCategory)).Should().Be(before, "undo removes exactly what the call created");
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

    private static Dictionary<string, object?> With(Dictionary<string, object?> arguments, params object?[] extra)
    {
        var copy = new Dictionary<string, object?>(arguments);
        for (int i = 0; i + 1 < extra.Length; i += 2)
        {
            copy[(string)extra[i]!] = extra[i + 1];
        }

        return copy;
    }

    private static Dictionary<string, object?> Gateway(string tool, Dictionary<string, object?> arguments) =>
        new() { ["tool"] = tool, ["arguments"] = arguments };

    private static string NewKey(string prefix) => "linebased-" + prefix + "-" + Guid.NewGuid().ToString("N");

    private static async Task<int> CountAsync(McpClient client, string category)
    {
        JsonElement result = await CallSuccessAsync(client, "query_elements", new Dictionary<string, object?> { ["categories"] = new[] { category } });
        return result.GetProperty("data").GetProperty("totalCount").GetInt32();
    }

    private static async Task<JsonElement> CallSuccessAsync(McpClient client, string tool, Dictionary<string, object?> arguments)
    {
        CallToolResult result = await client.CallToolRoutedAsync(tool, arguments, cancellationToken: TestContext.Current.CancellationToken);
        string text = result.Content.OfType<TextContentBlock>().Single().Text;
        result.IsError.Should().NotBe(true, text);
        return Parse(text);
    }

    private static JsonElement Parse(string json)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    private static async Task SaveWorkingCopyAsync(ClientSession session) =>
        await session.Connection.SendRequestAsync(MutateLevelMethod, Parse("{\"action\":\"save\"}"), TestContext.Current.CancellationToken);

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
