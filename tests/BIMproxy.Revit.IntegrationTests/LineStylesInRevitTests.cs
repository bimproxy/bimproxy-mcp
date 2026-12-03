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
/// Revit 2027 integration tests for <c>list_line_styles</c> and <c>manage_line_styles</c>, toolset <c>annotation</c>:
/// a 20-operation request (3 dashed patterns, 14 styles, 3 updates) is one undo; a dry run changes nothing; a failing operation
/// cancels the whole request and names its index; a detail line is drawn with a new style (<c>draw_detail</c>) and counted in
/// its usage; update, rename and deletion rules are checked. Works on any model with a floor plan (the Levels and the Building
/// models); every step is undone back to the exact start.
/// </summary>
public sealed class LineStylesInRevitTests
{
    private const int MaxMessageBytes = 16 * 1024 * 1024;
    private const string MutateLevelMethod = IpcProtocol.DevMethodPrefix + "mutateLevel";

    [Fact]
    public async Task Twenty_operations_are_one_undo_and_a_new_style_draws_and_is_counted()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();

        JsonElement views = await CallAsync(client, "list_views", new() { ["viewType"] = "FloorPlan" });
        JsonElement plan = views.GetProperty("data").GetProperty("items").EnumerateArray().FirstOrDefault();
        Assert.SkipUnless(plan.ValueKind == JsonValueKind.Object, "Requires a model with a floor plan view.");
        long planId = plan.GetProperty("element").GetProperty("id").GetInt64();
        await SaveAsync(dev);

        string suffix = Guid.NewGuid().ToString("N")[..6];
        string Name(string part) => "BIMproxy LineStyles " + part + " " + suffix;
        (int styles, int patterns) start = await CountsAsync(client);
        var pending = new List<JsonElement>();

        try
        {
            // 1. A dry run reports the plan and changes nothing.
            JsonElement dry = await WriteAsync(client, "manage_line_styles", new()
            {
                ["operations"] = new object[]
                {
                    Pattern(Name("dry pattern"), ("dash", 0.004), ("space", 0.002)),
                    Style(Name("dry style"), "#FF0000", 3, Name("dry pattern")),
                },
                ["dryRun"] = true,
            });
            dry.GetProperty("data").GetProperty("data").GetProperty("createdCount").GetInt32().Should().Be(2);
            (await IsModifiedAsync(dev)).Should().BeFalse("a dry run opens no transaction");
            (await CountsAsync(client)).Should().Be(start);

            // 2. 20 operations in one call: 3 dashed patterns, 14 styles, 3 updates; one undo reverts them all.
            var operations = new List<object>
            {
                Pattern(Name("dash"), ("dash", 0.006), ("space", 0.003)),
                Pattern(Name("dashdot"), ("dash", 0.008), ("space", 0.002), ("dot", 0), ("space", 0.002)),
                Pattern(Name("long"), ("dash", 0.012), ("space", 0.004)),
            };
            string[] patternNames = [Name("dash"), Name("dashdot"), Name("long")];
            for (int i = 0; i < 14; i++)
            {
                operations.Add(Style(Name("style " + i), "#" + (0x102030 + (i * 0x0A0B0C)).ToString("X6", System.Globalization.CultureInfo.InvariantCulture), 1 + (i % 16), patternNames[i % 3]));
            }

            operations.Add(new Dictionary<string, object?> { ["op"] = "update_style", ["name"] = Name("style 0"), ["color"] = "#00AA00", ["weight"] = 7 });
            operations.Add(new Dictionary<string, object?> { ["op"] = "update_style", ["name"] = Name("style 1"), ["pattern"] = "Solid" });
            operations.Add(new Dictionary<string, object?> { ["op"] = "update_style", ["name"] = Name("style 2"), ["newName"] = Name("style 2 renamed") });
            operations.Count.Should().Be(20);

            JsonElement batch = await WriteAsync(client, "manage_line_styles", new() { ["operations"] = operations });
            pending.Add(batch);
            JsonElement batchData = batch.GetProperty("data").GetProperty("data");
            batchData.GetProperty("createdCount").GetInt32().Should().Be(17);
            batchData.GetProperty("updatedCount").GetInt32().Should().Be(3);
            (await CountsAsync(client)).Should().Be((start.styles + 14, start.patterns + 3));

            JsonElement listed = await ReadAsync(client, "list_line_styles", new() { ["includePatterns"] = true, ["limit"] = 500 });
            JsonElement first = StyleNamed(listed, Name("style 0"));
            first.GetProperty("color").GetString().Should().Be("#00AA00");
            first.GetProperty("projectionWeight").GetInt32().Should().Be(7);
            StyleNamed(listed, Name("style 1")).GetProperty("pattern").GetString().Should().Be("Solid");
            StyleNamed(listed, Name("style 2 renamed")).GetProperty("usageCount").GetInt32().Should().Be(0);
            StyleNamed(listed, Name("style 3")).GetProperty("pattern").GetString().Should().Be(Name("dash"));
            JsonElement dashdot = listed.GetProperty("data").GetProperty("patterns").EnumerateArray().Single(p => p.GetProperty("name").GetString() == Name("dashdot"));
            dashdot.GetProperty("segments").EnumerateArray().Select(s => s.GetProperty("kind").GetString()).Should().Equal("dash", "space", "dot", "space");

            // 3. A failing operation cancels the whole request and names its index.
            CallToolResult failed = await WriteRawAsync(client, "manage_line_styles", new()
            {
                ["operations"] = new object[]
                {
                    Style(Name("never created"), "#FFFFFF", 1, null),
                    new Dictionary<string, object?> { ["op"] = "update_style", ["name"] = Name("does not exist"), ["weight"] = 2 },
                },
            });
            failed.IsError.Should().BeTrue();
            Text(failed).Should().Contain("Operation 1");
            (await CountsAsync(client)).Should().Be((start.styles + 14, start.patterns + 3));

            // 4. Draw a detail line with a new style: it shows in the usage and blocks the deletion without a replacement.
            string used = Name("style 4");
            JsonElement drawn = await WriteAsync(client, "draw_detail", new()
            {
                ["viewId"] = planId,
                ["kind"] = "line",
                ["points"] = new[] { new[] { 0.0, 0.0 }, new[] { 2.0, 0.0 }, new[] { 2.0, 2.0 } },
                ["lineStyle"] = used,
            });
            pending.Add(drawn);
            StyleNamed(await ReadAsync(client, "list_line_styles", new() { ["limit"] = 500 }), used).GetProperty("usageCount").GetInt32().Should().Be(2);

            CallToolResult inUse = await WriteRawAsync(client, "manage_line_styles", new()
            {
                ["operations"] = new object[] { new Dictionary<string, object?> { ["op"] = "delete_style", ["name"] = used } },
                ["confirm"] = true,
            });
            inUse.IsError.Should().BeTrue();
            Text(inUse).Should().Contain("Operation 0");

            // 5. A pattern still used by a style cannot be deleted; a built-in style cannot be renamed or deleted.
            CallToolResult patternInUse = await WriteRawAsync(client, "manage_line_styles", new()
            {
                ["operations"] = new object[] { new Dictionary<string, object?> { ["op"] = "delete_pattern", ["name"] = Name("long") } },
                ["confirm"] = true,
            });
            patternInUse.IsError.Should().BeTrue();

            JsonElement all = await ReadAsync(client, "list_line_styles", new() { ["limit"] = 500 });
            string? builtIn = all.GetProperty("data").GetProperty("items").EnumerateArray().FirstOrDefault(s => s.GetProperty("isBuiltIn").GetBoolean()).ValueKind == JsonValueKind.Object
                ? all.GetProperty("data").GetProperty("items").EnumerateArray().First(s => s.GetProperty("isBuiltIn").GetBoolean()).GetProperty("name").GetString()
                : null;
            if (builtIn is not null)
            {
                CallToolResult rename = await WriteRawAsync(client, "manage_line_styles", new()
                {
                    ["operations"] = new object[] { new Dictionary<string, object?> { ["op"] = "update_style", ["name"] = builtIn, ["newName"] = Name("renamed builtin") } },
                });
                rename.IsError.Should().BeTrue();
                CallToolResult remove = await WriteRawAsync(client, "manage_line_styles", new()
                {
                    ["operations"] = new object[] { new Dictionary<string, object?> { ["op"] = "delete_style", ["name"] = builtIn } },
                    ["confirm"] = true,
                });
                remove.IsError.Should().BeTrue();
            }

            // 6. Undo the drawing, then the batch: back to the exact start.
            await UndoAsync(client, pending[^1]);
            pending.RemoveAt(pending.Count - 1);
            StyleNamed(await ReadAsync(client, "list_line_styles", new() { ["limit"] = 500 }), used).GetProperty("usageCount").GetInt32().Should().Be(0);
            await UndoAsync(client, pending[^1]);
            pending.RemoveAt(pending.Count - 1);
            (await CountsAsync(client)).Should().Be(start);

            // 7. A deletion with a replacement moves the curves; it cannot be undone by undo_action.
            JsonElement setup = await WriteAsync(client, "manage_line_styles", new()
            {
                ["operations"] = new object[] { Pattern(Name("p7"), ("dash", 0.005), ("space", 0.005)), Style(Name("old"), "#123456", 2, Name("p7")), Style(Name("new"), "#654321", 4, null) },
            });
            pending.Add(setup);
            JsonElement line = await WriteAsync(client, "draw_detail", new()
            {
                ["viewId"] = planId,
                ["kind"] = "line",
                ["points"] = new[] { new[] { 5.0, 5.0 }, new[] { 6.0, 5.0 } },
                ["lineStyle"] = Name("old"),
            });
            pending.Add(line);
            JsonElement deleted = await WriteAsync(client, "manage_line_styles", new()
            {
                ["operations"] = new object[] { new Dictionary<string, object?> { ["op"] = "delete_style", ["name"] = Name("old"), ["replaceWith"] = Name("new") } },
                ["confirm"] = true,
            });
            deleted.GetProperty("data").GetProperty("data").GetProperty("deletedCount").GetInt32().Should().Be(1);
            deleted.GetProperty("data").GetProperty("undo").GetProperty("available").GetBoolean().Should().BeFalse();
            StyleNamed(await ReadAsync(client, "list_line_styles", new() { ["limit"] = 500 }), Name("new")).GetProperty("usageCount").GetInt32().Should().Be(1);

            // The line is deleted (it now uses "new"), then the style is deleted; the setup is undone last.
            pending.RemoveAt(pending.Count - 1);
            long[] lineIds = line.GetProperty("data").GetProperty("data").GetProperty("created").EnumerateArray().Select(e => e.GetProperty("id").GetInt64()).ToArray();
            _ = await CallAsync(client, "delete_elements", new() { ["ids"] = lineIds, ["confirm"] = true, ["idempotencyKey"] = Key("delete-line") });
            JsonElement removeNew = await WriteAsync(client, "manage_line_styles", new()
            {
                ["operations"] = new object[] { new Dictionary<string, object?> { ["op"] = "delete_style", ["name"] = Name("new") } },
                ["confirm"] = true,
            });
            removeNew.GetProperty("data").GetProperty("data").GetProperty("deletedCount").GetInt32().Should().Be(1);
            JsonElement removeOld = await WriteAsync(client, "manage_line_styles", new()
            {
                ["operations"] = new object[] { new Dictionary<string, object?> { ["op"] = "delete_pattern", ["name"] = Name("p7") } },
                ["confirm"] = true,
            });
            removeOld.GetProperty("data").GetProperty("data").GetProperty("deletedCount").GetInt32().Should().Be(1);
            pending.Clear();
            (await CountsAsync(client)).Should().Be(start);
        }
        finally
        {
            for (int i = pending.Count - 1; i >= 0; i--)
            {
                _ = await client.CallToolRoutedAsync("undo_action", new Dictionary<string, object?> { ["callId"] = UndoId(pending[i]), ["idempotencyKey"] = Key("cleanup") }, cancellationToken: Ct);
            }

            await SaveAsync(dev);
        }

        (await CountsAsync(client)).Should().Be(start);
    }

    private static System.Threading.CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Dictionary<string, object?> Pattern(string name, params (string Kind, double Length)[] segments) =>
        new()
        {
            ["op"] = "create_pattern",
            ["name"] = name,
            ["segments"] = segments.Select(s => new Dictionary<string, object?> { ["kind"] = s.Kind, ["length"] = s.Length }).ToArray(),
        };

    private static Dictionary<string, object?> Style(string name, string color, int weight, string? pattern)
    {
        var operation = new Dictionary<string, object?> { ["op"] = "create_style", ["name"] = name, ["color"] = color, ["weight"] = weight };
        if (pattern is not null)
        {
            operation["pattern"] = pattern;
        }

        return operation;
    }

    private static JsonElement StyleNamed(JsonElement listed, string name) =>
        listed.GetProperty("data").GetProperty("items").EnumerateArray().Single(s => s.GetProperty("name").GetString() == name);

    private static async Task<(int Styles, int Patterns)> CountsAsync(McpClient client)
    {
        JsonElement listed = await ReadAsync(client, "list_line_styles", new() { ["includePatterns"] = true, ["includeUsage"] = false, ["limit"] = 500 });
        return (listed.GetProperty("data").GetProperty("totalCount").GetInt32(), listed.GetProperty("data").GetProperty("patterns").GetArrayLength());
    }

    private static Dictionary<string, object?> Gateway(string tool, Dictionary<string, object?> arguments) =>
        new() { ["tool"] = tool, ["arguments"] = arguments };

    private static string Key(string step) => "test-" + step + "-" + Guid.NewGuid().ToString("N");

    private static string UndoId(JsonElement write) => write.GetProperty("data").GetProperty("undo").GetProperty("callId").GetString()!;

    private static string Text(CallToolResult result) => result.Content.OfType<TextContentBlock>().Single().Text;

    private static async Task<CallToolResult> WriteRawAsync(McpClient client, string tool, Dictionary<string, object?> arguments)
    {
        if (!arguments.ContainsKey("idempotencyKey"))
        {
            arguments["idempotencyKey"] = Key(tool);
        }

        return await client.CallToolRoutedAsync("run_write_tool", Gateway(tool, arguments), cancellationToken: Ct);
    }

    private static async Task<JsonElement> WriteAsync(McpClient client, string tool, Dictionary<string, object?> arguments)
    {
        if (!arguments.ContainsKey("idempotencyKey"))
        {
            arguments["idempotencyKey"] = Key(tool);
        }

        return await CallAsync(client, "run_write_tool", Gateway(tool, arguments));
    }

    private static Task<JsonElement> ReadAsync(McpClient client, string tool, Dictionary<string, object?> arguments) =>
        CallAsync(client, "run_tool", Gateway(tool, arguments));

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

    private static async Task<bool> IsModifiedAsync(ClientSession dev)
    {
        JsonElement raw = await dev.Connection.SendRequestAsync(IpcProtocol.HostStatusMethod, Json("{}"), Ct);
        HostStatusResult status = raw.Deserialize(ContractsJsonContext.Default.HostStatusResult)!;
        return status.Documents.Single(d => d.IsActive).IsModified;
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
