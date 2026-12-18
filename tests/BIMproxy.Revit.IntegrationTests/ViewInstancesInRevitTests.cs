// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Transport.Hosting;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using static BIMproxy.Revit.IntegrationTests.AcceptanceSupport;

namespace BIMproxy.Revit.IntegrationTests;

/// <summary>
/// Revit 2027 integration tests for <c>place_instance</c> with <c>viewId</c> on <c>BIMproxy-Test-Building.rvt</c>
/// (plan B L01, an elevation, a schedule, sheet A-101): detail components and generic annotations placed in views, the
/// views and families that do not fit refused, everything undone. The model's own types are used: placements skip when
/// it has none of a kind.
/// </summary>
public sealed class ViewInstancesInRevitTests
{
    private static readonly string[] Categories = ["OST_DetailComponents", "OST_GenericAnnotation"];

    [Fact]
    public async Task Building_model_places_detail_components_and_annotations_in_views_and_undoes()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();

        JsonElement plan = Item(await CallJsonAsync(client, "list_views", new() { ["viewType"] = "FloorPlan" }), "name", "B L01");
        JsonElement sheet = Item(await CallJsonAsync(client, "list_sheets", new()), "number", "A-101");
        Assert.SkipUnless(plan.ValueKind == JsonValueKind.Object && sheet.ValueKind == JsonValueKind.Object, "Requires BIMproxy-Test-Building.rvt (plan B L01 and sheet A-101).");
        long planId = Id(plan);
        long sheetId = Id(sheet);
        long elevationId = Id((await CallJsonAsync(client, "list_views", new() { ["viewType"] = "Elevation" })).GetProperty("data").GetProperty("items")[0]);
        long scheduleId = Id((await CallJsonAsync(client, "list_views", new() { ["viewType"] = "Schedule" })).GetProperty("data").GetProperty("items")[0]);
        long levelId = Id(Item(await CallJsonAsync(client, "list_levels", new()), "name", "B L01"));
        long columnType = (await TypeIdsAsync(client, "OST_Columns"))[0];
        List<long> details = await TypeIdsAsync(client, "OST_DetailComponents");
        List<long> annotations = await TypeIdsAsync(client, "OST_GenericAnnotation");
        int before = await CountAsync(client);
        await SaveAsync(dev);
        var pending = new List<string>();

        try
        {
            // 1. A model family in a view is refused.
            (await RefusedAsync(client, new() { ["typeId"] = columnType, ["point"] = new[] { 2.0, 2.0 }, ["viewId"] = planId }))
                .Should().Contain("applies to detail components");

            // 2. Detail components: the dry run tells point families from line-based ones.
            long? pointDetail = null;
            long? lineDetail = null;
            foreach (long type in details)
            {
                // The probe refuses line-based types on purpose: re-arm so the breaker's consecutive-failure rule (not under
                // test here) does not stop the next calls.
                await RearmAsync(dev);
                CallToolResult dry = await PlaceRawAsync(client, new() { ["typeId"] = type, ["point"] = new[] { 2.0, 2.0 }, ["viewId"] = planId, ["dryRun"] = true });
                if (dry.IsError != true)
                {
                    pointDetail ??= type;
                }
                else if (Text(dry).Contains("needs 'end'", StringComparison.Ordinal))
                {
                    lineDetail ??= type;
                }
            }

            await RearmAsync(dev);
            if (pointDetail is { } detail)
            {
                (await RefusedAsync(client, new() { ["typeId"] = detail, ["point"] = new[] { 2.0, 2.0 }, ["levelId"] = levelId }))
                    .Should().Contain("placed in a view");
                (await RefusedAsync(client, new() { ["typeId"] = detail, ["point"] = new[] { 0.1, 0.1 }, ["viewId"] = sheetId }))
                    .Should().Contain("not on sheets");
                (await RefusedAsync(client, new() { ["typeId"] = detail, ["point"] = new[] { 0.0, 0.0 }, ["viewId"] = scheduleId }))
                    .Should().Contain("schedule");

                JsonElement inPlan = await WriteJsonAsync(client, "place_instance", new() { ["typeId"] = detail, ["point"] = new[] { 2.0, 2.0 }, ["viewId"] = planId, ["rotationDegrees"] = 30 });
                pending.Add(UndoId(inPlan));
                JsonElement inElevation = await WriteJsonAsync(client, "place_instance", new() { ["typeId"] = detail, ["point"] = new[] { 1.0, 1.0 }, ["viewId"] = elevationId });
                pending.Add(UndoId(inElevation));
            }

            if (lineDetail is { } line)
            {
                JsonElement placed = await WriteJsonAsync(client, "place_instance", new() { ["typeId"] = line, ["point"] = new[] { 0.0, -1.0 }, ["end"] = new[] { 4.0, -1.0 }, ["viewId"] = planId });
                pending.Add(UndoId(placed));
            }

            // 3. A generic annotation on the sheet and in the plan.
            if (annotations.Count > 0)
            {
                JsonElement onSheet = await WriteJsonAsync(client, "place_instance", new() { ["typeId"] = annotations[0], ["point"] = new[] { 0.1, 0.1 }, ["viewId"] = sheetId });
                pending.Add(UndoId(onSheet));
                JsonElement inPlan = await WriteJsonAsync(client, "place_instance", new() { ["typeId"] = annotations[0], ["point"] = new[] { 4.0, 4.0 }, ["viewId"] = planId });
                pending.Add(UndoId(inPlan));
            }

            (await CountAsync(client)).Should().Be(before + pending.Count);

            // 4. Undo, last first: back to the start.
            pending.Reverse();
            foreach (string callId in pending)
            {
                _ = await CallJsonAsync(client, "undo_action", new() { ["callId"] = callId, ["idempotencyKey"] = Key("undo") });
            }

            int placedCount = pending.Count;
            pending.Clear();
            (await CountAsync(client)).Should().Be(before);
            Assert.SkipWhen(placedCount == 0, "The model has no detail component or generic annotation type: only the refusals ran.");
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

    private static long Id(JsonElement item) => item.GetProperty("element").GetProperty("id").GetInt64();

    private static JsonElement Item(JsonElement page, string property, string value) =>
        page.GetProperty("data").GetProperty("items").EnumerateArray().FirstOrDefault(i => i.GetProperty(property).GetString() == value);

    private static async Task<List<long>> TypeIdsAsync(McpClient client, string category)
    {
        CallToolResult result = await client.CallToolRoutedAsync("list_types", new Dictionary<string, object?> { ["category"] = category }, cancellationToken: Ct);
        if (result.IsError == true)
        {
            return [];
        }

        using JsonDocument document = JsonDocument.Parse(Text(result));
        return document.RootElement.GetProperty("data").GetProperty("items").EnumerateArray().Select(Id).ToList();
    }

    private static async Task<int> CountAsync(McpClient client) =>
        (await CallJsonAsync(client, "query_elements", new() { ["categories"] = Categories, ["limit"] = 1 })).GetProperty("data").GetProperty("totalCount").GetInt32();

    private static async Task<CallToolResult> PlaceRawAsync(McpClient client, Dictionary<string, object?> arguments)
    {
        arguments["idempotencyKey"] = Key("place");
        return await client.CallToolRoutedAsync("run_write_tool", Gateway("place_instance", arguments), cancellationToken: Ct);
    }

    private static async Task RearmAsync(ClientSession dev) =>
        _ = await dev.Connection.SendRequestAsync(IpcProtocol.DevMethodPrefix + "circuitBreaker", Json("{\"action\":\"rearm\"}"), Ct);

    private static async Task<string> RefusedAsync(McpClient client, Dictionary<string, object?> arguments)
    {
        CallToolResult result = await PlaceRawAsync(client, arguments);
        result.IsError.Should().BeTrue();
        return Text(result);
    }
}
