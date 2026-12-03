// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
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
/// Write acceptance on <c>BIMproxy-Test-Building.rvt</c>, through the MCP
/// server like a real AI client: level B L02 3.2 m above B L01, four outer walls like on B L01, a door in the south
/// wall, the comment "(project alias) - fire rating EI 60" on the south wall, then one undo. Every response is checked for
/// canaries, Revit must hold the real project name, and the model must be back to its starting state after undo.
/// </summary>
public sealed class WriteAcceptanceInRevitTests
{
    private const string MutateLevelMethod = IpcProtocol.DevMethodPrefix + "mutateLevel";
    private const string ListTestWallsMethod = IpcProtocol.DevMethodPrefix + "listTestWalls";
    private const string SetProjectInfoMethod = IpcProtocol.DevMethodPrefix + "setProjectInfo";
    private const string RevealMethod = IpcProtocol.DevMethodPrefix + "reveal";
    private const int MaxMessageBytes = 16 * 1024 * 1024;
    private const string CanaryProject = "Canary Tower";
    private static readonly string[] CanaryFragments = ["canar", "example.com", "bimproxy-test"];

    [Fact]
    public async Task Level_walls_door_and_aliased_comment_then_one_undo_restores_the_model_without_leaks()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();

        JsonElement levels = await CallJsonAsync(client, "list_levels", new());
        JsonElement[] levelItems = levels.GetProperty("data").GetProperty("items").EnumerateArray().ToArray();
        Assert.SkipUnless(
            levelItems.Select(l => l.GetProperty("name").GetString()).SequenceEqual(["B L00", "B L01", "B Roof"]),
            "The write acceptance requires BIMproxy-Test-Building.rvt (scripts/start-revit.ps1 -Model BIMproxy-Test-Building.rvt).");

        _ = await dev.Connection.SendRequestAsync(SetProjectInfoMethod, Json("{\"projectName\":\"" + CanaryProject + "\"}"), Ct);
        string projectAlias = await ProjectAlias.ResolveAsync(client);
        await SaveAsync(dev);

        JsonElement l01 = levelItems[1];
        double l01Elevation = l01.GetProperty("elevation").GetDouble();

        // Starting state, read from Revit directly (dev pipe) and through the AI tools.
        TestWall[] wallsBefore = await ListTestWallsAsync(dev);
        long w1 = wallsBefore.Single(w => w.Mark == "B-L01-W1").Id;
        JsonElement w1Element = await CallJsonAsync(client, "get_element", new() { ["ids"] = new[] { w1 } });
        long wallTypeId = w1Element.GetProperty("data").GetProperty("elements")[0].GetProperty("typeId").GetInt64();
        int doorsBefore = await CountAsync(client, "OST_Doors");
        JsonElement doorTypes = await CallJsonAsync(client, "list_types", new() { ["category"] = "OST_Doors", ["limit"] = 50 });
        long doorTypeId = doorTypes.GetProperty("data").GetProperty("items")[0].GetProperty("element").GetProperty("id").GetInt64();
        string versionBefore = (await CallJsonAsync(client, "list_levels", new())).GetProperty("modelVersion").GetString()!;

        object[] scenario =
        [
            Op("create_level", new() { ["name"] = "B L02", ["elevation"] = Math.Round(l01Elevation + 3.2, 3), ["createFloorPlan"] = true }),
            Op("create_wall", new()
            {
                ["points"] = new[] { new[] { 0.0, 0.0 }, new[] { 20.0, 0.0 }, new[] { 20.0, 12.0 }, new[] { 0.0, 12.0 } },
                ["closed"] = true,
                ["typeId"] = wallTypeId,
                ["baseLevelId"] = "$1.created[0].id",
                ["height"] = 3.2,
            }),
            Op("place_hosted_instance", new() { ["hostId"] = "$2.data.walls[0].element.id", ["typeId"] = doorTypeId, ["distanceAlongWall"] = 4.0 }),
            Op("set_parameters", new()
            {
                ["changes"] = new object[]
                {
                    new Dictionary<string, object?>
                    {
                        ["id"] = "$2.data.walls[0].element.id",
                        ["parameter"] = "ALL_MODEL_INSTANCE_COMMENTS",
                        ["value"] = projectAlias + " - fire rating EI 60",
                    },
                },
            }),
        ];

        string? batchCallId = null;
        try
        {
            // 1. Dry run of the whole batch changes nothing.
            JsonElement dry = await CallJsonAsync(client, "execute_batch", new()
            {
                ["operations"] = scenario,
                ["dryRun"] = true,
                ["modelVersion"] = versionBefore,
                ["idempotencyKey"] = Key("dry"),
            });
            dry.GetProperty("data").GetProperty("dryRun").GetBoolean().Should().BeTrue();
            (await ListTestWallsAsync(dev)).Should().HaveCount(wallsBefore.Length);
            (await CallJsonAsync(client, "list_levels", new())).GetProperty("data").GetProperty("items").GetArrayLength().Should().Be(levelItems.Length);

            // 2. Real batch: one call, one transaction group, one journal entry.
            JsonElement real = await CallJsonAsync(client, "execute_batch", new()
            {
                ["operations"] = scenario,
                ["modelVersion"] = versionBefore,
                ["idempotencyKey"] = Key("real"),
            });
            JsonElement write = real.GetProperty("data");
            batchCallId = write.GetProperty("undo").GetProperty("callId").GetString()!;
            JsonElement[] steps = write.GetProperty("data").GetProperty("steps").EnumerateArray().ToArray();
            steps.Should().HaveCount(4);
            long newLevelId = steps[0].GetProperty("created")[0].GetProperty("id").GetInt64();
            steps[2].GetProperty("created").GetArrayLength().Should().BeGreaterThan(0, "the door is created");
            long southWall = steps[3].GetProperty("modified")[0].GetProperty("id").GetInt64();

            // Level 3.2 m above B L01.
            JsonElement levelsAfter = await CallJsonAsync(client, "list_levels", new());
            JsonElement l02 = levelsAfter.GetProperty("data").GetProperty("items").EnumerateArray()
                .Single(l => l.GetProperty("element").GetProperty("id").GetInt64() == newLevelId);
            l02.GetProperty("name").GetString().Should().Be("B L02");
            l02.GetProperty("elevation").GetDouble().Should().BeApproximately(l01Elevation + 3.2, 0.001);

            // Four outer walls like on B L01: same type, on B L02, closed 20 x 12 m loop.
            TestWall[] wallsAfter = await ListTestWallsAsync(dev);
            wallsAfter.Should().HaveCount(wallsBefore.Length + 4);
            long[] newWalls = wallsAfter.Select(w => w.Id).Except(wallsBefore.Select(w => w.Id)).ToArray();
            newWalls.Should().HaveCount(4).And.Contain(southWall);
            JsonElement newWallElements = await CallJsonAsync(client, "get_element", new() { ["ids"] = newWalls });
            foreach (JsonElement wall in newWallElements.GetProperty("data").GetProperty("elements").EnumerateArray())
            {
                wall.GetProperty("typeId").GetInt64().Should().Be(wallTypeId);
            }

            // Door hosted in the south wall.
            (await CountAsync(client, "OST_Doors")).Should().Be(doorsBefore + 1);

            // Revit holds the real project name; the AI only ever sees the alias.
            wallsAfter.Single(w => w.Id == southWall).Comment.Should().Be(CanaryProject + " - fire rating EI 60");
            JsonElement comment = await CallJsonAsync(client, "get_parameters", new()
            {
                ["id"] = southWall,
                ["parameters"] = new[] { "ALL_MODEL_INSTANCE_COMMENTS" },
            });
            comment.GetProperty("data").GetProperty("items")[0].GetProperty("value").GetString().Should().Be(projectAlias + " - fire rating EI 60");

            // One journal entry for the batch, with the elements it touched.
            JsonElement journal = await dev.Connection.SendRequestAsync(RevealMethod, Json("{\"action\":\"recentJournal\"}"), Ct);
            JsonElement[] batchEntries = journal.GetProperty("recentJournal").EnumerateArray()
                .Where(e => e.GetProperty("callId").GetString() == batchCallId).ToArray();
            batchEntries.Should().ContainSingle();
            batchEntries[0].GetProperty("tool").GetString().Should().Be("execute_batch");
            batchEntries[0].GetProperty("affectedElementCount").GetInt32().Should().BeGreaterThanOrEqualTo(6, "level, 4 walls and the door");
            batchEntries[0].GetProperty("argumentsJson").GetString().Should().NotContainEquivalentOf("canar");

            // 3. delete_level always asks for confirmation (not reversible by undo_action).
            CallToolResult deleteLevel = await client.CallToolRoutedAsync(
                "delete_level",
                new Dictionary<string, object?> { ["id"] = newLevelId, ["idempotencyKey"] = Key("delete-level") },
                cancellationToken: Ct);
            deleteLevel.IsError.Should().BeTrue();
            AssertNoCanary(Text(deleteLevel));
            Text(deleteLevel).Should().Contain("confirmation_required");

            // 4. One undo reverts the whole batch.
            _ = await CallJsonAsync(client, "undo_action", new() { ["callId"] = batchCallId, ["idempotencyKey"] = Key("undo") });
            batchCallId = null;

            JsonElement levelsUndone = await CallJsonAsync(client, "list_levels", new());
            levelsUndone.GetProperty("data").GetProperty("items").EnumerateArray().Select(l => l.GetProperty("name").GetString())
                .Should().Equal(levelItems.Select(l => l.GetProperty("name").GetString()));
            TestWall[] wallsUndone = await ListTestWallsAsync(dev);
            wallsUndone.Should().Equal(wallsBefore, "same walls, same marks and the same comments as at the start");
            (await CountAsync(client, "OST_Doors")).Should().Be(doorsBefore);

            // 5. Every change since the start was made by BIMproxy.
            JsonElement changes = await CallJsonAsync(client, "get_changes_since", new() { ["modelVersion"] = versionBefore });
            changes.GetProperty("data").GetProperty("transactionNames").EnumerateArray().Select(t => t.GetString())
                .Should().NotBeEmpty().And.OnlyContain(name => name!.StartsWith("BIMproxy:", StringComparison.Ordinal));
        }
        finally
        {
            if (batchCallId is not null)
            {
                _ = await client.CallToolRoutedAsync(
                    "undo_action",
                    new Dictionary<string, object?> { ["callId"] = batchCallId, ["idempotencyKey"] = Key("cleanup") },
                    cancellationToken: Ct);
            }

            await SaveAsync(dev);
        }
    }

    [Fact]
    public async Task Every_write_tool_response_is_free_of_canaries()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();

        JsonElement levels = await CallJsonAsync(client, "list_levels", new());
        JsonElement[] levelItems = levels.GetProperty("data").GetProperty("items").EnumerateArray().ToArray();
        Assert.SkipUnless(
            levelItems.Select(l => l.GetProperty("name").GetString()).SequenceEqual(["B L00", "B L01", "B Roof"]),
            "Requires BIMproxy-Test-Building.rvt.");

        _ = await dev.Connection.SendRequestAsync(SetProjectInfoMethod, Json("{\"projectName\":\"" + CanaryProject + "\"}"), Ct);
        string projectAlias = await ProjectAlias.ResolveAsync(client);
        JsonElement created = await dev.Connection.SendRequestAsync(MutateLevelMethod, Json("{\"action\":\"create\",\"name\":\"Roof Canary Tower\",\"elevationMetres\":11.0}"), Ct);
        long canaryLevel = created.GetProperty("id").GetInt64();
        await SaveAsync(dev);

        try
        {
            long l01 = levelItems[1].GetProperty("element").GetProperty("id").GetInt64();
            TestWall[] walls = await ListTestWallsAsync(dev);
            long w1 = walls.Single(w => w.Mark == "B-L01-W1").Id;
            JsonElement w1Element = await CallJsonAsync(client, "get_element", new() { ["ids"] = new[] { w1 } });
            long wallTypeId = w1Element.GetProperty("data").GetProperty("elements")[0].GetProperty("typeId").GetInt64();
            JsonElement views = await CallJsonAsync(client, "list_views", new() { ["viewType"] = "FloorPlan" });
            long planId = views.GetProperty("data").GetProperty("items").EnumerateArray()
                .First(v => v.TryGetProperty("level", out JsonElement level) && level.GetProperty("id").GetInt64() == l01)
                .GetProperty("element").GetProperty("id").GetInt64();
            JsonElement doorTypes = await CallJsonAsync(client, "list_types", new() { ["category"] = "OST_Doors", ["limit"] = 50 });
            long doorTypeId = doorTypes.GetProperty("data").GetProperty("items")[0].GetProperty("element").GetProperty("id").GetInt64();

            // Dry runs answer like real writes (summary, counts, changes, element names) and leave the model as it is.
            var calls = new List<(string Tool, Dictionary<string, object?> Arguments)>
            {
                ("set_parameters", new() { ["changes"] = new object[] { new Dictionary<string, object?> { ["id"] = w1, ["parameter"] = "ALL_MODEL_INSTANCE_COMMENTS", ["value"] = projectAlias + " check" } } }),
                ("create_level", new() { ["name"] = "Leak L09", ["elevation"] = 30.0 }),
                ("modify_level", new() { ["id"] = canaryLevel, ["elevation"] = 11.5 }),
                ("create_grid", new() { ["name"] = "Leak Z", ["start"] = new[] { 0.0, -5.0 }, ["end"] = new[] { 20.0, -5.0 } }),
                ("create_wall", new() { ["points"] = new[] { new[] { 0.0, -8.0 }, new[] { 10.0, -8.0 } }, ["typeId"] = wallTypeId, ["baseLevelId"] = canaryLevel, ["height"] = 3.0 }),
                ("modify_wall", new() { ["ids"] = new[] { w1 }, ["height"] = 3.5 }),
                ("place_hosted_instance", new() { ["hostId"] = w1, ["typeId"] = doorTypeId, ["distanceAlongWall"] = 14.0 }),
                ("create_view", new() { ["kind"] = "floorPlan", ["name"] = "Leak plan", ["levelId"] = canaryLevel }),
                ("rename_view", new() { ["viewId"] = planId, ["name"] = "Leak renamed" }),
                ("duplicate_view", new() { ["viewId"] = planId }),
                ("delete_elements", new() { ["ids"] = new[] { canaryLevel }, ["confirm"] = true }),
                ("delete_level", new() { ["id"] = canaryLevel, ["confirm"] = true }),
                ("execute_batch", new() { ["operations"] = new object[] { Op("modify_level", new() { ["id"] = canaryLevel, ["name"] = "Roof Canary Tower 2" }) } }),
            };

            foreach ((string tool, Dictionary<string, object?> arguments) in calls)
            {
                arguments["dryRun"] = true;
                arguments["idempotencyKey"] = Key("leak-" + tool);
                CallToolResult result = await client.CallToolRoutedAsync(tool, arguments, cancellationToken: Ct);
                string text = Text(result);
                result.IsError.Should().NotBe(true, tool + ": " + text);
                AssertNoCanary(text, tool);
            }

            // undo_action answers about a real write: rename the canary level for real, then undo it.
            JsonElement rename = await CallJsonAsync(client, "modify_level", new() { ["id"] = canaryLevel, ["elevation"] = 11.2, ["idempotencyKey"] = Key("leak-real") });
            string renameCallId = rename.GetProperty("data").GetProperty("undo").GetProperty("callId").GetString()!;
            _ = await CallJsonAsync(client, "undo_action", new() { ["callId"] = renameCallId, ["idempotencyKey"] = Key("leak-undo") });
        }
        finally
        {
            _ = await dev.Connection.SendRequestAsync(MutateLevelMethod, Json("{\"action\":\"delete\",\"id\":" + canaryLevel.ToString(CultureInfo.InvariantCulture) + "}"), Ct);
            await SaveAsync(dev);
        }
    }

    private static System.Threading.CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Dictionary<string, object?> Op(string tool, Dictionary<string, object?> arguments) =>
        new() { ["tool"] = tool, ["arguments"] = arguments };

    private static string Key(string step) => "test-" + step + "-" + Guid.NewGuid().ToString("N");

    private static string Text(CallToolResult result) => result.Content.OfType<TextContentBlock>().Single().Text;

    private static void AssertNoCanary(string text, string? tool = null)
    {
        foreach (string fragment in CanaryFragments)
        {
            text.Should().NotContainEquivalentOf(fragment, "no AI response may contain a canary ({0})", tool ?? "response");
        }
    }

    private static async Task<JsonElement> CallJsonAsync(McpClient client, string tool, Dictionary<string, object?> arguments)
    {
        CallToolResult result = await client.CallToolRoutedAsync(tool, arguments, cancellationToken: Ct);
        string text = Text(result);
        result.IsError.Should().NotBe(true, tool + ": " + text);
        AssertNoCanary(text, tool);
        using JsonDocument document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    private static async Task<int> CountAsync(McpClient client, string category)
    {
        JsonElement result = await CallJsonAsync(client, "query_elements", new()
        {
            ["categories"] = new[] { category },
            ["fields"] = Array.Empty<string>(),
            ["limit"] = 500,
        });
        return result.GetProperty("data").GetProperty("items").GetArrayLength();
    }

    private static async Task<TestWall[]> ListTestWallsAsync(ClientSession dev)
    {
        JsonElement result = await dev.Connection.SendRequestAsync(ListTestWallsMethod, Json("{}"), Ct);
        return result.GetProperty("walls").EnumerateArray()
            .Select(w => new TestWall(
                w.GetProperty("id").GetInt64(),
                w.GetProperty("mark").GetString() ?? string.Empty,
                w.TryGetProperty("comment", out JsonElement c) ? c.GetString() ?? string.Empty : string.Empty))
            .ToArray();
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

    private sealed record TestWall(long Id, string Mark, string Comment);
}
