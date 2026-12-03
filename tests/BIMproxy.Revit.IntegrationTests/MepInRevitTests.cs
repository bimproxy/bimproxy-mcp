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
/// Revit 2027 integration tests for toolset <c>mep</c> on <c>BIMproxy-Test-MEP.rvt</c> (start Revit with
/// <c>-Model BIMproxy-Test-MEP.rvt</c>): a duct polyline with an elbow, a pipe, a cable tray and a conduit, a direct connection of
/// two ducts, an air terminal, a system type change, the network analysis, the issue search, the connectors and the panel schedule
/// refusal. Every write is undone. Names are read from the (French) model, never hardcoded.
/// </summary>
public sealed class MepInRevitTests
{
    private const int MaxMessageBytes = 16 * 1024 * 1024;
    private const string MutateLevelMethod = IpcProtocol.DevMethodPrefix + "mutateLevel";
    private const double Far = 500;

    [Fact]
    public async Task Curves_fittings_connections_systems_analysis_and_issues_leave_the_model_unchanged()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();

        JsonElement levels = await CallAsync(client, "list_levels", new());
        JsonElement firstLevel = levels.GetProperty("data").GetProperty("items").EnumerateArray().FirstOrDefault();
        Assert.SkipUnless(firstLevel.ValueKind == JsonValueKind.Object, "Requires BIMproxy-Test-MEP.rvt (a level).");
        long levelId = firstLevel.GetProperty("element").GetProperty("id").GetInt64();

        JsonElement systems = await ReadAsync(client, "list_mep_systems", new());
        JsonElement[] systemTypes = systems.GetProperty("data").GetProperty("systemTypes").EnumerateArray().ToArray();
        JsonElement[] curveTypes = systems.GetProperty("data").GetProperty("curveTypes").EnumerateArray().ToArray();
        long? ductSystem = TypeId(systemTypes, "duct_system");
        long? pipeSystem = TypeId(systemTypes, "piping_system");
        JsonElement? rectangularDuct = curveTypes.Where(t => t.GetProperty("kind").GetString() == "duct" && t.GetProperty("shape").GetString() == "rectangular").Cast<JsonElement?>().FirstOrDefault();
        long? ductType = rectangularDuct?.GetProperty("type").GetProperty("id").GetInt64();
        long? pipeType = TypeId(curveTypes, "pipe");
        long? trayType = TypeId(curveTypes, "cable_tray");
        long? conduitType = TypeId(curveTypes, "conduit");
        Assert.SkipUnless(ductSystem is not null && ductType is not null && await CountAsync(client, "OST_DuctTerminal") > 0, "Requires BIMproxy-Test-MEP.rvt (a duct system type and a rectangular duct type).");
        await SaveAsync(dev);

        int ductsStart = await CountAsync(client, "OST_DuctCurves");
        int fittingsStart = await CountAsync(client, "OST_DuctFitting");
        int pipesStart = await CountAsync(client, "OST_PipeCurves");
        int traysStart = await CountAsync(client, "OST_CableTray");
        int conduitsStart = await CountAsync(client, "OST_Conduit");
        var pending = new List<JsonElement>();
        try
        {
            // 1. A duct polyline with an elbow: 2 ducts and 1 fitting; the dry run changes nothing.
            var run = new Dictionary<string, object?>
            {
                ["kind"] = "duct",
                ["points"] = new[] { new[] { Far, Far, 3.0 }, new[] { Far + 10, Far, 3.0 }, new[] { Far + 10, Far + 5, 3.0 } },
                ["levelId"] = levelId,
                ["typeId"] = ductType,
                ["systemTypeId"] = ductSystem,
                ["width"] = 0.4,
                ["height"] = 0.2,
                ["fittings"] = true,
            };
            JsonElement dry = await WriteAsync(client, "create_mep_curve", new(run) { ["dryRun"] = true });
            dry.GetProperty("data").GetProperty("dryRun").GetBoolean().Should().BeTrue();
            (await CountAsync(client, "OST_DuctCurves")).Should().Be(ductsStart);
            JsonElement created = await WriteAsync(client, "create_mep_curve", new(run));
            pending.Add(created);
            JsonElement data = created.GetProperty("data").GetProperty("data");
            long[] curves = data.GetProperty("curves").EnumerateArray().Select(c => c.GetProperty("id").GetInt64()).ToArray();
            curves.Should().HaveCount(2);
            data.GetProperty("fittings").GetArrayLength().Should().Be(1);
            data.GetProperty("totalLengthM").GetDouble().Should().BeInRange(12, 15.01, "the elbow shortens the straight ducts");
            (await CountAsync(client, "OST_DuctCurves")).Should().Be(ductsStart + 2);
            (await CountAsync(client, "OST_DuctFitting")).Should().Be(fittingsStart + 1);

            // 2. The network walk finds the run: 3 nodes, 2 edges, 2 open ends.
            JsonElement network = await ReadAsync(client, "analyze_mep_network", new() { ["elementId"] = curves[0] });
            JsonElement net = network.GetProperty("data");
            net.GetProperty("totalCount").GetInt32().Should().Be(3);
            net.GetProperty("edgeCount").GetInt32().Should().Be(2);
            net.GetProperty("openEndCount").GetInt32().Should().Be(2);
            net.GetProperty("openEnds").GetArrayLength().Should().Be(2);
            net.GetProperty("truncated").GetBoolean().Should().BeFalse();
            net.GetProperty("totalLengthM").GetDouble().Should().BeGreaterThan(5);
            net.GetProperty("lengthBySize").EnumerateArray().Should().Contain(s => s.GetProperty("size").GetString() == "0.4x0.2");

            // 3. The connectors of a duct: two ends, rectangular, one connected to the fitting.
            JsonElement connectors = await ReadAsync(client, "get_connectors", new() { ["ids"] = new[] { curves[0] } });
            JsonElement[] list = connectors.GetProperty("data").GetProperty("elements")[0].GetProperty("connectors").EnumerateArray().ToArray();
            list.Where(c => c.GetProperty("type").GetString() == "End").Should().HaveCount(2);
            list.Count(c => c.GetProperty("isConnected").GetBoolean()).Should().Be(1);
            list.First(c => c.GetProperty("type").GetString() == "End").GetProperty("shape").GetString().Should().Be("rectangular");
            list.First(c => c.GetProperty("type").GetString() == "End").GetProperty("position").GetArrayLength().Should().Be(3);

            // 4. The issue search finds the two open ends of the run.
            JsonElement issues = await ReadAsync(client, "find_mep_issues", new() { ["levelId"] = levelId, ["checks"] = new[] { "open_connector" }, ["limit"] = 500 });
            long[] openOwners = issues.GetProperty("data").GetProperty("items").EnumerateArray().Select(i => i.GetProperty("element").GetProperty("id").GetInt64()).ToArray();
            openOwners.Count(curves.Contains).Should().Be(2);
            issues.GetProperty("data").GetProperty("byKind").EnumerateArray().Should().Contain(k => k.GetProperty("kind").GetString() == "open_connector");

            // 5. Two aligned ducts joined directly, then undone: the pair is disconnected again.
            JsonElement left = await CreateDuctAsync(client, levelId, ductType!.Value, ductSystem!.Value, [[Far, Far + 20, 3.0], [Far + 5, Far + 20, 3.0]]);
            pending.Add(left);
            JsonElement right = await CreateDuctAsync(client, levelId, ductType.Value, ductSystem.Value, [[Far + 5, Far + 20, 3.0], [Far + 10, Far + 20, 3.0]]);
            pending.Add(right);
            long leftId = FirstCurve(left);
            long rightId = FirstCurve(right);
            JsonElement connected = await WriteAsync(client, "connect_mep", new() { ["firstId"] = leftId, ["secondId"] = rightId });
            pending.Add(connected);
            connected.GetProperty("data").GetProperty("data").GetProperty("connections").GetArrayLength().Should().Be(1);
            (await ConnectedCountAsync(client, leftId)).Should().Be(1);
            _ = await CallAsync(client, "undo_action", new() { ["callId"] = UndoId(connected), ["idempotencyKey"] = Key("undo-connect") });
            pending.Remove(connected);
            (await ConnectedCountAsync(client, leftId)).Should().Be(0);

            // 5b. Two perpendicular ducts joined by an elbow, then undone: fitting gone, both ducts restored to their exact length.
            JsonElement ductA = await CreateDuctAsync(client, levelId, ductType.Value, ductSystem.Value, [[Far, Far + 60, 3.0], [Far + 5, Far + 60, 3.0]]);
            pending.Add(ductA);
            JsonElement ductB = await CreateDuctAsync(client, levelId, ductType.Value, ductSystem.Value, [[Far + 6, Far + 61, 3.0], [Far + 6, Far + 66, 3.0]]);
            pending.Add(ductB);
            long ductAId = FirstCurve(ductA);
            long ductBId = FirstCurve(ductB);
            double lengthA = (await ReadAsync(client, "analyze_mep_network", new() { ["elementId"] = ductAId })).GetProperty("data").GetProperty("totalLengthM").GetDouble();
            double lengthB = (await ReadAsync(client, "analyze_mep_network", new() { ["elementId"] = ductBId })).GetProperty("data").GetProperty("totalLengthM").GetDouble();
            JsonElement elbow = await WriteAsync(client, "connect_mep", new() { ["firstId"] = ductAId, ["secondId"] = ductBId, ["fitting"] = "elbow" });
            elbow.GetProperty("data").GetProperty("undo").GetProperty("available").GetBoolean().Should().BeTrue("straight ducts are restored exactly");
            (await CountAsync(client, "OST_DuctFitting")).Should().Be(fittingsStart + 2);
            _ = await CallAsync(client, "undo_action", new() { ["callId"] = UndoId(elbow), ["idempotencyKey"] = Key("undo-elbow") });
            (await CountAsync(client, "OST_DuctFitting")).Should().Be(fittingsStart + 1);
            (await ReadAsync(client, "analyze_mep_network", new() { ["elementId"] = ductAId })).GetProperty("data").GetProperty("totalLengthM").GetDouble().Should().Be(lengthA);
            (await ReadAsync(client, "analyze_mep_network", new() { ["elementId"] = ductBId })).GetProperty("data").GetProperty("totalLengthM").GetDouble().Should().Be(lengthB);

            // 6. A pipe, a cable tray and a conduit.
            if (pipeType is not null && pipeSystem is not null)
            {
                JsonElement pipe = await WriteAsync(client, "create_mep_curve", new()
                {
                    ["kind"] = "pipe",
                    ["points"] = new[] { new[] { Far, Far + 30, 1.0 }, new[] { Far + 6, Far + 30, 1.0 } },
                    ["levelId"] = levelId,
                    ["typeId"] = pipeType,
                    ["systemTypeId"] = pipeSystem,
                    ["diameter"] = 0.05,
                });
                pending.Add(pipe);
                (await CountAsync(client, "OST_PipeCurves")).Should().Be(pipesStart + 1);
            }

            if (trayType is not null)
            {
                JsonElement tray = await WriteAsync(client, "create_mep_curve", new()
                {
                    ["kind"] = "cable_tray",
                    ["points"] = new[] { new[] { Far, Far + 40, 2.8 }, new[] { Far + 6, Far + 40, 2.8 } },
                    ["levelId"] = levelId,
                    ["typeId"] = trayType,
                    ["width"] = 0.3,
                    ["height"] = 0.1,
                });
                pending.Add(tray);
                (await CountAsync(client, "OST_CableTray")).Should().Be(traysStart + 1);
            }

            if (conduitType is not null)
            {
                JsonElement conduit = await WriteAsync(client, "create_mep_curve", new()
                {
                    ["kind"] = "conduit",
                    ["points"] = new[] { new[] { Far, Far + 50, 2.5 }, new[] { Far + 6, Far + 50, 2.5 } },
                    ["levelId"] = levelId,
                    ["typeId"] = conduitType,
                    ["diameter"] = 0.025,
                });
                pending.Add(conduit);
                (await CountAsync(client, "OST_Conduit")).Should().Be(conduitsStart + 1);
            }

            // 7. System classification: change the system type of a duct to another one when the model has two, then undo it.
            long[] ductSystems = systemTypes.Where(t => t.GetProperty("kind").GetString() == "duct_system").Select(t => t.GetProperty("type").GetProperty("id").GetInt64()).ToArray();
            if (ductSystems.Length > 1)
            {
                long other = ductSystems.First(id => id != ductSystem);
                JsonElement changed = await WriteAsync(client, "set_system_classification", new() { ["operation"] = "set_type", ["elementIds"] = new[] { leftId }, ["systemTypeId"] = other });
                pending.Add(changed);
                changed.GetProperty("data").GetProperty("data").GetProperty("elements").GetArrayLength().Should().Be(1);
            }

            // 8. An air terminal at the end of the run, when the model has one.
            JsonElement terminalTypes = await CallAsync(client, "list_types", new() { ["category"] = "OST_DuctTerminal", ["limit"] = 1 });
            JsonElement[] terminals = terminalTypes.GetProperty("data").GetProperty("items").EnumerateArray().ToArray();
            if (terminals.Length > 0)
            {
                int terminalsStart = await CountAsync(client, "OST_DuctTerminal");
                CallToolResult placed = await client.CallToolRoutedAsync(
                    "run_write_tool",
                    Gateway("place_mep_family", new() { ["typeId"] = terminals[0].GetProperty("element").GetProperty("id").GetInt64(), ["levelId"] = levelId, ["point"] = new[] { Far + 10, Far + 5, 3.0 }, ["idempotencyKey"] = Key("terminal") }),
                    cancellationToken: Ct);
                if (placed.IsError != true)
                {
                    using JsonDocument placedDocument = JsonDocument.Parse(Text(placed));
                    pending.Add(placedDocument.RootElement.Clone());
                    (await CountAsync(client, "OST_DuctTerminal")).Should().Be(terminalsStart + 1);
                }
                else
                {
                    Text(placed).Should().Contain("host", "a face-based terminal asks for a host");
                }
            }

            // 9. The systems list is consistent and the panel schedule is read or refused clearly.
            JsonElement all = await ReadAsync(client, "list_mep_systems", new() { ["limit"] = 500 });
            all.GetProperty("data").GetProperty("totalCount").GetInt32().Should().BeGreaterThanOrEqualTo(0);
            CallToolResult panel = await client.CallToolRoutedAsync("run_tool", Gateway("get_panel_schedule", new()), cancellationToken: Ct);
            if (panel.IsError == true)
            {
                Text(panel).Should().Contain("panel schedule");
            }
        }
        finally
        {
            for (int i = pending.Count - 1; i >= 0; i--)
            {
                _ = await client.CallToolRoutedAsync("undo_action", new Dictionary<string, object?> { ["callId"] = UndoId(pending[i]), ["idempotencyKey"] = Key("cleanup") }, cancellationToken: Ct);
            }

            await SaveAsync(dev);
        }

        (await CountAsync(client, "OST_DuctCurves")).Should().Be(ductsStart);
        (await CountAsync(client, "OST_DuctFitting")).Should().Be(fittingsStart);
        (await CountAsync(client, "OST_PipeCurves")).Should().Be(pipesStart);
        (await CountAsync(client, "OST_CableTray")).Should().Be(traysStart);
        (await CountAsync(client, "OST_Conduit")).Should().Be(conduitsStart);
    }

    private static System.Threading.CancellationToken Ct => TestContext.Current.CancellationToken;

    private static long? TypeId(JsonElement[] types, string kind)
    {
        JsonElement match = types.FirstOrDefault(t => t.GetProperty("kind").GetString() == kind);
        return match.ValueKind == JsonValueKind.Object ? match.GetProperty("type").GetProperty("id").GetInt64() : null;
    }

    private static Dictionary<string, object?> Gateway(string tool, Dictionary<string, object?> arguments) =>
        new() { ["tool"] = tool, ["arguments"] = arguments };

    private static string Key(string step) => "test-" + step + "-" + Guid.NewGuid().ToString("N");

    private static string UndoId(JsonElement write) => write.GetProperty("data").GetProperty("undo").GetProperty("callId").GetString()!;

    private static string Text(CallToolResult result) => result.Content.OfType<TextContentBlock>().Single().Text;

    private static long FirstCurve(JsonElement write) =>
        write.GetProperty("data").GetProperty("data").GetProperty("curves")[0].GetProperty("id").GetInt64();

    private static Task<JsonElement> CreateDuctAsync(McpClient client, long levelId, long typeId, long systemTypeId, double[][] points) =>
        WriteAsync(client, "create_mep_curve", new()
        {
            ["kind"] = "duct",
            ["points"] = points,
            ["levelId"] = levelId,
            ["typeId"] = typeId,
            ["systemTypeId"] = systemTypeId,
            ["width"] = 0.4,
            ["height"] = 0.2,
        });

    private static async Task<int> ConnectedCountAsync(McpClient client, long id)
    {
        JsonElement connectors = await ReadAsync(client, "get_connectors", new() { ["ids"] = new[] { id } });
        return connectors.GetProperty("data").GetProperty("elements")[0].GetProperty("connectors").EnumerateArray()
            .Count(c => c.GetProperty("type").GetString() == "End" && c.GetProperty("isConnected").GetBoolean());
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
        using JsonDocument document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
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
