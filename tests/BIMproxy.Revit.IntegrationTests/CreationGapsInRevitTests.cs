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
/// Revit 2027 integration tests for the (curtain, stacked and profile-edited walls through <c>create_wall</c>, face selectors of
/// <c>place_instance</c>, mesh DirectShapes) on <c>BIMproxy-Test-Building.rvt</c>. Every write is undone, so the model ends as it started.
/// A part whose prerequisite is missing in the model is skipped with its reason; the test is skipped only when every part is.
/// </summary>
public sealed class CreationGapsInRevitTests
{
    private const int MaxMessageBytes = 16 * 1024 * 1024;
    private const string MutateLevelMethod = IpcProtocol.DevMethodPrefix + "mutateLevel";

    [Fact]
    public async Task Building_model_creates_special_walls_mesh_direct_shapes_and_refuses_bad_face_requests_then_undoes()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession devSession = await ConnectDevAsync();

        JsonElement levels = await CallSuccessAsync(client, "list_levels", new Dictionary<string, object?>());
        JsonElement[] levelItems = levels.GetProperty("data").GetProperty("items").EnumerateArray().ToArray();
        Assert.SkipUnless(
            levelItems.Select(l => l.GetProperty("name").GetString()).SequenceEqual(["B L00", "B L01", "B Roof"]),
            "Requires BIMproxy-Test-Building.rvt (levels B L00, B L01, B Roof).");
        long baseLevel = levelItems[0].GetProperty("element").GetProperty("id").GetInt64();

        JsonElement wallTypes = await CallSuccessAsync(client, "list_types", new Dictionary<string, object?> { ["category"] = "OST_Walls", ["limit"] = 200 });
        JsonElement[] wallTypeItems = wallTypes.GetProperty("data").GetProperty("items").EnumerateArray().ToArray();
        long basicType = TypeOfFamily(wallTypeItems, "Basic Wall");
        long curtainType = TypeOfFamily(wallTypeItems, "Curtain Wall");
        long stackedType = TypeOfFamily(wallTypeItems, "Stacked Wall");
        long mullionType = await FirstTypeAsync(client, "OST_CurtainWallMullions");
        long furnitureType = await FirstTypeAsync(client, "OST_Furniture");

        int wallsBefore = await CountAsync(client, "OST_Walls");
        int shapesBefore = await CountAsync(client, "OST_GenericModel");
        await SaveWorkingCopyAsync(devSession);
        var undoCallIds = new List<string>();
        var skipped = new List<string>();
        int done = 0;

        try
        {
            // 1. Curtain wall with a grid and, when the model has one, a mullion type; the dry run first.
            if (curtainType == 0)
            {
                skipped.Add("curtain wall: the model has no curtain wall type");
            }
            else
            {
                var curtain = new Dictionary<string, object?>
                {
                    ["points"] = new[] { new[] { 100.0, 100.0 }, new[] { 106.0, 100.0 } },
                    ["typeId"] = curtainType,
                    ["baseLevelId"] = baseLevel,
                    ["height"] = 3.0,
                    ["verticalGridSpacing"] = 1.5,
                    ["horizontalGridSpacing"] = 1.0,
                };
                if (mullionType != 0)
                {
                    curtain["mullionTypeId"] = mullionType;
                }

                JsonElement dry = await CallSuccessAsync(client, "create_wall", new Dictionary<string, object?>(curtain) { ["dryRun"] = true });
                dry.GetProperty("data").GetProperty("dryRun").GetBoolean().Should().BeTrue();
                (await CountAsync(client, "OST_Walls")).Should().Be(wallsBefore);

                JsonElement created = await WriteAsync(client, undoCallIds, "create_wall", curtain);
                created.GetProperty("data").GetProperty("data").GetProperty("walls").GetArrayLength().Should().Be(1);
                (await CountAsync(client, "OST_Walls")).Should().Be(wallsBefore + 1);
                done++;
            }

            // 2. Stacked wall.
            if (stackedType == 0)
            {
                skipped.Add("stacked wall: the model has no stacked wall type");
            }
            else
            {
                JsonElement stacked = await WriteAsync(client, undoCallIds, "create_wall", new()
                {
                    ["points"] = new[] { new[] { 100.0, 104.0 }, new[] { 106.0, 104.0 } },
                    ["typeId"] = stackedType,
                    ["baseLevelId"] = baseLevel,
                    ["height"] = 3.0,
                });
                stacked.GetProperty("data").GetProperty("data").GetProperty("walls").GetArrayLength().Should().Be(1);
                done++;
            }

            // 3. Profile-edited wall (a gable) on a basic type, and the refusals around it.
            if (basicType == 0)
            {
                skipped.Add("profile wall: the model has no basic wall type");
            }
            else
            {
                JsonElement gable = await WriteAsync(client, undoCallIds, "create_wall", new()
                {
                    ["points"] = new[] { new[] { 100.0, 108.0 }, new[] { 106.0, 108.0 } },
                    ["typeId"] = basicType,
                    ["baseLevelId"] = baseLevel,
                    ["profile"] = new[] { new[] { 0.0, 0.0 }, new[] { 6.0, 0.0 }, new[] { 6.0, 3.0 }, new[] { 3.0, 4.0 }, new[] { 0.0, 3.0 } },
                });
                gable.GetProperty("data").GetProperty("data").GetProperty("walls").GetArrayLength().Should().Be(1);

                CallToolResult withHeight = await CallRawAsync(client, "create_wall", new Dictionary<string, object?>
                {
                    ["points"] = new[] { new[] { 100.0, 112.0 }, new[] { 106.0, 112.0 } },
                    ["typeId"] = basicType,
                    ["baseLevelId"] = baseLevel,
                    ["height"] = 3.0,
                    ["profile"] = new[] { new[] { 0.0, 0.0 }, new[] { 6.0, 0.0 }, new[] { 3.0, 4.0 } },
                    ["idempotencyKey"] = NewKey("profile-height"),
                });
                withHeight.IsError.Should().BeTrue();

                CallToolResult gridOnBasic = await CallRawAsync(client, "create_wall", new Dictionary<string, object?>
                {
                    ["points"] = new[] { new[] { 100.0, 112.0 }, new[] { 106.0, 112.0 } },
                    ["typeId"] = basicType,
                    ["baseLevelId"] = baseLevel,
                    ["height"] = 3.0,
                    ["verticalGridSpacing"] = 1.5,
                    ["idempotencyKey"] = NewKey("grid-basic"),
                });
                gridOnBasic.IsError.Should().BeTrue();
                GetText(gridOnBasic).Should().Contain("curtain walls only");
                done++;
            }

            // 4. Face selector without a host is refused (a face-based family is not needed for this check).
            if (furnitureType == 0)
            {
                skipped.Add("face selector: the model has no furniture type");
            }
            else
            {
                CallToolResult noHost = await CallRawAsync(client, "place_instance", new Dictionary<string, object?>
                {
                    ["typeId"] = furnitureType,
                    ["point"] = new[] { 100.0, 100.0 },
                    ["levelId"] = baseLevel,
                    ["face"] = "exterior",
                    ["idempotencyKey"] = NewKey("face-nohost"),
                });
                noHost.IsError.Should().BeTrue();
                GetText(noHost).Should().Contain("'face' needs 'hostId'");
                done++;
            }

            // 5. Mesh DirectShapes: a closed tetrahedron is a solid with a volume, a single triangle is an open mesh.
            JsonElement tetra = await WriteAsync(client, undoCallIds, "create_direct_shape", new()
            {
                ["shape"] = "mesh",
                ["vertices"] = new[] { new[] { 120.0, 120.0, 0.0 }, new[] { 126.0, 120.0, 0.0 }, new[] { 120.0, 126.0, 0.0 }, new[] { 120.0, 120.0, 6.0 } },
                ["triangles"] = new[] { new[] { 0, 2, 1 }, new[] { 0, 1, 3 }, new[] { 1, 2, 3 }, new[] { 0, 3, 2 } },
            });
            JsonElement tetraData = tetra.GetProperty("data").GetProperty("data");
            tetraData.GetProperty("isSolid").GetBoolean().Should().BeTrue();
            tetraData.GetProperty("volume").GetDouble().Should().BeApproximately(36, 0.5);
            tetraData.GetProperty("triangles").GetInt32().Should().Be(4);

            JsonElement open = await WriteAsync(client, undoCallIds, "create_direct_shape", new()
            {
                ["shape"] = "mesh",
                ["vertices"] = new[] { new[] { 130.0, 120.0, 0.0 }, new[] { 134.0, 120.0, 0.0 }, new[] { 130.0, 124.0, 0.0 } },
                ["triangles"] = new[] { new[] { 0, 1, 2 } },
                ["category"] = "OST_GenericModel",
            });
            open.GetProperty("data").GetProperty("data").GetProperty("isSolid").GetBoolean().Should().BeFalse();

            CallToolResult badIndex = await CallRawAsync(client, "create_direct_shape", new Dictionary<string, object?>
            {
                ["shape"] = "mesh",
                ["vertices"] = new[] { new[] { 0.0, 0.0, 0.0 }, new[] { 1.0, 0.0, 0.0 }, new[] { 0.0, 1.0, 0.0 } },
                ["triangles"] = new[] { new[] { 0, 1, 7 } },
                ["idempotencyKey"] = NewKey("bad-index"),
            });
            badIndex.IsError.Should().BeTrue();

            CallToolResult badCategory = await CallRawAsync(client, "create_direct_shape", new Dictionary<string, object?>
            {
                ["shape"] = "mesh",
                ["vertices"] = new[] { new[] { 0.0, 0.0, 0.0 }, new[] { 1.0, 0.0, 0.0 }, new[] { 0.0, 1.0, 0.0 } },
                ["triangles"] = new[] { new[] { 0, 1, 2 } },
                ["category"] = "OST_Views",
                ["idempotencyKey"] = NewKey("bad-category"),
            });
            badCategory.IsError.Should().BeTrue();
            done++;

            // 6. Undo everything: the model is as found.
            while (undoCallIds.Count > 0)
            {
                await UndoAsync(client, undoCallIds);
            }

            (await CountAsync(client, "OST_Walls")).Should().Be(wallsBefore);
            (await CountAsync(client, "OST_GenericModel")).Should().Be(shapesBefore);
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

    private static async Task<CallToolResult> CallRawAsync(McpClient client, string tool, Dictionary<string, object?> arguments) =>
        await client.CallToolRoutedAsync(tool, arguments, cancellationToken: TestContext.Current.CancellationToken);

    private static long TypeOfFamily(JsonElement[] types, string familyName) =>
        types.FirstOrDefault(t => t.GetProperty("familyName").GetString() == familyName) is { ValueKind: JsonValueKind.Object } found
            ? found.GetProperty("element").GetProperty("id").GetInt64()
            : 0;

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
        JsonElement result = await CallSuccessAsync(client, tool, arguments);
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
