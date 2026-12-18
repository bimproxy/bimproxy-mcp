// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using BIMproxy.Transport.Hosting;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using static BIMproxy.Revit.IntegrationTests.AcceptanceSupport;

namespace BIMproxy.Revit.IntegrationTests;

/// <summary>
/// Revit 2027: radial array, location line edit, wall end joins, align on an element and copy between views of
/// <c>modify_elements</c> on <c>BIMproxy-Test-Building.rvt</c>, on free-standing walls away from the building, each one undone.
/// </summary>
public sealed class ModifyElementsCoverageInRevitTests
{
    [Fact]
    public async Task Radial_set_curve_wall_join_and_align_to_an_element_are_each_undone()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        JsonElement levels = await CallJsonAsync(client, "list_levels", new());
        Assert.SkipUnless(
            levels.GetProperty("data").GetProperty("items").EnumerateArray().Any(l => l.GetProperty("name").GetString() == "B L01"),
            "Requires BIMproxy-Test-Building.rvt.");
        await SaveAsync(dev);

        long level = levels.GetProperty("data").GetProperty("items").EnumerateArray().First(l => l.GetProperty("name").GetString() == "B L01").GetProperty("element").GetProperty("id").GetInt64();
        var pending = new List<string>();
        try
        {
            long wall = await CreateWallAsync(client, level, [60.0, 0.0], [66.0, 0.0], pending);
            long other = await CreateWallAsync(client, level, [60.0, 8.0], [66.0, 8.0], pending);
            int walls = (await IdsAsync(client, "OST_Walls")).Count;
            Box start = await BoxAsync(client, wall);

            // Radial: three copies a quarter turn apart around a point away from the walls (no join with the original); undo removes them.
            JsonElement radial = await WriteJsonAsync(client, "modify_elements", Args(wall, "radial", ("center", new[] { 80.0, 30.0 }), ("angle", 90.0), ("count", 3)));
            pending.Add(UndoId(radial));
            radial.GetProperty("data").GetProperty("data").GetProperty("created").GetArrayLength().Should().Be(3);
            (await IdsAsync(client, "OST_Walls")).Count.Should().Be(walls + 3);
            (await BoxAsync(client, wall)).Should().Be(start, "the original does not move");
            await UndoAsync(client, radial);
            (await IdsAsync(client, "OST_Walls")).Count.Should().Be(walls);

            // Location line: the end goes 2 m further, then the undo puts it back; an arc-like or zero-length edit is refused.
            JsonElement longer = await WriteJsonAsync(client, "modify_elements", Args(wall, "set_curve", ("curveEnd", new[] { 68.0, 0.0 })));
            pending.Add(UndoId(longer));
            (await BoxAsync(client, wall)).MaxX.Should().BeApproximately(start.MaxX + 2, 0.01);
            await UndoAsync(client, longer);
            (await BoxAsync(client, wall)).Should().Be(start);
            CallToolResult noEnds = await client.CallToolRoutedAsync("run_write_tool", Gateway("modify_elements", Args(wall, "set_curve", ("idempotencyKey", Key("no-ends")))), cancellationToken: Ct);
            Text(noEnds).Should().Contain("curveStart");

            // Wall joins: disallowed at both ends, then the undo allows them again (so the same call changes them again).
            JsonElement apart = await WriteJsonAsync(client, "modify_elements", Args(wall, "wall_join", ("wallEnd", "both"), ("allowJoin", false)));
            pending.Add(UndoId(apart));
            apart.GetProperty("data").GetProperty("data").GetProperty("modified").GetArrayLength().Should().Be(1);
            await UndoAsync(client, apart);
            JsonElement again = await WriteJsonAsync(client, "modify_elements", Args(wall, "wall_join", ("wallEnd", "both"), ("allowJoin", false)));
            pending.Add(UndoId(again));
            again.GetProperty("data").GetProperty("data").GetProperty("modified").GetArrayLength().Should().Be(1);

            // Align on an element: the lower face of the wall goes onto the lower face of the other one.
            Box target = await BoxAsync(client, other);
            JsonElement aligned = await WriteJsonAsync(client, "modify_elements", Args(wall, "align", ("alignAxis", "y"), ("alignAnchor", "min"), ("alignToId", other)));
            pending.Add(UndoId(aligned));
            (await BoxAsync(client, wall)).MinY.Should().BeApproximately(target.MinY, 0.01);
            await UndoAsync(client, aligned);
            (await BoxAsync(client, wall)).Should().Be(start);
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

    [Fact]
    public async Task Copy_from_a_document_needs_exactly_one_source_and_a_known_one()
    {
        await using McpClient client = await StartServerAsync();
        long some = (await IdsAsync(client, "OST_Walls", 1)).FirstOrDefault();
        Assert.SkipWhen(some == 0, "Requires walls in the model.");

        CallToolResult none = await client.CallToolRoutedAsync("run_write_tool", Gateway("modify_elements", new() { ["ids"] = new[] { some }, ["operation"] = "copy_from_document", ["dryRun"] = true }), cancellationToken: Ct);
        Text(none).Should().Contain("sourceDocumentId");
        CallToolResult unknown = await client.CallToolRoutedAsync("run_write_tool", Gateway("modify_elements", new() { ["ids"] = new[] { some }, ["operation"] = "copy_from_document", ["sourceDocumentId"] = "not-a-document", ["dryRun"] = true }), cancellationToken: Ct);
        Text(unknown).Should().Contain("sourceDocumentId");
    }

    private static Dictionary<string, object?> Args(long id, string operation, params (string Name, object? Value)[] extra)
    {
        var arguments = new Dictionary<string, object?> { ["ids"] = new[] { id }, ["operation"] = operation };
        foreach ((string name, object? value) in extra)
        {
            arguments[name] = value;
        }

        return arguments;
    }

    private static async Task<long> CreateWallAsync(McpClient client, long level, double[] from, double[] to, List<string> pending)
    {
        JsonElement created = await CallJsonAsync(client, "create_wall", new()
        {
            ["points"] = new[] { from, to },
            ["baseLevelId"] = level,
            ["height"] = 3.0,
            ["typeId"] = 1740,
            ["idempotencyKey"] = Key("wall"),
        });
        pending.Add(UndoId(created));
        return created.GetProperty("data").GetProperty("data").GetProperty("walls")[0].GetProperty("element").GetProperty("id").GetInt64();
    }

    private static async Task UndoAsync(McpClient client, JsonElement write) =>
        _ = await CallJsonAsync(client, "undo_action", new() { ["callId"] = UndoId(write), ["idempotencyKey"] = Key("undo") });

    private static async Task<Box> BoxAsync(McpClient client, long id)
    {
        JsonElement result = await CallJsonAsync(client, "get_element_geometry", new() { ["ids"] = new[] { id } });
        JsonElement box = result.GetProperty("data").GetProperty("elements")[0].GetProperty("geometry").GetProperty("box");
        return new Box(
            Math.Round(box.GetProperty("min").GetProperty("x").GetDouble(), 3),
            Math.Round(box.GetProperty("min").GetProperty("y").GetDouble(), 3),
            Math.Round(box.GetProperty("max").GetProperty("x").GetDouble(), 3),
            Math.Round(box.GetProperty("max").GetProperty("y").GetDouble(), 3));
    }

    private sealed record Box(double MinX, double MinY, double MaxX, double MaxY);
}
