// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Contracts.Tools.Expert;
using BIMproxy.Transport.Hosting;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using static BIMproxy.Revit.IntegrationTests.AcceptanceSupport;
using static BIMproxy.Revit.IntegrationTests.VerificationSupport;

namespace BIMproxy.Revit.IntegrationTests;

/// <summary>
/// Revit 2027: <c>qa_check</c> 'warnings' filtered by elements, zone and failure name, each warning with all its elements, and the
/// <c>warningsOnCreated</c> count of a write check. Runs on <c>BIMproxy-Test-Building.rvt</c>, far from the building; everything
/// created is removed. Failures are found by name or GUID, never by their text.
/// </summary>
public sealed class WarningsByZoneInRevitTests
{
    private const string L00 = "B L00";
    private const string OverlapName = "OverlapFailures.WallsOverlap";
    private const string RoomsName = "RoomFailures.RoomsInSameRegionRooms";

    [Fact]
    public async Task Warnings_are_filtered_by_elements_zone_and_failure_name_and_list_all_their_elements()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        Dictionary<string, (long Id, double Elevation)> levels = await LevelsAsync(client);
        Assert.SkipUnless(levels.ContainsKey(L00), "Requires BIMproxy-Test-Building.rvt (level B L00).");
        long level = levels[L00].Id;
        long typeId = await WallTypeIdAsync(client, dev);
        var cleanup = new List<long>();
        try
        {
            // Zone A (x 500 to 506): two walls on top of each other. Zone B (x 540 to 546): two rooms, then the wall between them is deleted.
            List<long> first = await CreateWallsAsync(client, typeId, level, [[500, 100], [506, 100]]);
            cleanup.AddRange(first);
            JsonElement second = await CallSuccessAsync(client, "create_wall", WallArguments(typeId, level, [[500, 100], [506, 100]]));
            List<long> duplicate = Created(second);
            cleanup.AddRange(duplicate);
            List<long> outer = await CreateWallsAsync(client, typeId, level, [[540, 100], [546, 100], [546, 106], [540, 106]], closed: true);
            cleanup.AddRange(outer);
            List<long> partition = await CreateWallsAsync(client, typeId, level, [[543, 100], [543, 106]]);
            cleanup.AddRange(partition);
            var rooms = new List<long>();
            foreach (double x in new[] { 541.5, 544.5 })
            {
                JsonElement room = await CallSuccessAsync(client, "create_room", new Dictionary<string, object?> { ["levelId"] = level, ["point"] = new[] { x, 103.0 }, ["idempotencyKey"] = NewKey("room") });
                rooms.Add(room.GetProperty("data").GetProperty("data").GetProperty("rooms")[0].GetProperty("element").GetProperty("id").GetInt64());
            }

            cleanup.AddRange(rooms);
            _ = await CallSuccessAsync(client, "delete_elements", new Dictionary<string, object?> { ["ids"] = partition, ["confirm"] = true, ["idempotencyKey"] = NewKey("delete") });
            cleanup.RemoveAll(partition.Contains);

            // By elements: the overlap that involves the first wall, with both walls listed.
            JsonElement[] byIds = await WarningsAsync(client, new() { ["ids"] = new[] { first[0] } });
            JsonElement overlap = byIds.Should().ContainSingle().Subject;
            overlap.GetProperty("failureName").GetString().Should().Be(OverlapName);
            overlap.GetProperty("failureId").GetString().Should().NotBeNullOrEmpty();
            Elements(overlap).Should().Contain([first[0], duplicate[0]]);
            overlap.GetProperty("elementCount").GetInt32().Should().Be(Elements(overlap).Length);

            // By zone: each box finds its own warning and not the other.
            JsonElement[] inA = await WarningsAsync(client, new() { ["box"] = Box(498, 98, -10, 508, 108, 50) });
            inA.Should().OnlyContain(w => w.GetProperty("failureName").GetString() == OverlapName);
            inA.Should().Contain(w => Elements(w).Contains(first[0]));
            JsonElement[] inB = await WarningsAsync(client, new() { ["box"] = Box(538, 98, -10, 548, 108, 50) });
            inB.Should().OnlyContain(w => w.GetProperty("failureName").GetString() == RoomsName);
            JsonElement rooming = inB.Should().ContainSingle().Subject;
            Elements(rooming).Should().Contain(rooms);
            (await WarningsAsync(client, new() { ["box"] = Box(600, 98, -10, 610, 108, 50) })).Should().BeEmpty("nothing is there");

            // By failure name, and the three filters combined (and).
            (await WarningsAsync(client, new() { ["failureNames"] = new[] { RoomsName } })).Should().Contain(w => Elements(w).Contains(rooms[0]))
                .And.OnlyContain(w => w.GetProperty("failureName").GetString() == RoomsName);
            (await WarningsAsync(client, new() { ["failureNames"] = new[] { OverlapName }, ["box"] = Box(538, 98, -10, 548, 108, 50) })).Should().BeEmpty("the overlap is in the other zone");
            (await WarningsAsync(client, new() { ["failureNames"] = new[] { RoomsName }, ["ids"] = new[] { rooms[1] }, ["box"] = Box(538, 98, -10, 548, 108, 50) })).Should().ContainSingle();

            // The summary counts are unchanged by the filters' existence, and an unknown name is refused.
            JsonElement summary = await CallSuccessAsync(client, "qa_check", new Dictionary<string, object?> { ["check"] = "summary" });
            summary.GetProperty("data").GetProperty("counts").EnumerateArray().Should().Contain(c => c.GetProperty("check").GetString() == "warnings");
            var unknown = new Dictionary<string, object?> { ["check"] = "warnings", ["failureNames"] = new[] { "OverlapFailures.WallsOverlapp" } };
            var result = await client.CallToolRoutedAsync("qa_check", unknown, cancellationToken: TestContext.Current.CancellationToken);
            result.IsError.Should().BeTrue();

            // The order is stable: failure name, then the lowest element id.
            JsonElement all = await CallSuccessAsync(client, "qa_check", new Dictionary<string, object?> { ["check"] = "warnings", ["limit"] = 200 });
            (string Name, long Id)[] order = [.. all.GetProperty("data").GetProperty("items").EnumerateArray()
                .Select(w => (w.TryGetProperty("failureName", out JsonElement n) ? n.GetString()! : w.GetProperty("failureId").GetString()!, Elements(w).DefaultIfEmpty(long.MaxValue).Min()))];
            order.Should().BeInAscendingOrder(Comparer<(string Name, long Id)>.Create((x, y) => string.CompareOrdinal(x.Name, y.Name) is var c and not 0 ? c : x.Id.CompareTo(y.Id)));
        }
        finally
        {
            await DeleteAsync(client, cleanup);
        }
    }

    [Fact]
    public async Task A_write_that_creates_an_overlapping_wall_reports_one_warning_on_created_and_a_clean_write_none()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        Dictionary<string, (long Id, double Elevation)> levels = await LevelsAsync(client);
        Assert.SkipUnless(levels.ContainsKey(L00), "Requires BIMproxy-Test-Building.rvt (level B L00).");
        long level = levels[L00].Id;
        long typeId = await WallTypeIdAsync(client, dev);
        var cleanup = new List<long>();
        try
        {
            JsonElement clean = await CallSuccessAsync(client, "create_wall", WallArguments(typeId, level, [[560, 100], [566, 100]]));
            cleanup.AddRange(Created(clean));
            CheckOf(clean).TryGetProperty("warningsOnCreated", out _).Should().BeFalse("no warning involves the new wall");

            JsonElement overlapping = await CallSuccessAsync(client, "create_wall", WallArguments(typeId, level, [[560, 100], [566, 100]]));
            cleanup.AddRange(Created(overlapping));
            Log("check: " + CheckOf(overlapping).GetRawText());
            CheckOf(overlapping).GetProperty("warningsOnCreated").GetInt32().Should().Be(1);
        }
        finally
        {
            await DeleteAsync(client, cleanup);
        }
    }

    [Fact]
    public async Task A_name_in_an_element_does_not_reach_the_text_of_a_warning()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        Dictionary<string, (long Id, double Elevation)> levels = await LevelsAsync(client);
        Assert.SkipUnless(levels.ContainsKey(L00), "Requires BIMproxy-Test-Building.rvt (level B L00).");
        long level = levels[L00].Id;
        long typeId = await WallTypeIdAsync(client, dev);
        var cleanup = new List<long>();
        const string expertMode = IpcProtocol.DevMethodPrefix + "expertMode";
        _ = await dev.Connection.SendRequestAsync(expertMode, Parse("{\"mode\":\"trust\"}"), TestContext.Current.CancellationToken);
        try
        {
            cleanup.AddRange(await CreateWallsAsync(client, typeId, level, [[580, 100], [586, 100]]));
            JsonElement second = await CallSuccessAsync(client, "create_wall", WallArguments(typeId, level, [[580, 100], [586, 100]]));
            cleanup.AddRange(Created(second));
            string rename = "var wall = ctx.Document.GetElement(new ElementId(" + Invariant(Created(second)[0]) + "L)); var type = ctx.Document.GetElement(wall.GetTypeId());"
                + " using (var t = new Transaction(ctx.Document, \"canary\")) { t.Start(); type.Name = \"Canary Tower\"; t.Commit(); }";
            _ = await CallSuccessAsync(client, ExecuteCsharpTool.Name, new Dictionary<string, object?>
            {
                ["code"] = rename,
                ["purpose"] = "Name a wall type for the privacy check.",
                ["mode"] = "write",
                ["idempotencyKey"] = NewKey("canary"),
            });

            CallToolResult result = await client.CallToolRoutedAsync("qa_check", new Dictionary<string, object?> { ["check"] = "warnings", ["ids"] = Created(second) }, cancellationToken: TestContext.Current.CancellationToken);
            string text = result.Content.OfType<TextContentBlock>().Single().Text;
            result.IsError.Should().NotBe(true, text);
            using JsonDocument document = JsonDocument.Parse(text);
            Assert.SkipWhen(document.RootElement.GetProperty("privacy").GetString() == "open", "The Open privacy level shows real names.");
            text.Should().NotContain("Canary Tower");
        }
        finally
        {
            _ = await dev.Connection.SendRequestAsync(expertMode, Parse("{\"mode\":\"off\"}"), TestContext.Current.CancellationToken);
            await DeleteAsync(client, cleanup);
        }
    }

    private static JsonElement CheckOf(JsonElement write) => write.GetProperty("data").GetProperty("check");

    private static Dictionary<string, object?> WallArguments(long typeId, long level, double[][] points) => new()
    {
        ["points"] = points,
        ["typeId"] = typeId,
        ["baseLevelId"] = level,
        ["height"] = 3.0,
        ["idempotencyKey"] = NewKey("wall"),
    };

    private static Dictionary<string, object?> Box(double x0, double y0, double z0, double x1, double y1, double z1) => new()
    {
        ["min"] = new[] { x0, y0, z0 },
        ["max"] = new[] { x1, y1, z1 },
    };

    private static long[] Elements(JsonElement warning) => [.. warning.GetProperty("elements").EnumerateArray().Select(e => e.GetInt64())];

    private static async Task<JsonElement[]> WarningsAsync(McpClient client, Dictionary<string, object?> filters)
    {
        var arguments = new Dictionary<string, object?> { ["check"] = "warnings", ["limit"] = 200 };
        foreach (KeyValuePair<string, object?> filter in filters)
        {
            arguments[filter.Key] = filter.Value;
        }

        JsonElement response = await CallSuccessAsync(client, "qa_check", arguments);
        return [.. response.GetProperty("data").GetProperty("items").EnumerateArray().Select(i => i.Clone())];
    }
}
