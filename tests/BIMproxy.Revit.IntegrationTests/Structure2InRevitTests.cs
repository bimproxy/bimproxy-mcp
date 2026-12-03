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
/// Revit 2027 integration tests for the (<c>create_foundation</c>, <c>create_rebar</c>, <c>list_rebar</c>, <c>structural_loads</c>,
/// <c>analyze_structural_connections</c>, <c>create_direct_shape</c>) on <c>BIMproxy-Test-Building.rvt</c>, through the optional tools
/// gateway. Every call is undone, so the model ends as it started. A part whose prerequisite is missing in the model is skipped with its
/// reason; the test is skipped only when every part is.
/// </summary>
public sealed class Structure2InRevitTests
{
    private const int MaxMessageBytes = 16 * 1024 * 1024;
    private const string MutateLevelMethod = IpcProtocol.DevMethodPrefix + "mutateLevel";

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
        long barType = await FirstTypeAsync(client, "OST_Rebar");

        int foundationsBefore = await CountAsync(client, "OST_StructuralFoundation");
        int columnsBefore = await CountAsync(client, "OST_StructuralColumns");
        int framingBefore = await CountAsync(client, "OST_StructuralFraming");
        await SaveWorkingCopyAsync(devSession);
        var undoCallIds = new List<string>();
        var skipped = new List<string>();
        int done = 0;

        try
        {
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
                CallToolResult dryResult = await client.CallToolRoutedAsync(
                    "run_write_tool",
                    Gateway("create_foundation", new()
                    {
                        ["kind"] = "isolated",
                        ["columnIds"] = new[] { columnId },
                        ["dryRun"] = true,
                        ["idempotencyKey"] = NewKey("dry-footing"),
                    }),
                    cancellationToken: TestContext.Current.CancellationToken);
                if (dryResult.IsError == true)
                {
                    GetText(dryResult).Should().Contain("no structural foundation type", "the only accepted refusal is a model without an isolated footing family");
                    skipped.Add("isolated foundation: the model has no isolated footing family");
                }
                else
                {
                    JsonElement dry = Parse(GetText(dryResult));
                    dry.GetProperty("data").GetProperty("dryRun").GetBoolean().Should().BeTrue();
                    (await CountAsync(client, "OST_StructuralFoundation")).Should().Be(foundationsBefore, "a dry run changes nothing");

                    JsonElement footing = await WriteAsync(client, undoCallIds, "create_foundation", new()
                    {
                        ["kind"] = "isolated",
                        ["columnIds"] = new[] { columnId },
                    });
                    footing.GetProperty("data").GetProperty("data").GetProperty("foundations").GetArrayLength().Should().Be(1);
                    (await CountAsync(client, "OST_StructuralFoundation")).Should().Be(foundationsBefore + 1);

                    // A second footing under the same column is skipped with a warning, nothing is created.
                    CallToolResult again = await client.CallToolRoutedAsync(
                        "run_write_tool",
                        Gateway("create_foundation", new()
                        {
                            ["kind"] = "isolated",
                            ["columnIds"] = new[] { columnId },
                            ["idempotencyKey"] = NewKey("footing-again"),
                        }),
                        cancellationToken: TestContext.Current.CancellationToken);
                    string againText = GetText(again);
                    againText.Should().Contain("foundation_exists");
                    if (again.IsError != true)
                    {
                        undoCallIds.Add(UndoId(Parse(againText)));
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
                    GetText(wallFooting).Should().Contain("wall foundation type", "the only accepted refusal is a model without wall foundation types");
                    skipped.Add("wall foundation: the model has no wall foundation type");
                }
                else
                {
                    undoCallIds.Add(UndoId(Parse(GetText(wallFooting))));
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
                    GetText(line).Should().Contain("analytical", "the only accepted refusal is a model without analytical elements");
                    skipped.Add("loads: the analytical model is not available on the test beam");
                }
                else
                {
                    JsonElement created = Parse(GetText(line));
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
            GetText(bowtie).Should().Contain("crosses itself");
            done++;

            // 5. Rebar: listed (read); created only with a bar type and a concrete host.
            JsonElement rebarList = await CallSuccessAsync(client, "run_tool", Gateway("list_rebar", new()));
            rebarList.GetProperty("data").GetProperty("items").ValueKind.Should().Be(JsonValueKind.Array);
            if (barType == 0 || columnId == 0)
            {
                skipped.Add("rebar creation: the model has no rebar bar type or no test column");
            }
            else
            {
                CallToolResult stirrups = await client.CallToolRoutedAsync(
                    "run_write_tool",
                    Gateway("create_rebar", new()
                    {
                        ["kind"] = "stirrups",
                        ["hostId"] = columnId,
                        ["barTypeId"] = barType,
                        ["spacing"] = 0.2,
                        ["idempotencyKey"] = NewKey("stirrups"),
                    }),
                    cancellationToken: TestContext.Current.CancellationToken);
                if (stirrups.IsError == true)
                {
                    GetText(stirrups).Should().Contain("cannot hold rebar", "the only accepted refusal is a host that is not concrete");
                    skipped.Add("rebar creation: the test column is not a concrete host");
                }
                else
                {
                    JsonElement set = Parse(GetText(stirrups));
                    undoCallIds.Add(UndoId(set));
                    set.GetProperty("data").GetProperty("data").GetProperty("quantity").GetInt32().Should().BeGreaterThan(1);
                    done++;
                }
            }

            // 6. Undo everything: the model is as found.
            while (undoCallIds.Count > 0)
            {
                await UndoAsync(client, undoCallIds);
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
                    new Dictionary<string, object?> { ["callId"] = undoCallIds[i], ["idempotencyKey"] = NewKey("cleanup-" + i) },
                    cancellationToken: TestContext.Current.CancellationToken);
            }

            await SaveWorkingCopyAsync(devSession);
        }

        Assert.SkipWhen(done == 0, "Nothing could run: " + string.Join("; ", skipped));
    }

    private static Dictionary<string, object?> Gateway(string tool, Dictionary<string, object?> arguments) =>
        new() { ["tool"] = tool, ["arguments"] = arguments };

    private static string NewKey(string prefix) => "test-" + prefix + "-" + Guid.NewGuid().ToString("N");

    private static string GetText(CallToolResult result) =>
        result.Content.OfType<TextContentBlock>().Single().Text;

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

    private static async Task UndoAsync(McpClient client, List<string> undoCallIds)
    {
        string callId = undoCallIds[^1];
        _ = await CallSuccessAsync(client, "undo_action", new Dictionary<string, object?>
        {
            ["callId"] = callId,
            ["idempotencyKey"] = NewKey("undo"),
        });
        undoCallIds.RemoveAt(undoCallIds.Count - 1);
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
        string text = GetText(result);
        result.IsError.Should().NotBe(true, text);
        return Parse(text);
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
