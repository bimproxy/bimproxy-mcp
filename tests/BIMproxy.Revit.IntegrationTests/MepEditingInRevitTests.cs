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
/// Revit 2027 integration tests for <c>modify_mep</c> and <c>manage_electrical</c>: a break with and without a union, insulation,
/// routing rules, HVAC zones, circuits, panel schedules and wires, and the clean refusal without a fabrication configuration. Runs on
/// the MEP model (<c>-Model BIMproxy-Test-MEP.rvt</c>), where every part runs on the generated spaces, panel and fixtures, or on another
/// model, where a part whose types are missing is skipped with its reason and the test only when every part is. Every write is undone.
/// </summary>
public sealed class MepEditingInRevitTests
{
    private const double Far = 600;

    [Fact]
    public async Task Breaks_insulation_routing_zones_and_circuits_are_undone_exactly()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();

        JsonElement levels = await CallAsync(client, "list_levels", new());
        JsonElement firstLevel = levels.GetProperty("data").GetProperty("items").EnumerateArray().FirstOrDefault();
        Assert.SkipUnless(firstLevel.ValueKind == JsonValueKind.Object, "Requires a model with a level.");
        long levelId = firstLevel.GetProperty("element").GetProperty("id").GetInt64();

        JsonElement systems = (await ReadAsync(client, "list_mep_systems", new())).GetProperty("data");
        JsonElement[] systemTypes = systems.GetProperty("systemTypes").EnumerateArray().ToArray();
        JsonElement[] curveTypes = systems.GetProperty("curveTypes").EnumerateArray().ToArray();
        long? pipeType = TypeId(curveTypes, "pipe");
        long? pipeSystem = TypeId(systemTypes, "piping_system");
        bool mepModel = firstLevel.GetProperty("name").GetString() == "M L00";

        await SaveAsync(dev);
        var undo = new List<string>();
        var skipped = new List<string>();
        int done = 0;
        int pipesStart = await CountAsync(client, "OST_PipeCurves");
        int fittingsStart = await CountAsync(client, "OST_PipeFitting");
        try
        {
            if (pipeType is null || pipeSystem is null)
            {
                skipped.Add("break, insulation, routing: the model has no pipe type or piping system type");
            }
            else
            {
                // 1. A pipe run with an elbow, broken in its first pipe: the far end stays on the elbow after the undo.
                JsonElement run = await WriteAsync(client, undo, "create_mep_curve", new()
                {
                    ["kind"] = "pipe",
                    ["points"] = new[] { new[] { Far, Far, 1.0 }, new[] { Far + 10, Far, 1.0 }, new[] { Far + 10, Far + 5, 1.0 } },
                    ["levelId"] = levelId,
                    ["typeId"] = pipeType,
                    ["systemTypeId"] = pipeSystem,
                    ["diameter"] = 0.05,
                    ["fittings"] = true,
                });
                long[] pipes = run.GetProperty("data").GetProperty("data").GetProperty("curves").EnumerateArray().Select(c => c.GetProperty("id").GetInt64()).ToArray();
                JsonElement before = await NetworkAsync(client, pipes[1]);
                int edges = before.GetProperty("edgeCount").GetInt32();
                double length = before.GetProperty("totalLengthM").GetDouble();

                CallToolResult offCurve = await client.CallToolRoutedAsync(
                    "run_write_tool",
                    Gateway("modify_mep", new() { ["operation"] = "break", ["elementIds"] = new[] { pipes[0] }, ["point"] = new[] { Far + 5, Far + 3, 1.0 }, ["idempotencyKey"] = NewKey("off") }),
                    cancellationToken: Ct);
                offCurve.IsError.Should().BeTrue("a point 3 m from the pipe is refused");
                Text(offCurve).Should().Contain("from the curve");

                var breakArgs = new Dictionary<string, object?> { ["operation"] = "break", ["elementIds"] = new[] { pipes[0] }, ["point"] = new[] { Far + 4, Far, 1.0 } };
                JsonElement dry = await CallAsync(client, "run_write_tool", Gateway("modify_mep", new(breakArgs) { ["dryRun"] = true, ["idempotencyKey"] = NewKey("dry") }));
                dry.GetProperty("data").GetProperty("dryRun").GetBoolean().Should().BeTrue();
                (await CountAsync(client, "OST_PipeCurves")).Should().Be(pipesStart + 2);

                JsonElement broken = await WriteAsync(client, undo, "modify_mep", breakArgs);
                broken.GetProperty("data").GetProperty("data").GetProperty("created").GetArrayLength().Should().Be(1);
                broken.GetProperty("data").GetProperty("undo").GetProperty("available").GetBoolean().Should().BeTrue();
                (await CountAsync(client, "OST_PipeCurves")).Should().Be(pipesStart + 3);
                await UndoAsync(client, undo);
                (await CountAsync(client, "OST_PipeCurves")).Should().Be(pipesStart + 2);
                JsonElement after = await NetworkAsync(client, pipes[1]);
                after.GetProperty("edgeCount").GetInt32().Should().Be(edges, "the first pipe is on the elbow again");
                after.GetProperty("totalLengthM").GetDouble().Should().BeApproximately(length, 0.001);

                // 1b. With a union, when the routing preferences have one.
                CallToolResult withUnion = await client.CallToolRoutedAsync(
                    "run_write_tool",
                    Gateway("modify_mep", new(breakArgs) { ["union"] = true, ["idempotencyKey"] = NewKey("union") }),
                    cancellationToken: Ct);
                if (withUnion.IsError != true)
                {
                    undo.Add(UndoId(Parse(Text(withUnion))));
                    (await CountAsync(client, "OST_PipeFitting")).Should().Be(fittingsStart + 2);
                    await UndoAsync(client, undo);
                    (await CountAsync(client, "OST_PipeFitting")).Should().Be(fittingsStart + 1);
                }
                else
                {
                    Text(withUnion).Should().Contain("union");
                }

                done++;

                // 2. Insulation on the second pipe: add, change the thickness, undo; remove, undo: the same type and thickness are back.
                if (TypeId(curveTypes, "pipe_insulation") is { } insulationType)
                {
                    JsonElement added = await WriteAsync(client, undo, "modify_mep", new() { ["operation"] = "add_insulation", ["elementIds"] = new[] { pipes[1] }, ["typeId"] = insulationType, ["thickness"] = 0.025 });
                    added.GetProperty("data").GetProperty("data").GetProperty("created").GetArrayLength().Should().Be(1);
                    CallToolResult twice = await client.CallToolRoutedAsync(
                        "run_write_tool",
                        Gateway("modify_mep", new() { ["operation"] = "add_insulation", ["elementIds"] = new[] { pipes[1] }, ["thickness"] = 0.025, ["idempotencyKey"] = NewKey("twice") }),
                        cancellationToken: Ct);
                    Text(twice).Should().Contain("already has");
                    JsonElement thicker = await WriteAsync(client, undo, "modify_mep", new() { ["operation"] = "set_insulation", ["elementIds"] = new[] { pipes[1] }, ["thickness"] = 0.04 });
                    thicker.GetProperty("data").GetProperty("data").GetProperty("modified").GetArrayLength().Should().Be(1);
                    await UndoAsync(client, undo);
                    long first = added.GetProperty("data").GetProperty("data").GetProperty("created")[0].GetProperty("id").GetInt64();
                    (long Type, string Thickness) original = await LayerAsync(client, first);
                    int insulations = await CountAsync(client, "OST_PipeInsulations");
                    JsonElement removed = await WriteAsync(client, undo, "modify_mep", new() { ["operation"] = "remove_insulation", ["elementIds"] = new[] { pipes[1] } });
                    removed.GetProperty("data").GetProperty("undo").GetProperty("available").GetBoolean().Should().BeTrue("the removed insulation is made again on undo");
                    (await CountAsync(client, "OST_PipeInsulations")).Should().Be(insulations - 1);
                    await UndoAsync(client, undo);
                    (await CountAsync(client, "OST_PipeInsulations")).Should().Be(insulations);
                    JsonElement preview = await CallAsync(client, "run_write_tool", Gateway("modify_mep", new() { ["operation"] = "remove_insulation", ["elementIds"] = new[] { pipes[1] }, ["dryRun"] = true, ["idempotencyKey"] = NewKey("preview") }));
                    long again = preview.GetProperty("data").GetProperty("data").GetProperty("deleted")[0].GetInt64();
                    (await LayerAsync(client, again)).Should().Be(original);
                    await UndoAsync(client, undo);
                    (await CountAsync(client, "OST_PipeInsulations")).Should().Be(insulations - 1, "undoing the addition removes the insulation made again");
                    done++;
                }
                else
                {
                    skipped.Add("insulation: the model has no pipe insulation type");
                }

                // 3. Routing rules of the pipe type: a copy of the first elbow rule is added in front, then the first rule is removed.
                JsonElement[] rules = await RulesAsync(client, pipeType.Value);
                JsonElement elbow = rules.FirstOrDefault(r => r.GetProperty("group").GetString() == "elbows" && r.GetProperty("part").ValueKind == JsonValueKind.Object);
                if (elbow.ValueKind == JsonValueKind.Object)
                {
                    int elbows = rules.Count(r => r.GetProperty("group").GetString() == "elbows");
                    long part = elbow.GetProperty("part").GetProperty("id").GetInt64();
                    JsonElement addedRule = await WriteAsync(client, undo, "modify_mep", new() { ["operation"] = "add_routing_rule", ["typeId"] = pipeType, ["group"] = "elbows", ["partId"] = part, ["index"] = 0 });
                    addedRule.GetProperty("data").GetProperty("data").GetProperty("ruleCount").GetInt32().Should().Be(elbows + 1);
                    await UndoAsync(client, undo);
                    (await RulesAsync(client, pipeType.Value)).Count(r => r.GetProperty("group").GetString() == "elbows").Should().Be(elbows);

                    JsonElement removedRule = await WriteAsync(client, undo, "modify_mep", new() { ["operation"] = "remove_routing_rule", ["typeId"] = pipeType, ["group"] = "elbows", ["index"] = 0 });
                    removedRule.GetProperty("data").GetProperty("data").GetProperty("ruleCount").GetInt32().Should().Be(elbows - 1);
                    await UndoAsync(client, undo);
                    JsonElement[] restored = await RulesAsync(client, pipeType.Value);
                    restored.First(r => r.GetProperty("group").GetString() == "elbows").GetProperty("part").GetProperty("id").GetInt64()
                        .Should().Be(rules.First(r => r.GetProperty("group").GetString() == "elbows").GetProperty("part").GetProperty("id").GetInt64());
                    done++;
                }
                else
                {
                    skipped.Add("routing: the pipe type has no elbow rule");
                }

                // 4. Without a fabrication configuration the conversion is refused cleanly.
                if (systems.GetProperty("fabricationServices").GetArrayLength() == 0)
                {
                    CallToolResult convert = await client.CallToolRoutedAsync(
                        "run_write_tool",
                        Gateway("modify_mep", new() { ["operation"] = "convert_to_fabrication", ["elementIds"] = new[] { pipes[0] }, ["serviceId"] = 1, ["idempotencyKey"] = NewKey("fab") }),
                        cancellationToken: Ct);
                    Text(convert).Should().Contain("fabrication configuration");
                }

                await UndoAsync(client, undo);
            }

            // 5. Zones from the spaces of the level: those of the MEP model, or spaces placed in the closed areas of another model.
            long[] spaceIds = [.. (await ReadAsync(client, "list_spaces", new() { ["levelId"] = levelId })).GetProperty("data").GetProperty("items").EnumerateArray()
                .Select(s => s.GetProperty("element").GetProperty("id").GetInt64())];
            if (mepModel)
            {
                spaceIds.Length.Should().BeGreaterThanOrEqualTo(2, "the MEP model has a space in each of its three bays");
            }
            else if (spaceIds.Length < 2)
            {
                CallToolResult spaces = await client.CallToolRoutedAsync(
                    "run_write_tool",
                    Gateway("manage_spaces", new() { ["operation"] = "create", ["levelId"] = levelId, ["allClosedAreas"] = true, ["idempotencyKey"] = NewKey("spaces") }),
                    cancellationToken: Ct);
                if (spaces.IsError != true)
                {
                    JsonElement created = Parse(Text(spaces));
                    undo.Add(UndoId(created));
                    spaceIds = [.. created.GetProperty("data").GetProperty("data").GetProperty("spaces").EnumerateArray().Select(s => s.GetProperty("element").GetProperty("id").GetInt64())];
                }
            }

            if (spaceIds.Length < 2)
            {
                skipped.Add("zones: fewer than two spaces could be placed on the level");
            }
            else
            {
                CallToolResult zone = await client.CallToolRoutedAsync(
                    "run_write_tool",
                    Gateway("modify_mep", new() { ["operation"] = "create_zone", ["elementIds"] = new[] { spaceIds[0] }, ["name"] = "Test zone", ["idempotencyKey"] = NewKey("zone") }),
                    cancellationToken: Ct);
                if (zone.IsError == true && !mepModel)
                {
                    Text(zone).Should().Contain("zone type");
                    skipped.Add("zones: the model has no space-based zone type");
                }
                else
                {
                    zone.IsError.Should().NotBe(true, Text(zone));
                    JsonElement zoneResult = Parse(Text(zone));
                    undo.Add(UndoId(zoneResult));
                    long zoneId = zoneResult.GetProperty("data").GetProperty("data").GetProperty("created")[0].GetProperty("id").GetInt64();
                    JsonElement addedSpace = await WriteAsync(client, undo, "modify_mep", new() { ["operation"] = "add_spaces", ["zoneId"] = zoneId, ["elementIds"] = new[] { spaceIds[1] } });
                    addedSpace.GetProperty("data").GetProperty("undo").GetProperty("available").GetBoolean().Should().BeTrue();
                    CallToolResult again = await client.CallToolRoutedAsync(
                        "run_write_tool",
                        Gateway("modify_mep", new() { ["operation"] = "add_spaces", ["zoneId"] = zoneId, ["elementIds"] = new[] { spaceIds[1] }, ["idempotencyKey"] = NewKey("again") }),
                        cancellationToken: Ct);
                    Text(again).Should().Contain("already in the zone");
                    _ = await WriteAsync(client, undo, "modify_mep", new() { ["operation"] = "remove_spaces", ["zoneId"] = zoneId, ["elementIds"] = new[] { spaceIds[1] } });
                    await UndoAsync(client, undo);
                    await UndoAsync(client, undo);
                    await UndoAsync(client, undo);
                    done++;
                }
            }

            // 6. A circuit from a fixture to a panel, its panel schedule, slots and a wire: the panel and fixtures of the MEP model, or
            // instances placed in another model when it has level-based types.
            (long FixtureId, long PanelId)? electrical = mepModel ? await ModelElectricalAsync(client) : await PlaceElectricalAsync(client, undo, levelId, skipped);
            if (electrical is { } pair)
            {
                (long fixtureId, long panelId) = pair;
                CallToolResult circuit = await client.CallToolRoutedAsync(
                    "run_write_tool",
                    Gateway("manage_electrical", new() { ["operation"] = "create_circuit", ["elementIds"] = new[] { fixtureId }, ["idempotencyKey"] = NewKey("circuit") }),
                    cancellationToken: Ct);
                if (circuit.IsError == true && !mepModel)
                {
                    skipped.Add("circuits: " + Text(circuit));
                }
                else
                {
                    circuit.IsError.Should().NotBe(true, Text(circuit));
                    JsonElement circuitResult = Parse(Text(circuit));
                    undo.Add(UndoId(circuitResult));
                    long circuitId = circuitResult.GetProperty("data").GetProperty("data").GetProperty("element").GetProperty("id").GetInt64();
                    CallToolResult selected = await client.CallToolRoutedAsync(
                        "run_write_tool",
                        Gateway("manage_electrical", new() { ["operation"] = "select_panel", ["circuitId"] = circuitId, ["panelId"] = panelId, ["idempotencyKey"] = NewKey("panel") }),
                        cancellationToken: Ct);
                    if (selected.IsError == true && Text(selected).Contains("do not match", StringComparison.Ordinal))
                    {
                        // The generated panel takes no distribution system yet: the rest of the circuit is not verifiable here.
                        skipped.Add("panel, schedule, slots and wires: " + Text(selected));
                        done++;
                        goto Cleanup;
                    }

                    selected.IsError.Should().NotBe(true, Text(selected));
                    JsonElement connected = Parse(Text(selected));
                    undo.Add(UndoId(connected));
                    connected.GetProperty("data").GetProperty("undo").GetProperty("available").GetBoolean().Should().BeTrue("a first panel is disconnected exactly");
                    int slot = connected.GetProperty("data").GetProperty("data").GetProperty("slot").GetInt32();
                    JsonElement schedule = await WriteAsync(client, undo, "manage_electrical", new() { ["operation"] = "create_panel_schedule", ["panelId"] = panelId });
                    schedule.GetProperty("data").GetProperty("data").GetProperty("element").GetProperty("id").GetInt64().Should().BePositive();
                    _ = await WriteAsync(client, undo, "manage_electrical", new() { ["operation"] = "lock_slot", ["panelId"] = panelId, ["slot"] = slot, ["locked"] = true });
                    await UndoAsync(client, undo);

                    // A spare in the first free slot after the circuit, then removed by undo.
                    CallToolResult spare = await client.CallToolRoutedAsync(
                        "run_write_tool",
                        Gateway("manage_electrical", new() { ["operation"] = "add_spare", ["panelId"] = panelId, ["slot"] = slot + 2, ["idempotencyKey"] = NewKey("spare") }),
                        cancellationToken: Ct);
                    if (spare.IsError != true)
                    {
                        undo.Add(UndoId(Parse(Text(spare))));
                        await UndoAsync(client, undo);
                    }
                    else
                    {
                        Text(spare).Should().Contain("slot");
                    }

                    JsonElement plan = (await CallAsync(client, "list_views", new() { ["viewType"] = "FloorPlan" })).GetProperty("data").GetProperty("items").EnumerateArray()
                        .FirstOrDefault(v => v.GetProperty("level").ValueKind == JsonValueKind.Object && v.GetProperty("level").GetProperty("id").GetInt64() == levelId);
                    long? wireType = TypeId(curveTypes, "wire");
                    if (mepModel)
                    {
                        wireType.Should().NotBeNull("the systems template has wire types");
                        plan.ValueKind.Should().Be(JsonValueKind.Object, "the MEP model has a floor plan of its level");
                    }

                    if (wireType is not null && plan.ValueKind == JsonValueKind.Object)
                    {
                        JsonElement wire = await WriteAsync(client, undo, "manage_electrical", new()
                        {
                            ["operation"] = "create_wire",
                            ["viewId"] = plan.GetProperty("element").GetProperty("id").GetInt64(),
                            ["typeId"] = wireType,
                            ["startId"] = fixtureId,
                            ["endId"] = panelId,
                        });
                        wire.GetProperty("data").GetProperty("data").GetProperty("elements").GetArrayLength().Should().Be(2);
                        await UndoAsync(client, undo);
                    }
                    else
                    {
                        skipped.Add("wires: no wire type or no floor plan of the level");
                    }

                    done++;
                }
            }

        Cleanup:;
        }
        finally
        {
            for (int i = undo.Count - 1; i >= 0; i--)
            {
                _ = await client.CallToolRoutedAsync("undo_action", new Dictionary<string, object?> { ["callId"] = undo[i], ["idempotencyKey"] = NewKey("cleanup") }, cancellationToken: Ct);
            }

            await SaveAsync(dev);
        }

        (await CountAsync(client, "OST_PipeCurves")).Should().Be(pipesStart);
        (await CountAsync(client, "OST_PipeFitting")).Should().Be(fittingsStart);
        // A part that could not run is reported as a skip, never hidden in a pass.
        Assert.SkipWhen(skipped.Count > 0, (done == 0 ? "Nothing could run: " : "Not verified: ") + string.Join("; ", skipped));
    }

    private static System.Threading.CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string NewKey(string step) => "test-" + step + "-" + Guid.NewGuid().ToString("N");

    private static JsonElement Parse(string json)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    private static string UndoId(JsonElement write) => write.GetProperty("data").GetProperty("undo").GetProperty("callId").GetString()!;

    private static long? TypeId(JsonElement[] types, string kind)
    {
        JsonElement match = types.FirstOrDefault(t => t.GetProperty("kind").GetString() == kind);
        return match.ValueKind == JsonValueKind.Object ? match.GetProperty("type").GetProperty("id").GetInt64() : null;
    }

    private static async Task<(long FixtureId, long PanelId)?> ModelElectricalAsync(McpClient client)
    {
        long[] panels = await IdsAsync(client, "OST_ElectricalEquipment");
        long[] fixtures = [.. await IdsAsync(client, "OST_LightingFixtures"), .. await IdsAsync(client, "OST_ElectricalFixtures")];
        panels.Should().NotBeEmpty("the MEP model has an electrical panel");
        fixtures.Should().NotBeEmpty("the MEP model has lighting or electrical fixtures");
        return (fixtures[0], panels[0]);
    }

    private static async Task<(long FixtureId, long PanelId)?> PlaceElectricalAsync(McpClient client, List<string> undo, long levelId, List<string> skipped)
    {
        long fixtureType = await FirstTypeAsync(client, "OST_ElectricalFixtures");
        long panelType = await FirstTypeAsync(client, "OST_ElectricalEquipment");
        if (fixtureType == 0 || panelType == 0)
        {
            skipped.Add("circuits: the model has no electrical fixture or equipment type");
            return null;
        }

        CallToolResult fixture = await PlaceAsync(client, fixtureType, levelId, [Far, Far + 20, 1.0]);
        CallToolResult panel = await PlaceAsync(client, panelType, levelId, [Far + 4, Far + 20, 1.0]);
        foreach (CallToolResult placed in new[] { fixture, panel }.Where(p => p.IsError != true))
        {
            undo.Add(UndoId(Parse(Text(placed))));
        }

        if (fixture.IsError == true || panel.IsError == true)
        {
            skipped.Add("circuits: the electrical families need a host");
            return null;
        }

        return (
            Parse(Text(fixture)).GetProperty("data").GetProperty("data").GetProperty("element").GetProperty("id").GetInt64(),
            Parse(Text(panel)).GetProperty("data").GetProperty("data").GetProperty("element").GetProperty("id").GetInt64());
    }

    private static async Task<long[]> IdsAsync(McpClient client, string category) =>
        [.. (await CallAsync(client, "query_elements", new() { ["categories"] = new[] { category }, ["limit"] = 10 })).GetProperty("data").GetProperty("items").EnumerateArray()
            .Select(i => i.GetProperty("element").GetProperty("id").GetInt64())];

    private static async Task<(long Type, string Thickness)> LayerAsync(McpClient client, long id)
    {
        JsonElement element = await CallAsync(client, "get_element", new() { ["ids"] = new[] { id } });
        JsonElement thickness = await CallAsync(client, "get_parameters", new() { ["id"] = id, ["parameters"] = new[] { "RBS_INSULATION_THICKNESS_FOR_PIPE" } });
        return (
            element.GetProperty("data").GetProperty("elements")[0].GetProperty("typeId").GetInt64(),
            thickness.GetProperty("data").GetProperty("items")[0].GetProperty("value").GetRawText());
    }

    private static async Task<JsonElement> NetworkAsync(McpClient client, long elementId) =>
        (await ReadAsync(client, "analyze_mep_network", new() { ["elementId"] = elementId })).GetProperty("data");

    private static async Task<JsonElement[]> RulesAsync(McpClient client, long typeId) =>
        [.. (await ReadAsync(client, "list_mep_systems", new() { ["routingTypeId"] = typeId })).GetProperty("data").GetProperty("routingRules").EnumerateArray()];

    private static async Task<CallToolResult> PlaceAsync(McpClient client, long typeId, long levelId, double[] point) =>
        await client.CallToolRoutedAsync(
            "run_write_tool",
            Gateway("place_mep_family", new() { ["typeId"] = typeId, ["levelId"] = levelId, ["point"] = point, ["idempotencyKey"] = NewKey("place") }),
            cancellationToken: Ct);

    private static async Task<JsonElement> WriteAsync(McpClient client, List<string> undo, string tool, Dictionary<string, object?> arguments)
    {
        JsonElement result = await CallAsync(client, "run_write_tool", Gateway(tool, new(arguments) { ["idempotencyKey"] = NewKey(tool) }));
        undo.Add(UndoId(result));
        return result;
    }

    private static async Task UndoAsync(McpClient client, List<string> undo)
    {
        _ = await CallAsync(client, "undo_action", new() { ["callId"] = undo[^1], ["idempotencyKey"] = NewKey("undo") });
        undo.RemoveAt(undo.Count - 1);
    }

    private static Task<JsonElement> ReadAsync(McpClient client, string tool, Dictionary<string, object?> arguments) =>
        CallAsync(client, "run_tool", Gateway(tool, arguments));

    private static async Task<long> FirstTypeAsync(McpClient client, string category)
    {
        JsonElement types = await CallAsync(client, "list_types", new() { ["category"] = category, ["limit"] = 1 });
        JsonElement items = types.GetProperty("data").GetProperty("items");
        return items.GetArrayLength() == 0 ? 0 : items[0].GetProperty("element").GetProperty("id").GetInt64();
    }

    private static async Task<int> CountAsync(McpClient client, string category)
    {
        JsonElement result = await CallAsync(client, "query_elements", new() { ["categories"] = new[] { category }, ["limit"] = 1 });
        return result.GetProperty("data").GetProperty("totalCount").GetInt32();
    }

    private static async Task<JsonElement> CallAsync(McpClient client, string tool, Dictionary<string, object?> arguments)
    {
        CallToolResult result = await client.CallToolRoutedAsync(tool, arguments, cancellationToken: Ct);
        string text = Text(result);
        result.IsError.Should().NotBe(true, tool + ": " + text);
        return Parse(text);
    }

    private static async Task SaveAsync(ClientSession dev) =>
        _ = await dev.Connection.SendRequestAsync(MutateLevelMethod, Json("{\"action\":\"save\"}"), Ct);
}
