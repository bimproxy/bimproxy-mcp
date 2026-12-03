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
/// Revit 2027 integration tests for the write pipeline hardening of the foundation audit
/// on <c>BIMproxy-Test-Building.rvt</c>: undo cascade refusal, batch risk and undo,
/// undo of an unset parameter, and the cumulative deletion threshold. Every test removes what it created.
/// Not covered here: stale token after close and reopen (needs a document reopen), audit journal alias of the document title
/// (the development hooks do not expose the title column of the journal).
/// </summary>
public sealed class AuditHardeningInRevitTests
{
    private const int MaxMessageBytes = 16 * 1024 * 1024;
    private const string MutateLevelMethod = IpcProtocol.DevMethodPrefix + "mutateLevel";
    private const string ListTestWallsMethod = IpcProtocol.DevMethodPrefix + "listTestWalls";
    private const string ResetWriteWindowMethod = IpcProtocol.DevMethodPrefix + "resetWriteWindow";

    [Fact]
    public async Task Undo_of_a_wall_with_a_hosted_door_is_refused_as_cascade_then_door_and_wall_undo_cleanly()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        Fixture fx = await ResolveFixtureAsync(client, dev);
        int wallCountBefore = (await ListTestWallsAsync(dev)).Length;
        var cleanup = new List<long>();
        await SaveWorkingCopyAsync(dev);

        try
        {
            JsonElement wallResp = await CallSuccessAsync(client, "create_wall", new Dictionary<string, object?>
            {
                ["points"] = new[] { new[] { 100.0, 100.0 }, new[] { 110.0, 100.0 } },
                ["typeId"] = fx.WallTypeId,
                ["baseLevelId"] = fx.LevelId,
                ["height"] = 3.2,
                ["idempotencyKey"] = NewKey("wall"),
            });
            string wallCallId = UndoCallId(wallResp);
            long wallId = wallResp.GetProperty("data").GetProperty("data").GetProperty("walls")[0]
                .GetProperty("element").GetProperty("id").GetInt64();
            cleanup.Add(wallId);

            JsonElement doorResp = await CallSuccessAsync(client, "place_hosted_instance", new Dictionary<string, object?>
            {
                ["hostId"] = wallId,
                ["typeId"] = fx.DoorTypeId,
                ["distanceAlongWall"] = 4.0,
                ["idempotencyKey"] = NewKey("door"),
            });
            string doorCallId = UndoCallId(doorResp);
            long doorId = doorResp.GetProperty("data").GetProperty("data").GetProperty("instance")
                .GetProperty("element").GetProperty("id").GetInt64();
            cleanup.Add(doorId);

            // The wall's own undo would also delete the door it did not create: refused before any deletion.
            CallToolResult refused = await client.CallToolRoutedAsync(
                "undo_action",
                new Dictionary<string, object?> { ["callId"] = wallCallId, ["idempotencyKey"] = NewKey("undo-wall-early") },
                cancellationToken: TestContext.Current.CancellationToken);
            refused.IsError.Should().BeTrue();
            string refusedText = GetText(refused);
            refusedText.Should().Contain("undo_conflict");

            // The door placement modified the wall, so the conflict is found as modified_after_action before the cascade count
            // (dependents_outside_record) is needed; either way the refusal happens before any deletion.
            refusedText.Should().MatchRegex("modified_after_action|dependents_outside_record");

            JsonElement stillThere = await CallSuccessAsync(client, "get_element", new Dictionary<string, object?>
            {
                ["ids"] = new[] { wallId, doorId },
            });
            stillThere.GetProperty("data").GetProperty("elements").GetArrayLength().Should().Be(2);

            // Door first, then the wall: both clean.
            _ = await CallSuccessAsync(client, "undo_action", new Dictionary<string, object?>
            {
                ["callId"] = doorCallId,
                ["idempotencyKey"] = NewKey("undo-door"),
            });
            _ = cleanup.Remove(doorId);

            _ = await CallSuccessAsync(client, "undo_action", new Dictionary<string, object?>
            {
                ["callId"] = wallCallId,
                ["idempotencyKey"] = NewKey("undo-wall"),
            });
            _ = cleanup.Remove(wallId);

            (await ListTestWallsAsync(dev)).Length.Should().Be(wallCountBefore);
        }
        finally
        {
            await CleanupAsync(client, dev, cleanup);
        }
    }

    [Fact]
    public async Task Batch_with_a_create_and_a_delete_reports_destructive_risk_and_no_automatic_undo()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        Fixture fx = await ResolveFixtureAsync(client, dev);
        int wallCountBefore = (await ListTestWallsAsync(dev)).Length;
        var cleanup = new List<long>();
        await SaveWorkingCopyAsync(dev);

        try
        {
            // Wall X is created on its own; the batch creates wall A and deletes X.
            JsonElement xResp = await CallSuccessAsync(client, "create_wall", new Dictionary<string, object?>
            {
                ["points"] = new[] { new[] { 120.0, 100.0 }, new[] { 130.0, 100.0 } },
                ["typeId"] = fx.WallTypeId,
                ["baseLevelId"] = fx.LevelId,
                ["height"] = 3.2,
                ["idempotencyKey"] = NewKey("wall-x"),
            });
            long xId = xResp.GetProperty("data").GetProperty("data").GetProperty("walls")[0]
                .GetProperty("element").GetProperty("id").GetInt64();
            cleanup.Add(xId);

            JsonElement batch = await CallSuccessAsync(client, "execute_batch", new Dictionary<string, object?>
            {
                ["operations"] = new object[]
                {
                    new Dictionary<string, object?>
                    {
                        ["tool"] = "create_wall",
                        ["arguments"] = new Dictionary<string, object?>
                        {
                            ["points"] = new[] { new[] { 140.0, 100.0 }, new[] { 150.0, 100.0 } },
                            ["typeId"] = fx.WallTypeId,
                            ["baseLevelId"] = fx.LevelId,
                            ["height"] = 3.2,
                        },
                    },
                    new Dictionary<string, object?>
                    {
                        ["tool"] = "delete_elements",
                        ["arguments"] = new Dictionary<string, object?> { ["ids"] = new[] { xId } },
                    },
                },
                ["idempotencyKey"] = NewKey("batch-create-delete"),
            });

            JsonElement write = batch.GetProperty("data");
            JsonElement[] steps = write.GetProperty("data").GetProperty("steps").EnumerateArray().ToArray();
            steps.Should().HaveCount(2);
            long aId = steps[0].GetProperty("created")[0].GetProperty("id").GetInt64();
            cleanup.Add(aId);
            _ = cleanup.Remove(xId);

            // The batch took the destructive risk of its delete step and reports that its deletion cannot be undone.
            write.GetProperty("effectiveRisk").GetString().Should().Be("destructive");
            JsonElement undo = write.GetProperty("undo");
            undo.GetProperty("available").GetBoolean().Should().BeFalse();
            undo.GetProperty("reason").GetString().Should().Contain("Ctrl+Z");

            (await ListTestWallsAsync(dev)).Length.Should().Be(wallCountBefore + 1, "wall A was created and wall X deleted");
        }
        finally
        {
            await CleanupAsync(client, dev, cleanup);
        }
    }

    [Fact]
    public async Task Batch_that_creates_and_deletes_the_same_element_leaves_the_model_unchanged_and_undo_is_consistent()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        Fixture fx = await ResolveFixtureAsync(client, dev);
        int wallCountBefore = (await ListTestWallsAsync(dev)).Length;
        await SaveWorkingCopyAsync(dev);

        try
        {
            JsonElement batch = await CallSuccessAsync(client, "execute_batch", new Dictionary<string, object?>
            {
                ["operations"] = new object[]
                {
                    new Dictionary<string, object?>
                    {
                        ["tool"] = "create_wall",
                        ["arguments"] = new Dictionary<string, object?>
                        {
                            ["points"] = new[] { new[] { 160.0, 100.0 }, new[] { 170.0, 100.0 } },
                            ["typeId"] = fx.WallTypeId,
                            ["baseLevelId"] = fx.LevelId,
                            ["height"] = 3.2,
                        },
                    },
                    new Dictionary<string, object?>
                    {
                        ["tool"] = "delete_elements",
                        ["arguments"] = new Dictionary<string, object?> { ["ids"] = new[] { "$1.created[0].id" } },
                    },
                },
                ["idempotencyKey"] = NewKey("batch-self-delete"),
            });

            JsonElement write = batch.GetProperty("data");
            (await ListTestWallsAsync(dev)).Length.Should().Be(wallCountBefore, "the wall was created then deleted in the same batch");
            write.GetProperty("effectiveRisk").GetString().Should().Be("destructive");

            // Whatever the undo availability is, it must be consistent: available means undo_action succeeds and nothing is left.
            JsonElement undo = write.GetProperty("undo");
            if (undo.GetProperty("available").GetBoolean())
            {
                _ = await CallSuccessAsync(client, "undo_action", new Dictionary<string, object?>
                {
                    ["callId"] = undo.GetProperty("callId").GetString(),
                    ["idempotencyKey"] = NewKey("undo-self-delete"),
                });
            }
            else
            {
                undo.GetProperty("reason").GetString().Should().NotBeNullOrWhiteSpace();
            }

            (await ListTestWallsAsync(dev)).Length.Should().Be(wallCountBefore);
        }
        finally
        {
            await SaveWorkingCopyAsync(dev);
        }
    }

    [Fact]
    public async Task Text_parameter_that_was_unset_returns_to_unset_after_undo()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        Fixture fx = await ResolveFixtureAsync(client, dev);
        int wallCountBefore = (await ListTestWallsAsync(dev)).Length;
        var cleanup = new List<long>();
        await SaveWorkingCopyAsync(dev);

        try
        {
            JsonElement wallResp = await CallSuccessAsync(client, "create_wall", new Dictionary<string, object?>
            {
                ["points"] = new[] { new[] { 180.0, 100.0 }, new[] { 190.0, 100.0 } },
                ["typeId"] = fx.WallTypeId,
                ["baseLevelId"] = fx.LevelId,
                ["height"] = 3.2,
                ["idempotencyKey"] = NewKey("wall-param"),
            });
            string wallCallId = UndoCallId(wallResp);
            long wallId = wallResp.GetProperty("data").GetProperty("data").GetProperty("walls")[0]
                .GetProperty("element").GetProperty("id").GetInt64();
            cleanup.Add(wallId);

            IsUnsetOrEmpty(await ReadCommentAsync(client, wallId)).Should().BeTrue("a new wall has no comment");

            JsonElement setResp = await CallSuccessAsync(client, "set_parameters", new Dictionary<string, object?>
            {
                ["changes"] = new object[]
                {
                    new Dictionary<string, object?>
                    {
                        ["id"] = wallId,
                        ["parameter"] = "ALL_MODEL_INSTANCE_COMMENTS",
                        ["value"] = "audit hardening probe",
                    },
                },
                ["idempotencyKey"] = NewKey("set-comment"),
            });
            string setCallId = UndoCallId(setResp);
            (await ReadCommentAsync(client, wallId)).GetString().Should().Be("audit hardening probe");

            JsonElement undoResp = await CallSuccessAsync(client, "undo_action", new Dictionary<string, object?>
            {
                ["callId"] = setCallId,
                ["idempotencyKey"] = NewKey("undo-comment"),
            });
            undoResp.GetRawText().Should().NotContain("undo_partial");
            IsUnsetOrEmpty(await ReadCommentAsync(client, wallId)).Should().BeTrue("undo restores the unset state");

            _ = await CallSuccessAsync(client, "undo_action", new Dictionary<string, object?>
            {
                ["callId"] = wallCallId,
                ["idempotencyKey"] = NewKey("undo-wall-param"),
            });
            _ = cleanup.Remove(wallId);
            (await ListTestWallsAsync(dev)).Length.Should().Be(wallCountBefore);
        }
        finally
        {
            await CleanupAsync(client, dev, cleanup);
        }
    }

    [Fact]
    public async Task Several_small_deletions_trip_confirmation_once_the_window_total_exceeds_the_threshold()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        Fixture fx = await ResolveFixtureAsync(client, dev);
        int wallCountBefore = (await ListTestWallsAsync(dev)).Length;
        var remaining = new List<long>();
        await SaveWorkingCopyAsync(dev);

        try
        {
            // 59 walls along a zigzag far from the model: no dependents, no sensitive kinds, so only the count matters.
            double[][] points = Enumerable.Range(0, 60)
                .Select(i => new[] { 300.0 + (i * 2.0), 200.0 + ((i % 2) * 2.0) })
                .ToArray();
            JsonElement wallsResp = await CallSuccessAsync(client, "create_wall", new Dictionary<string, object?>
            {
                ["points"] = points,
                ["typeId"] = fx.WallTypeId,
                ["baseLevelId"] = fx.LevelId,
                ["height"] = 3.2,
                ["idempotencyKey"] = NewKey("many-walls"),
            });
            long[] wallIds = wallsResp.GetProperty("data").GetProperty("data").GetProperty("walls").EnumerateArray()
                .Select(w => w.GetProperty("element").GetProperty("id").GetInt64())
                .ToArray();
            wallIds.Length.Should().BeGreaterThan(55);
            remaining.AddRange(wallIds);

            // The default delete threshold is 50: ten calls of nine walls must be refused once the window total passes it.
            int trippedAt = 0;
            string? trippedText = null;
            for (int call = 1; call <= 6; call++)
            {
                long[] batch = remaining.Take(9).ToArray();
                CallToolResult result = await client.CallToolRoutedAsync(
                    "delete_elements",
                    new Dictionary<string, object?> { ["ids"] = batch, ["idempotencyKey"] = NewKey("small-delete-" + call) },
                    cancellationToken: TestContext.Current.CancellationToken);
                if (result.IsError == true)
                {
                    trippedAt = call;
                    trippedText = GetText(result);
                    break;
                }

                foreach (long id in batch)
                {
                    _ = remaining.Remove(id);
                }
            }

            trippedAt.Should().BeGreaterThan(1, "the first small call is below the threshold on its own");
            trippedText.Should().NotBeNull("the cumulative total of the window must trip the confirmation");
            using JsonDocument doc = JsonDocument.Parse(trippedText!);
            JsonElement error = doc.RootElement.GetProperty("error");
            error.GetProperty("code").GetString().Should().Be("confirmation_required");
            error.GetProperty("details").TryGetProperty("planFingerprint", out _).Should().BeTrue();
            error.GetProperty("details").GetProperty("cumulativeDeleteCount").GetString()
                .Should().NotBeNull().And.NotBe("0");
        }
        finally
        {
            await CleanupAsync(client, dev, remaining);
        }

        (await ListTestWallsAsync(dev)).Length.Should().Be(wallCountBefore);
    }

    private static bool IsUnsetOrEmpty(JsonElement value) =>
        value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null
        || (value.ValueKind == JsonValueKind.String && string.IsNullOrEmpty(value.GetString()));

    private static async Task<JsonElement> ReadCommentAsync(McpClient client, long wallId)
    {
        JsonElement resp = await CallSuccessAsync(client, "get_parameters", new Dictionary<string, object?>
        {
            ["id"] = wallId,
            ["parameters"] = new[] { "ALL_MODEL_INSTANCE_COMMENTS" },
        });
        JsonElement item = resp.GetProperty("data").GetProperty("items")[0];
        return item.TryGetProperty("value", out JsonElement value) ? value.Clone() : default;
    }

    private static string UndoCallId(JsonElement response) =>
        response.GetProperty("data").GetProperty("undo").GetProperty("callId").GetString()!;

    private static async Task<Fixture> ResolveFixtureAsync(McpClient client, ClientSession dev)
    {
        // The cumulative window is in memory: start every test (and leave the next one) with an empty one.
        _ = await dev.Connection.SendRequestAsync(ResetWriteWindowMethod, ParseJson("{}"), TestContext.Current.CancellationToken);
        JsonElement levels = await CallSuccessAsync(client, "list_levels", new Dictionary<string, object?>());
        JsonElement? l01 = levels.GetProperty("data").GetProperty("items").EnumerateArray()
            .Where(l => l.GetProperty("name").GetString() == "B L01")
            .Cast<JsonElement?>()
            .FirstOrDefault();
        Assert.SkipUnless(l01.HasValue, "Requires BIMproxy-Test-Building.rvt (level B L01).");

        long levelId = l01!.Value.GetProperty("element").GetProperty("id").GetInt64();
        (long Id, string UniqueId, string Mark)[] walls = await ListTestWallsAsync(dev);
        long w1 = walls.Single(w => w.Mark == "B-L01-W1").Id;
        JsonElement meta = await CallSuccessAsync(client, "get_element", new Dictionary<string, object?> { ["ids"] = new[] { w1 } });
        long wallTypeId = meta.GetProperty("data").GetProperty("elements")[0].GetProperty("typeId").GetInt64();

        JsonElement doorTypes = await CallSuccessAsync(client, "list_types", new Dictionary<string, object?>
        {
            ["category"] = "OST_Doors",
            ["limit"] = 50,
        });
        long doorTypeId = doorTypes.GetProperty("data").GetProperty("items")[0].GetProperty("element").GetProperty("id").GetInt64();
        return new Fixture(levelId, wallTypeId, doorTypeId);
    }

    private static async Task CleanupAsync(McpClient client, ClientSession dev, List<long> ids)
    {
        if (ids.Count > 0)
        {
            _ = await client.CallToolRoutedAsync(
                "delete_elements",
                new Dictionary<string, object?>
                {
                    ["ids"] = ids.Distinct().ToArray(),
                    ["confirm"] = true,
                    ["idempotencyKey"] = NewKey("cleanup"),
                },
                cancellationToken: TestContext.Current.CancellationToken);
        }

        _ = await dev.Connection.SendRequestAsync(ResetWriteWindowMethod, ParseJson("{}"), TestContext.Current.CancellationToken);
        await SaveWorkingCopyAsync(dev);
    }

    private static string NewKey(string prefix) => "audit-" + prefix + "-" + Guid.NewGuid().ToString("N");

    private static string GetText(CallToolResult result) =>
        result.Content.OfType<TextContentBlock>().Single().Text;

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

    private static async Task<(long Id, string UniqueId, string Mark)[]> ListTestWallsAsync(ClientSession session)
    {
        JsonElement result = await session.Connection.SendRequestAsync(ListTestWallsMethod, ParseJson("{}"), TestContext.Current.CancellationToken);
        return result.GetProperty("walls")
            .EnumerateArray()
            .Select(w => (
                w.GetProperty("id").GetInt64(),
                w.GetProperty("uniqueId").GetString()!,
                w.GetProperty("mark").GetString()!))
            .ToArray();
    }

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

    private sealed record Fixture(long LevelId, long WallTypeId, long DoorTypeId);
}
