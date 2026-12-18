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
/// Revit 2027 integration tests of four refusals on <c>BIMproxy-Test-Building.rvt</c>: a hosted instance mirrored without its
/// host, a 3D view with a locked orientation, <c>save_document</c> without <c>mode</c>, and <c>query_elements</c> on an
/// ambiguous parameter name or an ElementId parameter. Nothing depends on the language of Revit: names come from the model,
/// ids from the built-in identifiers. Every write is undone. Refusals are few and different, so the circuit breaker stays shut.
/// </summary>
public sealed class SessionRefusalsInRevitTests
{
    [Fact]
    public async Task A_hosted_instance_alone_is_refused_with_its_host_and_mirrors_with_it_in_one_undo()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        long baseLevel = await LevelIdAsync(client, "B L01");
        Assert.SkipUnless(baseLevel != 0, "Requires BIMproxy-Test-Building.rvt (level B L01).");
        long doorType = await FirstTypeAsync(client, "OST_Doors");
        Assert.SkipUnless(doorType != 0, "The model holds no door type.");
        long wallType = await WallTypeOfKindAsync(dev, "Basic");
        await SaveWorkingCopyAsync(dev);
        var undoCallIds = new List<string>();

        try
        {
            // A free-standing wall with a door, away from the building.
            JsonElement wallResult = await WriteAsync(client, undoCallIds, "create_wall", new()
            {
                ["points"] = new[] { new[] { 60.0, 0.0 }, new[] { 66.0, 0.0 } },
                ["typeId"] = wallType,
                ["baseLevelId"] = baseLevel,
                ["height"] = 3.0,
            });
            long wall = wallResult.GetProperty("data").GetProperty("data").GetProperty("walls")[0].GetProperty("element").GetProperty("id").GetInt64();
            JsonElement doorResult = await WriteAsync(client, undoCallIds, "place_hosted_instance", new()
            {
                ["hostId"] = wall,
                ["typeId"] = doorType,
                ["distanceAlongWall"] = 3.0,
            });
            long door = doorResult.GetProperty("data").GetProperty("data").GetProperty("instance").GetProperty("element").GetProperty("id").GetInt64();
            int wallsBefore = await CountAsync(client, "OST_Walls");
            int doorsBefore = await CountAsync(client, "OST_Doors");

            // 1. The door alone: refused before Revit is asked, with the pair (door, host) and the way out.
            CallToolResult alone = await CallRawAsync(client, "modify_elements", Mirror(new[] { door }, 80.0));
            alone.IsError.Should().BeTrue();
            string refusal = GetText(alone);
            refusal.Should().Contain("invalid_arguments");
            refusal.Should().Contain("hosted");
            refusal.Should().Contain(door + ":" + wall);
            refusal.Should().Contain("'ids'");
            (await CountAsync(client, "OST_Doors")).Should().Be(doorsBefore);

            // 2. The door and its wall: both are mirrored, one undo removes both.
            JsonElement mirrored = await WriteAsync(client, undoCallIds, "modify_elements", Mirror(new[] { wall, door }, 80.0));
            mirrored.GetProperty("data").GetProperty("data").GetProperty("created").GetArrayLength().Should().BeGreaterThanOrEqualTo(2);
            (await CountAsync(client, "OST_Walls")).Should().Be(wallsBefore + 1);
            (await CountAsync(client, "OST_Doors")).Should().Be(doorsBefore + 1);
            await UndoAsync(client, undoCallIds);
            (await CountAsync(client, "OST_Walls")).Should().Be(wallsBefore);
            (await CountAsync(client, "OST_Doors")).Should().Be(doorsBefore);
        }
        finally
        {
            while (undoCallIds.Count > 0)
            {
                await UndoAsync(client, undoCallIds);
            }

            await SaveWorkingCopyAsync(dev);
        }
    }

    [Fact]
    public async Task A_locked_3d_view_names_the_way_out_and_unlocking_is_undone_with_its_lock()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        Assert.SkipUnless(await LevelIdAsync(client, "B L01") != 0, "Requires BIMproxy-Test-Building.rvt (level B L01).");
        await SaveWorkingCopyAsync(dev);
        var undoCallIds = new List<string>();
        long view = 0;

        try
        {
            JsonElement created = await WriteAsync(client, undoCallIds, "create_view", new()
            {
                ["kind"] = "threeD",
                ["name"] = "BIMproxy lock " + Guid.NewGuid().ToString("N")[..6],
            });
            view = created.GetProperty("data").GetProperty("data").GetProperty("view").GetProperty("element").GetProperty("id").GetInt64();

            // The dev lock modifies the view after its creation: the creation can no longer be undone (that is the
            // conflict check working), so the view is removed through the dev hook at the end.
            undoCallIds.Clear();
            _ = await dev.Connection.SendRequestAsync(MutateLevelMethod, Parse("{\"action\":\"lockView3D\",\"id\":" + view + "}"), TestContext.Current.CancellationToken);

            // 1. Locked: eye and target are refused, and the hint names the argument.
            CallToolResult refused = await CallRawAsync(client, "set_view_properties", Orient(view, 10.0, false));
            refused.IsError.Should().BeTrue();
            string text = GetText(refused);
            text.Should().Contain("unlockOrientation");
            text.Should().Contain("eye");

            // 2. With unlockOrientation: oriented, and left unlocked (a second orientation needs no flag).
            JsonElement done = await WriteAsync(client, undoCallIds, "set_view_properties", Orient(view, 12.0, true));
            done.GetProperty("data").GetProperty("data").GetProperty("views")[0].GetProperty("changed").EnumerateArray().Select(c => c.GetString()).Should().Contain("orientation");
            _ = await WriteAsync(client, undoCallIds, "set_view_properties", Orient(view, 14.0, false));
            await UndoAsync(client, undoCallIds);

            // 3. Undo of the unlocking: the lock is back, so the refusal is back.
            await UndoAsync(client, undoCallIds);
            CallToolResult again = await CallRawAsync(client, "set_view_properties", Orient(view, 16.0, false));
            again.IsError.Should().BeTrue();
            GetText(again).Should().Contain("unlockOrientation");
        }
        finally
        {
            while (undoCallIds.Count > 0)
            {
                await UndoAsync(client, undoCallIds);
            }

            if (view != 0)
            {
                _ = await dev.Connection.SendRequestAsync(MutateLevelMethod, Parse("{\"action\":\"deleteView\",\"id\":" + view + "}"), TestContext.Current.CancellationToken);
            }

            await SaveWorkingCopyAsync(dev);
        }
    }

    [Fact]
    public async Task Save_document_without_mode_saves_the_working_copy()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        Assert.SkipUnless(await LevelIdAsync(client, "B L01") != 0, "Requires BIMproxy-Test-Building.rvt (level B L01).");
        await SaveWorkingCopyAsync(dev);

        JsonElement saved = await CallSuccessAsync(client, "save_document", new()
        {
            ["confirm"] = true,
            ["idempotencyKey"] = NewKey("save"),
        });
        saved.GetProperty("data").GetProperty("data").GetProperty("mode").GetString().Should().Be("save");
    }

    [Fact]
    public async Task An_ambiguous_parameter_name_lists_labels_and_internal_ids_and_element_id_parameters_accept_eq_ne_in()
    {
        await using McpClient client = await StartServerAsync();
        long level01 = await LevelIdAsync(client, "B L01");
        Assert.SkipUnless(level01 != 0, "Requires BIMproxy-Test-Building.rvt (level B L01).");
        long level00 = await LevelIdAsync(client, "B L00");

        // The ambiguous label is found through the parameters of a wall: a label shared by two built-in identifiers.
        JsonElement wallPage = await CallSuccessAsync(client, "query_elements", new() { ["categories"] = new[] { "OST_Walls" }, ["limit"] = 1 });
        long wall = wallPage.GetProperty("data").GetProperty("items")[0].GetProperty("element").GetProperty("id").GetInt64();
        JsonElement parameters = await CallSuccessAsync(client, "get_parameters", new() { ["id"] = wall, ["includeType"] = true, ["limit"] = 500 });
        var byLabel = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (JsonElement item in parameters.GetProperty("data").GetProperty("items").EnumerateArray())
        {
            JsonElement reference = item.GetProperty("parameter");
            if (!reference.TryGetProperty("builtIn", out JsonElement builtIn) || builtIn.ValueKind != JsonValueKind.String)
            {
                continue;
            }

            string label = TextOf(reference.GetProperty("name"));
            if (!byLabel.TryGetValue(label, out HashSet<string>? ids))
            {
                byLabel[label] = ids = new HashSet<string>(StringComparer.Ordinal);
            }

            _ = ids.Add(builtIn.GetString()!);
        }

        KeyValuePair<string, HashSet<string>> ambiguous = byLabel.FirstOrDefault(pair => pair.Value.Count >= 2);
        Assert.SkipWhen(ambiguous.Key is null, "No label of a wall is shared by two built-in parameters in this Revit language.");

        // 1. The ambiguous label: the error lists each candidate as "label (INTERNAL_ID)".
        CallToolResult refused = await CallRawAsync(client, "query_elements", new()
        {
            ["parameterFilters"] = new object[] { new Dictionary<string, object?> { ["parameter"] = ambiguous.Key, ["op"] = "hasValue" } },
        });
        refused.IsError.Should().BeTrue();
        using (JsonDocument document = JsonDocument.Parse(GetText(refused)))
        {
            JsonElement error = document.RootElement.GetProperty("error");
            error.GetProperty("code").GetString().Should().Be("ambiguous_name");
            string candidates = TextOf(error.GetProperty("details").GetProperty("candidates"));
            foreach (string id in ambiguous.Value)
            {
                candidates.Should().Contain("(" + id + ")");
            }
        }

        // 2. The retry with an internal id succeeds.
        string internalId = ambiguous.Value.Order(StringComparer.Ordinal).First();
        JsonElement retried = await CallSuccessAsync(client, "query_elements", new()
        {
            ["categories"] = new[] { "OST_Walls" },
            ["parameterFilters"] = new object[] { new Dictionary<string, object?> { ["parameter"] = internalId, ["op"] = "hasValue" } },
            ["limit"] = 1,
        });
        retried.GetProperty("data").GetProperty("totalCount").GetInt32().Should().BeGreaterThanOrEqualTo(0);

        // 3. An ElementId parameter (the base constraint of a wall) takes eq, ne and in; other operators list those accepted.
        static Dictionary<string, object?> Filter(string op, object? value) => new()
        {
            ["categories"] = new[] { "OST_Walls" },
            ["parameterFilters"] = new object[] { new Dictionary<string, object?> { ["parameter"] = "WALL_BASE_CONSTRAINT", ["op"] = op, ["value"] = value } },
            ["fields"] = Array.Empty<string>(),
            ["limit"] = 1,
        };

        int total = await CountAsync(client, "OST_Walls");
        int equal = await MatchCountAsync(client, Filter("eq", level01));
        int different = await MatchCountAsync(client, Filter("ne", level01));
        int inOne = await MatchCountAsync(client, Filter("in", new[] { level01 }));
        equal.Should().BeGreaterThan(0, "the test walls stand on B L01");
        inOne.Should().Be(equal);
        (equal + different).Should().Be(total);
        if (level00 != 0)
        {
            int inBoth = await MatchCountAsync(client, Filter("in", new[] { level01, level00 }));
            inBoth.Should().BeGreaterThanOrEqualTo(equal);
        }

        CallToolResult ordering = await CallRawAsync(client, "query_elements", Filter("lt", level01));
        ordering.IsError.Should().BeTrue();
        string refusal = GetText(ordering);
        refusal.Should().Contain("'eq'");
        refusal.Should().Contain("'in'");
    }

    private static Dictionary<string, object?> Mirror(long[] ids, double axisX) => new()
    {
        ["ids"] = ids,
        ["operation"] = "mirror",
        ["axis"] = new[] { new[] { axisX, 0.0 }, new[] { axisX, 10.0 } },
        ["keepOriginal"] = true,
    };

    private static Dictionary<string, object?> Orient(long view, double distance, bool unlock)
    {
        var arguments = new Dictionary<string, object?>
        {
            ["viewIds"] = new[] { view },
            ["orientation"] = new Dictionary<string, object?>
            {
                ["eye"] = new[] { distance, -distance, distance },
                ["target"] = new[] { 0.0, 0.0, 0.0 },
            },
        };
        if (unlock)
        {
            arguments["unlockOrientation"] = true;
        }

        return arguments;
    }

    private static async Task<long> LevelIdAsync(McpClient client, string name)
    {
        JsonElement levels = await CallSuccessAsync(client, "list_levels", new());
        JsonElement match = levels.GetProperty("data").GetProperty("items").EnumerateArray().FirstOrDefault(l => l.GetProperty("name").GetString() == name);
        return match.ValueKind == JsonValueKind.Object ? match.GetProperty("element").GetProperty("id").GetInt64() : 0;
    }

    private static async Task<long> FirstTypeAsync(McpClient client, string category)
    {
        JsonElement types = await CallSuccessAsync(client, "list_types", new() { ["category"] = category });
        JsonElement items = types.GetProperty("data").GetProperty("items");
        return items.GetArrayLength() == 0 ? 0 : items[0].GetProperty("element").GetProperty("id").GetInt64();
    }

    // The total is absent when an in-memory filter makes it costly: then the items of every page are counted.
    private static async Task<int> MatchCountAsync(McpClient client, Dictionary<string, object?> arguments)
    {
        arguments["limit"] = 500;
        int count = 0;
        while (true)
        {
            JsonElement page = (await CallSuccessAsync(client, "query_elements", arguments)).GetProperty("data");
            if (page.TryGetProperty("totalCount", out JsonElement total) && total.ValueKind == JsonValueKind.Number)
            {
                return total.GetInt32();
            }

            count += page.GetProperty("items").GetArrayLength();
            if (!page.TryGetProperty("nextCursor", out JsonElement next) || next.ValueKind != JsonValueKind.String)
            {
                return count;
            }

            arguments["cursor"] = next.GetString();
        }
    }

    private static async Task<int> CountAsync(McpClient client, string category)
    {
        JsonElement result = await CallSuccessAsync(client, "query_elements", new() { ["categories"] = new[] { category }, ["fields"] = Array.Empty<string>(), ["limit"] = 1 });
        return result.GetProperty("data").GetProperty("totalCount").GetInt32();
    }

    // Wall kinds come from WallType.Kind, never from a refused call (which would count toward the circuit breaker).
    private static async Task<long> WallTypeOfKindAsync(ClientSession dev, string kind)
    {
        JsonElement result = await dev.Connection.SendRequestAsync(
            MutateLevelMethod,
            Parse("{\"action\":\"wallTypeOfKind\",\"name\":\"" + kind + "\"}"),
            TestContext.Current.CancellationToken);
        return result.GetProperty("id").GetInt64();
    }

    private static async Task SaveWorkingCopyAsync(ClientSession dev) =>
        _ = await dev.Connection.SendRequestAsync(MutateLevelMethod, Parse("{\"action\":\"save\"}"), TestContext.Current.CancellationToken);

    private static async Task<CallToolResult> CallRawAsync(McpClient client, string tool, Dictionary<string, object?> arguments)
    {
        if (!arguments.ContainsKey("idempotencyKey") && tool is "modify_elements" or "set_view_properties")
        {
            arguments["idempotencyKey"] = NewKey(tool);
        }

        return await client.CallToolRoutedAsync(tool, arguments, cancellationToken: TestContext.Current.CancellationToken);
    }

    private static async Task<JsonElement> CallSuccessAsync(McpClient client, string tool, Dictionary<string, object?> arguments)
    {
        CallToolResult result = await client.CallToolRoutedAsync(tool, arguments, cancellationToken: TestContext.Current.CancellationToken);
        string text = GetText(result);
        result.IsError.Should().NotBe(true, tool + ": " + text);
        return Parse(text);
    }

    private static async Task<JsonElement> WriteAsync(McpClient client, List<string> undoCallIds, string tool, Dictionary<string, object?> arguments)
    {
        arguments["idempotencyKey"] = NewKey(tool);
        JsonElement result = await CallSuccessAsync(client, tool, arguments);
        undoCallIds.Add(result.GetProperty("data").GetProperty("undo").GetProperty("callId").GetString()!);
        return result;
    }

    private static async Task UndoAsync(McpClient client, List<string> undoCallIds)
    {
        string callId = undoCallIds[^1];
        _ = await CallSuccessAsync(client, "undo_action", new() { ["callId"] = callId, ["idempotencyKey"] = NewKey("undo") });
        undoCallIds.RemoveAt(undoCallIds.Count - 1);
    }

    // A model text is a plain string, or an object holding the text.
    private static string TextOf(JsonElement value) =>
        value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText();

    private static string NewKey(string prefix) => "test-" + prefix + "-" + Guid.NewGuid().ToString("N");

    // The server escapes the apostrophe as ' in its JSON.
    private static string GetText(CallToolResult result) =>
        result.Content.OfType<TextContentBlock>().Single().Text.Replace("\\u0027", "'", StringComparison.Ordinal);

    private static JsonElement Parse(string json)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }
}
