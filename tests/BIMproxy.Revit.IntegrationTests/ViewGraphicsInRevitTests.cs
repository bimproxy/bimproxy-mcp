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
/// Revit 2027 integration tests for view filters, graphic overrides, view range, crop region on
/// <c>BIMproxy-Test-Building.rvt</c>, through the optional tools gateway, then undone.
/// </summary>
public sealed class ViewGraphicsInRevitTests
{
    private const int MaxMessageBytes = 16 * 1024 * 1024;
    private const string MutateLevelMethod = IpcProtocol.DevMethodPrefix + "mutateLevel";

    [Fact]
    public async Task Building_model_creates_and_applies_filters_overrides_graphics_sets_range_and_crop_then_undoes()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession devSession = await ConnectDevAsync();

        JsonElement views = await CallSuccessAsync(client, "list_views", new Dictionary<string, object?> { ["viewType"] = "FloorPlan" });
        JsonElement plan = views.GetProperty("data").GetProperty("items").EnumerateArray()
            .FirstOrDefault(v => v.GetProperty("name").GetString() == "B L01");
        Assert.SkipUnless(plan.ValueKind == JsonValueKind.Object, "Requires BIMproxy-Test-Building.rvt (plan B L01).");
        long planId = plan.GetProperty("element").GetProperty("id").GetInt64();
        int filtersBefore = (await CallSuccessAsync(client, "run_tool", Gateway("list_view_filters", new())))
            .GetProperty("data").GetProperty("totalCount").GetInt32();
        JsonElement walls = await CallSuccessAsync(client, "query_elements", new Dictionary<string, object?> { ["categories"] = new[] { "OST_Walls" } });
        long[] wallIds = walls.GetProperty("data").GetProperty("items").EnumerateArray().Take(4)
            .Select(w => w.GetProperty("element").GetProperty("id").GetInt64()).ToArray();
        JsonElement rangeBefore = await DryRunDataAsync(client, "set_view_range", new() { ["viewId"] = planId, ["top"] = 50.0 });
        JsonElement cropBefore = await DryRunDataAsync(client, "set_crop_region", new() { ["viewId"] = planId, ["visible"] = false });
        await SaveWorkingCopyAsync(devSession);
        var undoCallIds = new List<string>();

        try
        {
            // 1. A filter on walls by mark, and one on long walls (a length in metres).
            JsonElement byMark = await WriteAsync(client, undoCallIds, "create_view_filter", new()
            {
                ["name"] = "BIMproxy test walls",
                ["categories"] = new[] { "OST_Walls" },
                ["rules"] = new[] { new Dictionary<string, object?> { ["parameter"] = "ALL_MODEL_MARK", ["operator"] = "beginsWith", ["value"] = "B-L01" } },
            });
            long filterId = byMark.GetProperty("filter").GetProperty("id").GetInt64();
            byMark.GetProperty("ruleCount").GetInt32().Should().Be(1);
            byMark.GetProperty("categories")[0].GetProperty("builtIn").GetString().Should().Be("OST_Walls");

            JsonElement tall = await WriteAsync(client, undoCallIds, "create_view_filter", new()
            {
                ["name"] = "BIMproxy test tall walls",
                ["categories"] = new[] { "OST_Walls" },
                ["rules"] = new[]
                {
                    new Dictionary<string, object?> { ["parameter"] = "CURVE_ELEM_LENGTH", ["operator"] = "greaterThan", ["value"] = 2.5 },
                    new Dictionary<string, object?> { ["parameter"] = "ALL_MODEL_MARK", ["operator"] = "hasValue" },
                },
                ["matchAny"] = true,
            });
            tall.GetProperty("ruleCount").GetInt32().Should().Be(2);

            // 2. A duplicate name and a parameter walls do not have are refused.
            (await ErrorTextAsync(client, "create_view_filter", new()
            {
                ["name"] = "BIMproxy test walls",
                ["categories"] = new[] { "OST_Walls" },
            })).Should().Contain("already has this name");
            (await ErrorTextAsync(client, "create_view_filter", new()
            {
                ["name"] = "BIMproxy test bad",
                ["categories"] = new[] { "OST_Walls", "OST_Doors" },
                ["rules"] = new[] { new Dictionary<string, object?> { ["parameter"] = "WALL_USER_HEIGHT_PARAM", ["operator"] = "equals", ["value"] = 3.0 } },
            })).Should().Contain("available");

            JsonElement listed = await CallSuccessAsync(client, "run_tool", Gateway("list_view_filters", new()));
            AssertNoCanaryLeak(listed.GetRawText());
            listed.GetProperty("data").GetProperty("totalCount").GetInt32().Should().Be(filtersBefore + 2);

            // 3. The filter is applied to the plan, coloured red and halftone, then hidden; the plan lists it.
            JsonElement applied = await WriteAsync(client, undoCallIds, "apply_view_filter", new()
            {
                ["viewId"] = planId,
                ["filterId"] = filterId,
                ["overrides"] = new Dictionary<string, object?> { ["lineColor"] = "#FF0000", ["surfaceColor"] = "#FFCCCC", ["halftone"] = true, ["lineWeight"] = 6 },
            });
            applied.GetProperty("applied").GetBoolean().Should().BeTrue();
            applied.GetProperty("visible").GetBoolean().Should().BeTrue();
            JsonElement hidden = await WriteAsync(client, undoCallIds, "apply_view_filter", new() { ["viewId"] = planId, ["filterId"] = filterId, ["visible"] = false });
            hidden.GetProperty("visible").GetBoolean().Should().BeFalse();
            JsonElement inPlan = await CallSuccessAsync(client, "run_tool", Gateway("list_view_filters", new() { ["viewId"] = planId }));
            JsonElement entry = inPlan.GetProperty("data").GetProperty("items").EnumerateArray()
                .Single(f => f.GetProperty("element").GetProperty("id").GetInt64() == filterId);
            entry.GetProperty("inView").GetProperty("visible").GetBoolean().Should().BeFalse();
            (await ErrorTextAsync(client, "apply_view_filter", new()
            {
                ["viewId"] = planId,
                ["filterId"] = filterId,
                ["overrides"] = new Dictionary<string, object?> { ["lineColor"] = "red" },
            })).Should().Contain("#RRGGBB");

            // 4. Doors drawn blue, four walls hidden in the plan.
            JsonElement overridden = await WriteAsync(client, undoCallIds, "override_graphics", new()
            {
                ["viewId"] = planId,
                ["categories"] = new[] { "OST_Doors" },
                ["overrides"] = new Dictionary<string, object?> { ["lineColor"] = "#0000FF", ["transparency"] = 40 },
            });
            overridden.GetProperty("categories")[0].GetProperty("builtIn").GetString().Should().Be("OST_Doors");
            JsonElement hiddenWalls = await WriteAsync(client, undoCallIds, "override_graphics", new()
            {
                ["viewId"] = planId,
                ["elementIds"] = wallIds,
                ["visible"] = false,
                ["overrides"] = new Dictionary<string, object?> { ["cutLineColor"] = "#00FF00", ["cutLineWeight"] = 8 },
            });
            hiddenWalls.GetProperty("elements").GetInt32().Should().Be(wallIds.Length);

            // 5. View range: cut at 1.5 m, depth below the level; planes out of order are refused.
            JsonElement range = await WriteAsync(client, undoCallIds, "set_view_range", new()
            {
                ["viewId"] = planId,
                ["top"] = 3.0,
                ["cut"] = 1.5,
                ["bottom"] = 0.0,
                ["depth"] = -0.5,
            });
            range.GetProperty("cut").GetProperty("offset").GetDouble().Should().BeApproximately(1.5, 1e-6);
            range.GetProperty("depth").GetProperty("offset").GetDouble().Should().BeApproximately(-0.5, 1e-6);
            (await ErrorTextAsync(client, "set_view_range", new() { ["viewId"] = planId, ["top"] = 1.0, ["cut"] = 2.0 })).Should().Contain("not in order");

            // 6. Crop to a rectangle in project coordinates, then around four walls.
            JsonElement crop = await WriteAsync(client, undoCallIds, "set_crop_region", new()
            {
                ["viewId"] = planId,
                ["min"] = new Dictionary<string, object?> { ["x"] = 0.0, ["y"] = 0.0 },
                ["max"] = new Dictionary<string, object?> { ["x"] = 10.0, ["y"] = 8.0 },
                ["visible"] = true,
            });
            crop.GetProperty("active").GetBoolean().Should().BeTrue();
            crop.GetProperty("min")[0].GetDouble().Should().BeApproximately(0, 0.01);
            crop.GetProperty("max")[1].GetDouble().Should().BeApproximately(8, 0.01);
            JsonElement fitted = await WriteAsync(client, undoCallIds, "set_crop_region", new() { ["viewId"] = planId, ["elementIds"] = wallIds, ["margin"] = 2.0 });
            fitted.GetProperty("active").GetBoolean().Should().BeTrue();

            // 7. Undo everything: filters gone, range and crop as before.
            for (int i = undoCallIds.Count - 1; i >= 0; i--)
            {
                _ = await CallSuccessAsync(client, "undo_action", new Dictionary<string, object?>
                {
                    ["callId"] = undoCallIds[i],
                    ["idempotencyKey"] = NewKey("undo-" + i),
                });
            }

            undoCallIds.Clear();
            (await CallSuccessAsync(client, "run_tool", Gateway("list_view_filters", new())))
                .GetProperty("data").GetProperty("totalCount").GetInt32().Should().Be(filtersBefore);
            JsonElement rangeAfter = await DryRunDataAsync(client, "set_view_range", new() { ["viewId"] = planId, ["top"] = 50.0 });
            rangeAfter.GetProperty("cut").GetRawText().Should().Be(rangeBefore.GetProperty("cut").GetRawText());
            rangeAfter.GetProperty("depth").GetRawText().Should().Be(rangeBefore.GetProperty("depth").GetRawText());
            JsonElement cropAfter = await DryRunDataAsync(client, "set_crop_region", new() { ["viewId"] = planId, ["visible"] = false });
            cropAfter.GetProperty("active").GetBoolean().Should().Be(cropBefore.GetProperty("active").GetBoolean());
            cropAfter.GetProperty("min").GetRawText().Should().Be(cropBefore.GetProperty("min").GetRawText());
            cropAfter.GetProperty("max").GetRawText().Should().Be(cropBefore.GetProperty("max").GetRawText());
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

    private static async Task<JsonElement> WriteAsync(McpClient client, List<string> undoCallIds, string tool, Dictionary<string, object?> arguments)
    {
        arguments["idempotencyKey"] = NewKey(tool);
        JsonElement result = await CallSuccessAsync(client, "run_write_tool", Gateway(tool, arguments));
        AssertNoCanaryLeak(result.GetRawText());
        undoCallIds.Add(result.GetProperty("data").GetProperty("undo").GetProperty("callId").GetString()!);
        return result.GetProperty("data").GetProperty("data");
    }

    private static async Task<JsonElement> DryRunDataAsync(McpClient client, string tool, Dictionary<string, object?> arguments)
    {
        arguments["dryRun"] = true;
        arguments["idempotencyKey"] = NewKey("dry-" + tool);
        JsonElement result = await CallSuccessAsync(client, "run_write_tool", Gateway(tool, arguments));
        return result.GetProperty("data").GetProperty("data");
    }

    private static async Task<string> ErrorTextAsync(McpClient client, string tool, Dictionary<string, object?> arguments)
    {
        arguments["idempotencyKey"] = NewKey("bad-" + tool);
        CallToolResult result = await client.CallToolRoutedAsync("run_write_tool", Gateway(tool, arguments), cancellationToken: TestContext.Current.CancellationToken);
        result.IsError.Should().BeTrue();
        return GetText(result);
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
