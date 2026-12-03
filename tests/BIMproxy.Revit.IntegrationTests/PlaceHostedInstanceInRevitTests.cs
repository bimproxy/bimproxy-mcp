// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Transport.Discovery;
using BIMproxy.Transport.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace BIMproxy.Revit.IntegrationTests;

/// <summary>
/// End-to-end Revit 2027 integration tests for <c>place_hosted_instance</c> on
/// <c>BIMproxy-Test-Building.rvt</c>: dry run, placing a door in the south wall, placing a window with
/// explicit sill height, placing by family/type name and 2D point with facing/hand flip, does-not-fit and
/// unsupported-type errors (with wall length, type width, and available types), and chaining
/// <c>create_wall</c> -> <c>place_hosted_instance</c> at 4 m via <c>execute_batch</c> using <c>$1.created[0].id</c>.
/// </summary>
public sealed class PlaceHostedInstanceInRevitTests
{
    private const int MaxMessageBytes = 16 * 1024 * 1024;
    private const string MutateLevelMethod = IpcProtocol.DevMethodPrefix + "mutateLevel";
    private const string ListTestWallsMethod = IpcProtocol.DevMethodPrefix + "listTestWalls";

    [Fact]
    public async Task Building_model_places_doors_windows_flips_validates_fit_and_chains_in_execute_batch()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession devSession = await ConnectDevAsync();

        JsonElement levelsResp = await CallSuccessAsync(client, "list_levels", new Dictionary<string, object?>());
        JsonElement[] levels = levelsResp.GetProperty("data").GetProperty("items").EnumerateArray().ToArray();
        JsonElement? levelL01 = levels.FirstOrDefault(l => l.GetProperty("name").GetString() == "B L01");
        Assert.SkipUnless(levelL01.Value.ValueKind == JsonValueKind.Object, "Requires BIMproxy-Test-Building.rvt (level B L01).");

        long levelL01Id = levelL01.Value.GetProperty("element").GetProperty("id").GetInt64();

        // Discover existing walls on B L01: B-L01-W1 is the 20 m south wall ((0,0) -> (20,0), with an existing template
        // door at 4 m and interior partition B-L01-W5 at 8 m), and B-L01-W4 is the 12 m west wall ((0,12) -> (0,0), empty).
        (long Id, string UniqueId, string Mark)[] existingWalls = await ListTestWallsAsync(devSession);
        long southWallId = existingWalls.Single(w => w.Mark == "B-L01-W1").Id;
        long westWallId = existingWalls.Single(w => w.Mark == "B-L01-W4").Id;

        JsonElement southMeta = await CallSuccessAsync(client, "get_element", new Dictionary<string, object?> { ["ids"] = new[] { southWallId } });
        long basicWallTypeId = southMeta.GetProperty("data").GetProperty("elements")[0].GetProperty("typeId").GetInt64();

        // Discover door and window types in the model. Prefer an unused door type when available to also exercise
        // automatic FamilySymbol.Activate() inside the transaction.
        JsonElement existingDoorsResp = await CallSuccessAsync(client, "query_elements", new Dictionary<string, object?>
        {
            ["categories"] = new[] { "OST_Doors" },
            ["limit"] = 50,
        });
        HashSet<long> usedDoorTypeIds = existingDoorsResp.GetProperty("data").GetProperty("items").EnumerateArray()
            .Select(d => d.GetProperty("typeId").GetInt64())
            .ToHashSet();

        JsonElement doorTypesResp = await CallSuccessAsync(client, "list_types", new Dictionary<string, object?>
        {
            ["category"] = "OST_Doors",
            ["limit"] = 200,
        });
        JsonElement[] doorTypes = doorTypesResp.GetProperty("data").GetProperty("items").EnumerateArray().ToArray();
        doorTypes.Should().NotBeEmpty("BIMproxy-Test-Building.rvt contains template door types");

        JsonElement chosenDoorType = doorTypes.FirstOrDefault(t => !usedDoorTypeIds.Contains(t.GetProperty("element").GetProperty("id").GetInt64()));
        if (chosenDoorType.ValueKind != JsonValueKind.Object)
        {
            chosenDoorType = doorTypes[0];
        }

        long doorTypeId = chosenDoorType.GetProperty("element").GetProperty("id").GetInt64();
        string doorFamilyName = chosenDoorType.GetProperty("familyName").GetString()!;
        string doorTypeName = chosenDoorType.GetProperty("name").GetString()!;

        JsonElement windowTypesResp = await CallSuccessAsync(client, "list_types", new Dictionary<string, object?>
        {
            ["category"] = "OST_Windows",
            ["limit"] = 200,
        });
        JsonElement[] windowTypes = windowTypesResp.GetProperty("data").GetProperty("items").EnumerateArray().ToArray();
        windowTypes.Should().NotBeEmpty("BIMproxy-Test-Building.rvt contains template window types");

        JsonElement chosenWindowType = windowTypes[0];
        long windowTypeId = chosenWindowType.GetProperty("element").GetProperty("id").GetInt64();

        var createdIdsToCleanup = new List<long>();
        await SaveWorkingCopyAsync(devSession);
        (await GetActiveDocumentIsModifiedAsync(devSession)).Should().BeFalse();

        try
        {
            // 1. Dry run of placing a door in the south wall returns full summary and leaves the model unmodified.
            JsonElement dryResp = await CallSuccessAsync(client, "place_hosted_instance", new Dictionary<string, object?>
            {
                ["hostId"] = southWallId,
                ["typeId"] = doorTypeId,
                ["distanceAlongWall"] = 12.0,
                ["dryRun"] = true,
                ["idempotencyKey"] = NewKey("dry-door"),
            });

            dryResp.GetProperty("units").GetProperty("coordinates").GetString().Should().Be("project");
            JsonElement dryWrite = dryResp.GetProperty("data");
            dryWrite.GetProperty("dryRun").GetBoolean().Should().BeTrue();
            dryWrite.GetProperty("undo").GetProperty("available").GetBoolean().Should().BeFalse();
            JsonElement dryInstance = dryWrite.GetProperty("data").GetProperty("instance");
            dryInstance.GetProperty("host").GetProperty("id").GetInt64().Should().Be(southWallId);
            dryInstance.GetProperty("level").GetProperty("id").GetInt64().Should().Be(levelL01Id);
            dryInstance.GetProperty("location").GetProperty("x").GetDouble().Should().BeApproximately(12.0, 0.02);
            (await GetActiveDocumentIsModifiedAsync(devSession)).Should().BeFalse("dryRun must roll back cleanly");

            // 2. Real placement: door in the south wall (B-L01-W1 at 12 m, clear of the existing door at 4 m and partition at 8 m).
            JsonElement doorResp = await CallSuccessAsync(client, "place_hosted_instance", new Dictionary<string, object?>
            {
                ["hostId"] = southWallId,
                ["typeId"] = doorTypeId,
                ["distanceAlongWall"] = 12.0,
                ["idempotencyKey"] = NewKey("south-door"),
            });

            AssertNoCanaryLeak(doorResp.GetRawText());
            JsonElement doorWrite = doorResp.GetProperty("data");
            doorWrite.GetProperty("dryRun").GetBoolean().Should().BeFalse();
            doorWrite.GetProperty("undo").GetProperty("available").GetBoolean().Should().BeTrue();
            string doorCallId = doorWrite.GetProperty("undo").GetProperty("callId").GetString()!;

            JsonElement placedDoor = doorWrite.GetProperty("data").GetProperty("instance");
            long placedDoorId = placedDoor.GetProperty("element").GetProperty("id").GetInt64();
            createdIdsToCleanup.Add(placedDoorId);

            placedDoor.GetProperty("category").GetProperty("builtIn").GetString().Should().Be("OST_Doors");
            placedDoor.GetProperty("typeId").GetProperty("id").GetInt64().Should().Be(doorTypeId);
            placedDoor.GetProperty("host").GetProperty("id").GetInt64().Should().Be(southWallId);
            placedDoor.GetProperty("level").GetProperty("id").GetInt64().Should().Be(levelL01Id);
            placedDoor.GetProperty("distanceAlongWall").GetDouble().Should().BeApproximately(12.0, 0.01);
            placedDoor.GetProperty("location").GetProperty("x").GetDouble().Should().BeApproximately(12.0, 0.02);
            placedDoor.GetProperty("location").GetProperty("y").GetDouble().Should().BeApproximately(0.0, 0.02);
            placedDoor.GetProperty("facingFlipped").GetBoolean().Should().BeFalse();
            placedDoor.GetProperty("handFlipped").GetBoolean().Should().BeFalse();

            _ = await CallSuccessAsync(client, "undo_action", new Dictionary<string, object?>
            {
                ["callId"] = doorCallId,
                ["idempotencyKey"] = NewKey("undo-south-door"),
            });
            _ = createdIdsToCleanup.Remove(placedDoorId);

            // 3. Place door by familyName + typeName (case-insensitive), 2D project point [x, y], with flipFacing & flipHand.
            // West wall B-L01-W4 runs from (0, 12) to (0, 0), so point [0, 8] sits 4 m from wall start.
            JsonElement flippedDoorResp = await CallSuccessAsync(client, "place_hosted_instance", new Dictionary<string, object?>
            {
                ["hostId"] = westWallId,
                ["familyName"] = doorFamilyName.ToUpperInvariant(),
                ["typeName"] = doorTypeName.ToUpperInvariant(),
                ["point"] = new[] { 0.0, 8.0 },
                ["flipFacing"] = true,
                ["flipHand"] = true,
                ["idempotencyKey"] = NewKey("west-door-flipped"),
            });

            AssertNoCanaryLeak(flippedDoorResp.GetRawText());
            JsonElement flippedWrite = flippedDoorResp.GetProperty("data");
            string flippedCallId = flippedWrite.GetProperty("undo").GetProperty("callId").GetString()!;
            JsonElement flippedDoor = flippedWrite.GetProperty("data").GetProperty("instance");
            long flippedDoorId = flippedDoor.GetProperty("element").GetProperty("id").GetInt64();
            createdIdsToCleanup.Add(flippedDoorId);

            flippedDoor.GetProperty("typeId").GetProperty("id").GetInt64().Should().Be(doorTypeId);
            flippedDoor.GetProperty("host").GetProperty("id").GetInt64().Should().Be(westWallId);
            flippedDoor.GetProperty("distanceAlongWall").GetDouble().Should().BeApproximately(4.0, 0.02);
            flippedDoor.GetProperty("location").GetProperty("x").GetDouble().Should().BeApproximately(0.0, 0.02);
            flippedDoor.GetProperty("location").GetProperty("y").GetDouble().Should().BeApproximately(8.0, 0.02);
            flippedDoor.GetProperty("facingFlipped").GetBoolean().Should().BeTrue();
            flippedDoor.GetProperty("handFlipped").GetBoolean().Should().BeTrue();

            _ = await CallSuccessAsync(client, "undo_action", new Dictionary<string, object?>
            {
                ["callId"] = flippedCallId,
                ["idempotencyKey"] = NewKey("undo-west-door-flipped"),
            });
            _ = createdIdsToCleanup.Remove(flippedDoorId);

            // 4. Window with explicit sillHeight (1.15 m) on south wall B-L01-W1 at 16 m, verified via get_parameters.
            JsonElement windowResp = await CallSuccessAsync(client, "place_hosted_instance", new Dictionary<string, object?>
            {
                ["hostId"] = southWallId,
                ["typeId"] = windowTypeId,
                ["distanceAlongWall"] = 16.0,
                ["sillHeight"] = 1.15,
                ["idempotencyKey"] = NewKey("south-window-sill"),
            });

            AssertNoCanaryLeak(windowResp.GetRawText());
            JsonElement windowWrite = windowResp.GetProperty("data");
            string windowCallId = windowWrite.GetProperty("undo").GetProperty("callId").GetString()!;
            JsonElement placedWindow = windowWrite.GetProperty("data").GetProperty("instance");
            long placedWindowId = placedWindow.GetProperty("element").GetProperty("id").GetInt64();
            createdIdsToCleanup.Add(placedWindowId);

            placedWindow.GetProperty("category").GetProperty("builtIn").GetString().Should().Be("OST_Windows");
            placedWindow.GetProperty("host").GetProperty("id").GetInt64().Should().Be(southWallId);
            placedWindow.GetProperty("level").GetProperty("id").GetInt64().Should().Be(levelL01Id);
            placedWindow.GetProperty("sillHeight").GetDouble().Should().BeApproximately(1.15, 0.005);
            placedWindow.GetProperty("location").GetProperty("x").GetDouble().Should().BeApproximately(16.0, 0.02);
            placedWindow.GetProperty("location").GetProperty("y").GetDouble().Should().BeApproximately(0.0, 0.02);

            JsonElement sillParamResp = await CallSuccessAsync(client, "get_parameters", new Dictionary<string, object?>
            {
                ["id"] = placedWindowId,
                ["parameters"] = new[] { "INSTANCE_SILL_HEIGHT_PARAM" },
            });
            sillParamResp.GetProperty("data").GetProperty("items")[0].GetProperty("value").GetDouble()
                .Should().BeApproximately(1.15, 0.005);

            _ = await CallSuccessAsync(client, "undo_action", new Dictionary<string, object?>
            {
                ["callId"] = windowCallId,
                ["idempotencyKey"] = NewKey("undo-south-window"),
            });
            _ = createdIdsToCleanup.Remove(placedWindowId);

            // 5. Window omitting sillHeight keeps family type default.
            JsonElement defaultSillResp = await CallSuccessAsync(client, "place_hosted_instance", new Dictionary<string, object?>
            {
                ["hostId"] = westWallId,
                ["typeId"] = windowTypeId,
                ["distanceAlongWall"] = 6.0,
                ["idempotencyKey"] = NewKey("west-window-default-sill"),
            });
            JsonElement defaultSillWrite = defaultSillResp.GetProperty("data");
            string defaultSillCallId = defaultSillWrite.GetProperty("undo").GetProperty("callId").GetString()!;
            long defaultSillWinId = defaultSillWrite.GetProperty("data").GetProperty("instance").GetProperty("element").GetProperty("id").GetInt64();
            createdIdsToCleanup.Add(defaultSillWinId);
            defaultSillWrite.GetProperty("data").GetProperty("instance").GetProperty("sillHeight").GetDouble().Should().BeGreaterThanOrEqualTo(0.0);

            _ = await CallSuccessAsync(client, "undo_action", new Dictionary<string, object?>
            {
                ["callId"] = defaultSillCallId,
                ["idempotencyKey"] = NewKey("undo-west-window"),
            });
            _ = createdIdsToCleanup.Remove(defaultSillWinId);

            // 6. Does-not-fit error: too close to wall start AND wider than a short 0.4 m wall.
            CallToolResult tooCloseResult = await client.CallToolRoutedAsync(
                "place_hosted_instance",
                new Dictionary<string, object?>
                {
                    ["hostId"] = southWallId,
                    ["typeId"] = doorTypeId,
                    ["distanceAlongWall"] = 0.05,
                    ["idempotencyKey"] = NewKey("too-close-end"),
                },
                cancellationToken: TestContext.Current.CancellationToken);
            tooCloseResult.IsError.Should().BeTrue();
            string tooCloseJson = GetText(tooCloseResult);
            AssertNoCanaryLeak(tooCloseJson);
            using (JsonDocument errDoc = JsonDocument.Parse(tooCloseJson))
            {
                JsonElement err = errDoc.RootElement.GetProperty("error");
                err.GetProperty("code").GetString().Should().Be("invalid_arguments");
                err.GetProperty("message").GetString().Should().Contain("20");
                err.GetProperty("details").GetProperty("wallLengthMetres").GetString().Should().NotBeNullOrWhiteSpace();
                err.GetProperty("details").GetProperty("typeWidthMetres").GetString().Should().NotBeNullOrWhiteSpace();
            }

            JsonElement shortWallResp = await CallSuccessAsync(client, "create_wall", new Dictionary<string, object?>
            {
                ["points"] = new[]
                {
                    new[] { 2.0, -3.0 },
                    new[] { 2.4, -3.0 },
                },
                ["typeId"] = basicWallTypeId,
                ["baseLevelId"] = levelL01Id,
                ["height"] = 3.2,
                ["idempotencyKey"] = NewKey("create-short-wall"),
            });
            string shortWallCallId = shortWallResp.GetProperty("data").GetProperty("undo").GetProperty("callId").GetString()!;
            long shortWallId = shortWallResp.GetProperty("data").GetProperty("data").GetProperty("walls")[0]
                .GetProperty("element").GetProperty("id").GetInt64();
            createdIdsToCleanup.Add(shortWallId);

            CallToolResult tooWideResult = await client.CallToolRoutedAsync(
                "place_hosted_instance",
                new Dictionary<string, object?>
                {
                    ["hostId"] = shortWallId,
                    ["typeId"] = doorTypeId,
                    ["distanceAlongWall"] = 0.2,
                    ["idempotencyKey"] = NewKey("too-wide-for-wall"),
                },
                cancellationToken: TestContext.Current.CancellationToken);
            tooWideResult.IsError.Should().BeTrue();
            string tooWideJson = GetText(tooWideResult);
            AssertNoCanaryLeak(tooWideJson);
            using (JsonDocument errDoc = JsonDocument.Parse(tooWideJson))
            {
                JsonElement err = errDoc.RootElement.GetProperty("error");
                err.GetProperty("code").GetString().Should().Be("invalid_arguments");
                err.GetProperty("message").GetString().Should().Contain("0.4");
                err.GetProperty("details").GetProperty("wallLengthMetres").GetString().Should().Be("0.4");
                err.GetProperty("details").GetProperty("typeWidthMetres").GetString().Should().NotBeNullOrWhiteSpace();
            }

            _ = await CallSuccessAsync(client, "undo_action", new Dictionary<string, object?>
            {
                ["callId"] = shortWallCallId,
                ["idempotencyKey"] = NewKey("undo-short-wall"),
            });
            _ = createdIdsToCleanup.Remove(shortWallId);

            // 7. Wrong-category / unknown type returns invalid_arguments listing available door and window types.
            CallToolResult wrongTypeResult = await client.CallToolRoutedAsync(
                "place_hosted_instance",
                new Dictionary<string, object?>
                {
                    ["hostId"] = southWallId,
                    ["typeId"] = basicWallTypeId,
                    ["distanceAlongWall"] = 12.0,
                    ["idempotencyKey"] = NewKey("wrong-type-category"),
                },
                cancellationToken: TestContext.Current.CancellationToken);
            wrongTypeResult.IsError.Should().BeTrue();
            string wrongTypeJson = GetText(wrongTypeResult);
            AssertNoCanaryLeak(wrongTypeJson);
            using (JsonDocument errDoc = JsonDocument.Parse(wrongTypeJson))
            {
                JsonElement err = errDoc.RootElement.GetProperty("error");
                err.GetProperty("code").GetString().Should().Be("invalid_arguments");
                err.GetProperty("details").GetProperty("availableTypes").GetString().Should().Contain(doorTypeName);
            }

            // 8. execute_batch: create a south-facing wall then place a door in it at 4 m with $1.created[0].id, then undo.
            int wallCountBeforeBatch = (await ListTestWallsAsync(devSession)).Length;
            JsonElement batchResp = await CallSuccessAsync(client, "execute_batch", new Dictionary<string, object?>
            {
                ["operations"] = new object[]
                {
                    new Dictionary<string, object?>
                    {
                        ["tool"] = "create_wall",
                        ["arguments"] = new Dictionary<string, object?>
                        {
                            ["points"] = new[]
                            {
                                new[] { 0.0, -4.0 },
                                new[] { 10.0, -4.0 },
                            },
                            ["typeId"] = basicWallTypeId,
                            ["baseLevelId"] = levelL01Id,
                            ["height"] = 3.2,
                        },
                    },
                    new Dictionary<string, object?>
                    {
                        ["tool"] = "place_hosted_instance",
                        ["arguments"] = new Dictionary<string, object?>
                        {
                            ["hostId"] = "$1.created[0].id",
                            ["typeId"] = doorTypeId,
                            ["distanceAlongWall"] = 4.0,
                        },
                    },
                },
                ["idempotencyKey"] = NewKey("batch-wall-and-door"),
            });

            AssertNoCanaryLeak(batchResp.GetRawText());
            JsonElement batchWrite = batchResp.GetProperty("data");
            batchWrite.GetProperty("dryRun").GetBoolean().Should().BeFalse();
            batchWrite.GetProperty("undo").GetProperty("available").GetBoolean().Should().BeTrue();
            string batchCallId = batchWrite.GetProperty("undo").GetProperty("callId").GetString()!;

            JsonElement[] batchSteps = batchWrite.GetProperty("data").GetProperty("steps").EnumerateArray().ToArray();
            batchSteps.Should().HaveCount(2);
            batchSteps[0].GetProperty("tool").GetString().Should().Be("create_wall");
            batchSteps[1].GetProperty("tool").GetString().Should().Be("place_hosted_instance");

            long batchWallId = batchSteps[0].GetProperty("created")[0].GetProperty("id").GetInt64();
            long batchDoorId = batchSteps[1].GetProperty("created")[0].GetProperty("id").GetInt64();
            createdIdsToCleanup.Add(batchWallId);
            createdIdsToCleanup.Add(batchDoorId);

            // Verify the door was actually created and hosted on the batch wall.
            JsonElement batchDoorMeta = await CallSuccessAsync(client, "get_element", new Dictionary<string, object?>
            {
                ["ids"] = new[] { batchDoorId },
            });
            batchDoorMeta.GetProperty("data").GetProperty("elements")[0].GetProperty("category").GetProperty("builtIn")
                .GetString().Should().Be("OST_Doors");

            // Single undo_action removes both the batch wall and its hosted door cleanly.
            _ = await CallSuccessAsync(client, "undo_action", new Dictionary<string, object?>
            {
                ["callId"] = batchCallId,
                ["idempotencyKey"] = NewKey("undo-batch-wall-and-door"),
            });
            _ = createdIdsToCleanup.Remove(batchWallId);
            _ = createdIdsToCleanup.Remove(batchDoorId);

            (await ListTestWallsAsync(devSession)).Length.Should().Be(wallCountBeforeBatch);
        }
        finally
        {
            if (createdIdsToCleanup.Count > 0)
            {
                _ = await client.CallToolRoutedAsync(
                    "delete_elements",
                    new Dictionary<string, object?>
                    {
                        ["ids"] = createdIdsToCleanup.Distinct().ToArray(),
                        ["confirm"] = true,
                        ["idempotencyKey"] = NewKey("cleanup"),
                    },
                    cancellationToken: TestContext.Current.CancellationToken);
            }

            await SaveWorkingCopyAsync(devSession);
        }
    }

    private static string NewKey(string prefix) => "test-" + prefix + "-" + Guid.NewGuid().ToString("N");

    private static string GetText(CallToolResult result) =>
        result.Content.OfType<TextContentBlock>().Single().Text;

    private static void AssertNoCanaryLeak(string rawJson) =>
        rawJson.Should().NotContainEquivalentOf("Canary").And.NotContainEquivalentOf("Canari");

    private static async Task<JsonElement> CallSuccessAsync(McpClient client, string tool, Dictionary<string, object?> arguments)
    {
        CallToolResult result = await client.CallToolRoutedAsync(tool, arguments, cancellationToken: TestContext.Current.CancellationToken);
        string text = GetText(result);
        result.IsError.Should().NotBe(true, text);
        using JsonDocument document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    private static async Task<bool> GetActiveDocumentIsModifiedAsync(ClientSession session)
    {
        JsonElement raw = await session.Connection.SendRequestAsync(IpcProtocol.HostStatusMethod, ParseJson("{}"), TestContext.Current.CancellationToken);
        HostStatusResult status = raw.Deserialize(ContractsJsonContext.Default.HostStatusResult)!;
        return status.Documents.Single(d => d.IsActive).IsModified;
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
}
