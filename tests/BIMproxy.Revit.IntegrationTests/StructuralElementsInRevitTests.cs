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
/// Revit 2027 integration tests for the (<c>create_foundation</c>, <c>create_rebar</c>, <c>list_rebar</c>, <c>structural_loads</c>,
/// <c>analyze_structural_connections</c>, <c>create_direct_shape</c>) on <c>BIMproxy-Test-Building.rvt</c>, through the optional tools
/// gateway. Every call is undone, so the model ends as it started. A part whose prerequisite is missing in the model is skipped with its
/// reason; the test is skipped only when every part is.
/// </summary>
public sealed class StructuralElementsInRevitTests
{
    [Fact]
    public async Task Building_model_runs_foundations_loads_connections_rebar_and_direct_shapes_then_undoes()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession devSession = await ConnectDevAsync();

        JsonElement levels = await CallSuccessAsync(client, "list_levels", new Dictionary<string, object?>());
        JsonElement[] levelItems = levels.GetProperty("data").GetProperty("items").EnumerateArray().ToArray();
        Assert.SkipUnless(
            levelItems.Select(l => l.GetProperty("name").GetString()).SequenceEqual(["B L00", "B L01", "B Roof"]),
            "Requires BIMproxy-Test-Building.rvt (levels B L00, B L01, B Roof).");
        long baseLevel = levelItems[0].GetProperty("element").GetProperty("id").GetInt64();
        long topLevel = levelItems[1].GetProperty("element").GetProperty("id").GetInt64();
        long columnType = await FirstTypeAsync(client, "OST_StructuralColumns");
        long framingType = await FirstTypeAsync(client, "OST_StructuralFraming");
        long footingType = 0;

        int foundationsBefore = await CountAsync(client, "OST_StructuralFoundation");
        int columnsBefore = await CountAsync(client, "OST_StructuralColumns");
        int framingBefore = await CountAsync(client, "OST_StructuralFraming");
        await SaveWorkingCopyAsync(devSession);
        var undoCallIds = new List<string>();
        var confirmedUndos = new HashSet<string>();
        var skipped = new List<string>();
        int done = 0;

        try
        {
            // 0. The families the model lacks come from the Revit libraries; the bar type is made by the dev hook (no tool creates one).
            columnType = await FamilyInputs.FromLibraryAsync(client, devSession, undoCallIds, confirmedUndos, skipped, "concrete column", "Poteau béton - Rectangulaire", "Concrete-Rectangular-Column", "Concrete-Rectangular Column") ?? columnType;
            footingType = await FamilyInputs.FromLibraryAsync(client, devSession, undoCallIds, confirmedUndos, skipped, "isolated footing", "Base rectangulaire", "Footing-Rectangular", "Footing - Rectangular") ?? 0;
            long barType = (await devSession.Connection.SendRequestAsync(MutateLevelMethod, Parse("{\"action\":\"rebarBarType\"}"), TestContext.Current.CancellationToken)).GetProperty("id").GetInt64();

            // 1. A test column, the connection analysis lists it without foundation, an isolated footing is placed under it.
            long columnId = 0;
            if (columnType == 0)
            {
                skipped.Add("columns: the model has no structural column type");
            }
            else
            {
                JsonElement column = await WriteAsync(client, undoCallIds, "create_column", new()
                {
                    ["points"] = new[] { new[] { 60.0, 60.0 } },
                    ["baseLevelId"] = baseLevel,
                    ["topLevelId"] = topLevel,
                    ["typeId"] = columnType,
                });
                columnId = column.GetProperty("data").GetProperty("data").GetProperty("columns")[0].GetProperty("element").GetProperty("id").GetInt64();

                JsonElement analysis = await CallSuccessAsync(client, "run_tool", Gateway("analyze_structural_connections", new()
                {
                    ["levelId"] = baseLevel,
                    ["kinds"] = new[] { "column" },
                    ["onlyIssues"] = true,
                }));
                JsonElement listed = analysis.GetProperty("data").GetProperty("items").EnumerateArray()
                    .Single(i => i.GetProperty("element").GetProperty("id").GetInt64() == columnId);
                listed.GetProperty("issues").EnumerateArray().Select(i => i.GetString()).Should().Contain("no_foundation");
                done++;

                // list_types also returns continuous footing types (not isolated): the tool picks the first isolated footing family itself.
                Dictionary<string, object?> Footing() => footingType == 0
                    ? new() { ["kind"] = "isolated", ["columnIds"] = new[] { columnId } }
                    : new() { ["kind"] = "isolated", ["columnIds"] = new[] { columnId }, ["typeId"] = footingType };

                CallToolResult dryResult = await client.CallToolRoutedAsync(
                    "run_write_tool",
                    Gateway("create_foundation", new(Footing())
                    {
                        ["dryRun"] = true,
                        ["idempotencyKey"] = NewKey("dry-footing"),
                    }),
                    cancellationToken: TestContext.Current.CancellationToken);
                if (dryResult.IsError == true)
                {
                    footingType.Should().Be(0, "the footing family was loaded, so its dry run must pass: " + Text(dryResult));
                    skipped.Add("isolated foundation: the model has no isolated footing family");
                }
                else
                {
                    JsonElement dry = Parse(Text(dryResult));
                    dry.GetProperty("data").GetProperty("dryRun").GetBoolean().Should().BeTrue();
                    (await CountAsync(client, "OST_StructuralFoundation")).Should().Be(foundationsBefore, "a dry run changes nothing");

                    JsonElement footing = await WriteAsync(client, undoCallIds, "create_foundation", Footing());
                    footing.GetProperty("data").GetProperty("data").GetProperty("foundations").GetArrayLength().Should().Be(1);
                    (await CountAsync(client, "OST_StructuralFoundation")).Should().Be(foundationsBefore + 1);

                    // A second footing under the same column is skipped with a warning, nothing is created.
                    CallToolResult again = await client.CallToolRoutedAsync(
                        "run_write_tool",
                        Gateway("create_foundation", new(Footing())
                        {
                            ["idempotencyKey"] = NewKey("footing-again"),
                        }),
                        cancellationToken: TestContext.Current.CancellationToken);
                    string againText = Text(again);
                    againText.Should().Contain("foundation_exists");
                    // A refused second footing has no undo; one that went through is undone with the rest.
                    if (again.IsError != true && Parse(againText).GetProperty("data").TryGetProperty("undo", out JsonElement againUndo)
                        && againUndo.TryGetProperty("callId", out JsonElement againId))
                    {
                        undoCallIds.Add(againId.GetString()!);
                    }

                    (await CountAsync(client, "OST_StructuralFoundation")).Should().Be(foundationsBefore + 1);
                    done++;
                }
            }

            // 2. A free wall with a continuous footing.
            long wallType = await FirstTypeAsync(client, "OST_Walls");
            if (wallType == 0)
            {
                skipped.Add("wall foundation: the model has no wall type");
            }
            else
            {
                JsonElement wall = await CallSuccessAsync(client, "create_wall", new Dictionary<string, object?>
                {
                    ["points"] = new[] { new[] { 70.0, 70.0 }, new[] { 76.0, 70.0 } },
                    ["typeId"] = wallType,
                    ["baseLevelId"] = baseLevel,
                    ["topLevelId"] = topLevel,
                    ["idempotencyKey"] = NewKey("wall"),
                });
                undoCallIds.Add(UndoId(wall));
                long wallId = wall.GetProperty("data").GetProperty("data").GetProperty("walls")[0].GetProperty("element").GetProperty("id").GetInt64();
                CallToolResult wallFooting = await client.CallToolRoutedAsync(
                    "run_write_tool",
                    Gateway("create_foundation", new()
                    {
                        ["kind"] = "wall",
                        ["wallIds"] = new[] { wallId },
                        ["idempotencyKey"] = NewKey("wall-footing"),
                    }),
                    cancellationToken: TestContext.Current.CancellationToken);
                if (wallFooting.IsError == true)
                {
                    Text(wallFooting).Should().Contain("wall foundation type", "the only accepted refusal is a model without wall foundation types");
                    skipped.Add("wall foundation: the model has no wall foundation type");
                }
                else
                {
                    undoCallIds.Add(UndoId(Parse(Text(wallFooting))));
                    done++;
                }
            }

            // 3. Loads: a beam, a point and a line load on it, a vector change, a load case.
            if (framingType == 0)
            {
                skipped.Add("loads: the model has no structural framing type");
            }
            else
            {
                JsonElement beam = await WriteAsync(client, undoCallIds, "create_beam", new()
                {
                    ["start"] = new[] { 80.0, 60.0 },
                    ["end"] = new[] { 86.0, 60.0 },
                    ["levelId"] = topLevel,
                    ["typeId"] = framingType,
                });
                long beamId = beam.GetProperty("data").GetProperty("data").GetProperty("beam").GetProperty("id").GetInt64();
                await EnableAnalyticalModelAsync(client, undoCallIds, beamId);
                CallToolResult line = await client.CallToolRoutedAsync(
                    "run_write_tool",
                    Gateway("structural_loads", new()
                    {
                        ["operation"] = "create_line",
                        ["hostId"] = beamId,
                        ["force"] = new[] { 0.0, 0.0, -5.0 },
                        ["idempotencyKey"] = NewKey("line-load"),
                    }),
                    cancellationToken: TestContext.Current.CancellationToken);
                if (line.IsError == true)
                {
                    Text(line).Should().Contain("analytical", "the only accepted refusal is a beam without an analytical element");
                    skipped.Add("point and line loads: the test beam has no analytical member even with its analytical model enabled");
                }
                else
                {
                    JsonElement created = Parse(Text(line));
                    undoCallIds.Add(UndoId(created));
                    JsonElement load = created.GetProperty("data").GetProperty("data").GetProperty("loads")[0];
                    load.GetProperty("force")[2].GetDouble().Should().BeApproximately(-5, 1e-6);
                    long loadId = load.GetProperty("element").GetProperty("id").GetInt64();

                    JsonElement changed = await WriteAsync(client, undoCallIds, "structural_loads", new()
                    {
                        ["operation"] = "set",
                        ["ids"] = new[] { loadId },
                        ["force"] = new[] { 0.0, 0.0, -12.5 },
                    });
                    changed.GetProperty("data").GetProperty("data").GetProperty("loads")[0].GetProperty("force")[2].GetDouble()
                        .Should().BeApproximately(-12.5, 1e-6);

                    JsonElement point = await WriteAsync(client, undoCallIds, "structural_loads", new()
                    {
                        ["operation"] = "create_point",
                        ["hostId"] = beamId,
                        ["force"] = new[] { 0.0, 0.0, -20.0 },
                    });
                    point.GetProperty("data").GetProperty("data").GetProperty("loads")[0].GetProperty("kind").GetString().Should().Be("point");

                    // Undo the point load and the vector change: the line load is back to -5 kN/m.
                    await UndoAsync(client, undoCallIds);
                    await UndoAsync(client, undoCallIds);
                    JsonElement listedLoads = await CallSuccessAsync(client, "run_tool", Gateway("list_structural_loads", new()));
                    JsonElement restored = listedLoads.GetProperty("data").GetProperty("loads").EnumerateArray()
                        .Single(l => l.GetProperty("element").GetProperty("id").GetInt64() == loadId);
                    restored.GetProperty("force")[2].GetDouble().Should().BeApproximately(-5, 1e-6);
                    done++;

                    // An area load on the analytical panel of a structural floor.
                    JsonElement slab = await WriteAsync(client, undoCallIds, "create_floor", new()
                    {
                        ["levelId"] = topLevel,
                        ["outline"] = new[] { new[] { 100.0, 60.0 }, new[] { 106.0, 60.0 }, new[] { 106.0, 66.0 }, new[] { 100.0, 66.0 } },
                        ["structural"] = true,
                    });
                    long slabId = slab.GetProperty("data").GetProperty("data").GetProperty("element").GetProperty("id").GetInt64();
                    await EnableAnalyticalModelAsync(client, undoCallIds, slabId);
                    CallToolResult area = await client.CallToolRoutedAsync(
                        "run_write_tool",
                        Gateway("structural_loads", new()
                        {
                            ["operation"] = "create_area",
                            ["hostId"] = slabId,
                            ["force"] = new[] { 0.0, 0.0, -3.0 },
                            ["idempotencyKey"] = NewKey("area-load"),
                        }),
                        cancellationToken: TestContext.Current.CancellationToken);
                    if (area.IsError == true)
                    {
                        Text(area).Should().Contain("analytical", "the only accepted refusal is a floor without an analytical panel");
                        skipped.Add("area load: the test floor has no analytical panel even with its analytical model enabled");
                    }
                    else
                    {
                        JsonElement areaLoad = Parse(Text(area));
                        undoCallIds.Add(UndoId(areaLoad));
                        areaLoad.GetProperty("data").GetProperty("data").GetProperty("loads")[0].GetProperty("kind").GetString().Should().Be("area");
                        done++;
                    }
                }

                JsonElement connections = await CallSuccessAsync(client, "run_tool", Gateway("analyze_structural_connections", new()
                {
                    ["kinds"] = new[] { "beam" },
                    ["levelId"] = topLevel,
                }));
                connections.GetProperty("data").GetProperty("items").EnumerateArray()
                    .Any(i => i.GetProperty("element").GetProperty("id").GetInt64() == beamId).Should().BeTrue();
            }

            // 4. A DirectShape box: 4 m x 3 m x 2 m = 24 m3.
            JsonElement shape = await WriteAsync(client, undoCallIds, "create_direct_shape", new()
            {
                ["shape"] = "box",
                ["points"] = new[] { new[] { 90.0, 90.0 }, new[] { 94.0, 93.0 } },
                ["height"] = 2.0,
                ["levelId"] = baseLevel,
            });
            shape.GetProperty("data").GetProperty("data").GetProperty("volume").GetDouble().Should().BeApproximately(24, 0.01);

            // A polygon whose edges cross is refused before Revit sees it.
            CallToolResult bowtie = await client.CallToolRoutedAsync(
                "run_write_tool",
                Gateway("create_direct_shape", new()
                {
                    ["shape"] = "extrusion",
                    ["points"] = new[] { new[] { 90.0, 90.0 }, new[] { 94.0, 94.0 }, new[] { 94.0, 90.0 }, new[] { 90.0, 94.0 } },
                    ["height"] = 2.0,
                    ["levelId"] = baseLevel,
                    ["idempotencyKey"] = NewKey("bowtie"),
                }),
                cancellationToken: TestContext.Current.CancellationToken);
            bowtie.IsError.Should().BeTrue();
            Text(bowtie).Should().Contain("crosses itself");
            done++;

            // 5. Rebar: listed (read); created only with a bar type and a concrete host.
            JsonElement rebarList = await CallSuccessAsync(client, "run_tool", Gateway("list_rebar", new()));
            rebarList.GetProperty("data").GetProperty("items").ValueKind.Should().Be(JsonValueKind.Array);
            if (columnId == 0)
            {
                skipped.Add("rebar creation: no test column");
            }
            else
            {
                Task<CallToolResult> StirrupsAsync() => client.CallToolRoutedAsync(
                    "run_write_tool",
                    Gateway("create_rebar", new()
                    {
                        ["kind"] = "stirrups",
                        ["hostId"] = columnId,
                        ["barTypeId"] = barType,
                        ["spacing"] = 0.2,
                        ["idempotencyKey"] = NewKey("stirrups"),
                    }),
                    cancellationToken: TestContext.Current.CancellationToken).AsTask();

                CallToolResult stirrups = await StirrupsAsync();
                if (stirrups.IsError == true && Text(stirrups).Contains("cannot hold rebar", StringComparison.Ordinal))
                {
                    // The column's material is not concrete: give it a concrete one made here.
                    JsonElement material = await WriteAsync(client, undoCallIds, "manage_materials", new() { ["operation"] = "create", ["name"] = "BIMproxy Concrete " + Guid.NewGuid().ToString("N")[..6], ["class"] = "Concrete" });
                    long materialId = material.GetProperty("data").GetProperty("data").GetProperty("materials")[0].GetProperty("element").GetProperty("id").GetInt64();
                    _ = await WriteAsync(client, undoCallIds, "manage_materials", new() { ["operation"] = "set_assets", ["materialId"] = materialId, ["structuralClass"] = "concrete", ["structuralDensity"] = 2400.0 });
                    _ = await WriteAsync(client, undoCallIds, "assign_material", new() { ["ids"] = new[] { columnId }, ["materialId"] = materialId, ["parameter"] = "STRUCTURAL_MATERIAL_PARAM" });
                    stirrups = await StirrupsAsync();
                }

                if (stirrups.IsError == true)
                {
                    Text(stirrups).Should().Contain("cannot hold rebar", "the only accepted refusal is a host that is not concrete");
                    skipped.Add("rebar creation: the test column is not a concrete host");
                }
                else
                {
                    JsonElement set = Parse(Text(stirrups));
                    undoCallIds.Add(UndoId(set));
                    set.GetProperty("data").GetProperty("data").GetProperty("quantity").GetInt32().Should().BeGreaterThan(1);
                    done++;

                    // Three straight vertical bars across the column, 30 cm above its base.
                    JsonElement box = await BoundingBoxAsync(client, "OST_StructuralColumns", columnId);
                    double z = box.GetProperty("min")[2].GetDouble() + 0.3;
                    JsonElement bars = await WriteAsync(client, undoCallIds, "create_rebar", new()
                    {
                        ["kind"] = "set",
                        ["hostId"] = columnId,
                        ["barTypeId"] = barType,
                        ["start"] = new[] { 59.95, 60.0, z },
                        ["end"] = new[] { 59.95, 60.0, z + 1.0 },
                        ["direction"] = new[] { 1.0, 0.0, 0.0 },
                        ["spacing"] = 0.05,
                        ["count"] = 3,
                    });
                    bars.GetProperty("data").GetProperty("data").GetProperty("quantity").GetInt32().Should().Be(3);
                    done++;
                }
            }

            // 6. Undo everything: the model is as found.
            while (undoCallIds.Count > 0)
            {
                await UndoAsync(client, undoCallIds, confirmedUndos);
            }

            (await CountAsync(client, "OST_StructuralFoundation")).Should().Be(foundationsBefore);
            (await CountAsync(client, "OST_StructuralColumns")).Should().Be(columnsBefore);
            (await CountAsync(client, "OST_StructuralFraming")).Should().Be(framingBefore);
        }
        finally
        {
            for (int i = undoCallIds.Count - 1; i >= 0; i--)
            {
                _ = await client.CallToolRoutedAsync(
                    "undo_action",
                    new Dictionary<string, object?> { ["callId"] = undoCallIds[i], ["confirm"] = confirmedUndos.Contains(undoCallIds[i]), ["idempotencyKey"] = NewKey("cleanup-" + i) },
                    cancellationToken: TestContext.Current.CancellationToken);
            }

            await SaveWorkingCopyAsync(devSession);
        }

        // A part that could not run is reported as a skip, never hidden in a pass.
        Assert.SkipWhen(skipped.Count > 0, (done == 0 ? "Nothing could run: " : "Not verified: ") + string.Join("; ", skipped));
    }

    private static string NewKey(string prefix) => "test-" + prefix + "-" + Guid.NewGuid().ToString("N");

    private static JsonElement Parse(string json)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    private static string UndoId(JsonElement response) =>
        response.GetProperty("data").GetProperty("undo").GetProperty("callId").GetString()!;

    private static async Task<JsonElement> WriteAsync(McpClient client, List<string> undoCallIds, string tool, Dictionary<string, object?> arguments)
    {
        arguments["idempotencyKey"] = NewKey(tool);
        JsonElement result = await CallSuccessAsync(client, "run_write_tool", Gateway(tool, arguments));
        undoCallIds.Add(UndoId(result));
        return result;
    }

    private static async Task UndoAsync(McpClient client, List<string> undoCallIds, HashSet<string>? confirmedUndos = null)
    {
        string callId = undoCallIds[^1];
        _ = await CallSuccessAsync(client, "undo_action", new Dictionary<string, object?>
        {
            ["callId"] = callId,
            ["confirm"] = confirmedUndos?.Contains(callId) == true,
            ["idempotencyKey"] = NewKey("undo"),
        });
        undoCallIds.RemoveAt(undoCallIds.Count - 1);
    }

    // A new beam or floor has an analytical model only when its 'Enable Analytical Model' parameter is on. The change is refused
    // when the family keeps it on, and undone with the rest otherwise.
    private static async Task EnableAnalyticalModelAsync(McpClient client, List<string> undoCallIds, long id)
    {
        CallToolResult result = await client.CallToolRoutedAsync(
            "set_parameters",
            new Dictionary<string, object?>
            {
                ["changes"] = new object[] { new Dictionary<string, object?> { ["id"] = id, ["parameter"] = "STRUCTURAL_ANALYTICAL_MODEL", ["value"] = true } },
                ["idempotencyKey"] = NewKey("analytical"),
            },
            cancellationToken: TestContext.Current.CancellationToken);
        if (result.IsError != true && Parse(Text(result)).GetProperty("data").GetProperty("undo").GetProperty("available").GetBoolean())
        {
            undoCallIds.Add(UndoId(Parse(Text(result))));
        }
    }

    private static async Task<JsonElement> BoundingBoxAsync(McpClient client, string category, long id)
    {
        JsonElement result = await CallSuccessAsync(client, "query_elements", new Dictionary<string, object?> { ["categories"] = new[] { category }, ["fields"] = new[] { "boundingBox" }, ["limit"] = 500 });
        return result.GetProperty("data").GetProperty("items").EnumerateArray().Single(i => i.GetProperty("element").GetProperty("id").GetInt64() == id).GetProperty("boundingBox");
    }

    private static async Task<long> FirstTypeAsync(McpClient client, string category)
    {
        JsonElement types = await CallSuccessAsync(client, "list_types", new Dictionary<string, object?> { ["category"] = category });
        JsonElement items = types.GetProperty("data").GetProperty("items");
        return items.GetArrayLength() == 0 ? 0 : items[0].GetProperty("element").GetProperty("id").GetInt64();
    }

    private static async Task<int> CountAsync(McpClient client, string category)
    {
        JsonElement result = await CallSuccessAsync(client, "query_elements", new Dictionary<string, object?> { ["categories"] = new[] { category } });
        return result.GetProperty("data").GetProperty("totalCount").GetInt32();
    }

    private static async Task<JsonElement> CallSuccessAsync(McpClient client, string tool, Dictionary<string, object?> arguments)
    {
        CallToolResult result = await client.CallToolRoutedAsync(tool, arguments, cancellationToken: TestContext.Current.CancellationToken);
        string text = Text(result);
        result.IsError.Should().NotBe(true, text);
        return Parse(text);
    }

    private static async Task SaveWorkingCopyAsync(ClientSession session) =>
        await session.Connection.SendRequestAsync(MutateLevelMethod, Parse("{\"action\":\"save\"}"), TestContext.Current.CancellationToken);
}
