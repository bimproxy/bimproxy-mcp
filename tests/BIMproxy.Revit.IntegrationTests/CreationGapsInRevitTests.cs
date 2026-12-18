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
/// Revit 2027 integration tests for the (curtain, stacked and profile-edited walls through <c>create_wall</c>, face selectors of
/// <c>place_instance</c>, mesh DirectShapes) on <c>BIMproxy-Test-Building.rvt</c>. Every write is undone, so the model ends as it started.
/// A part whose prerequisite is missing in the model is skipped with its reason; the test is skipped only when every part is.
/// </summary>
public sealed class CreationGapsInRevitTests
{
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

        (long basicType, long curtainType, long stackedType) = await WallTypesByKindAsync(devSession);
        basicType.Should().NotBe(0, "the model must hold a basic wall type");
        curtainType.Should().NotBe(0, "the model must hold a curtain wall type");
        stackedType.Should().NotBe(0, "the model must hold a stacked wall type");
        long mullionType = await FirstTypeAsync(client, "OST_CurtainWallMullions");

        int wallsBefore = await CountAsync(client, "OST_Walls");
        int shapesBefore = await CountAsync(client, "OST_GenericModel");
        await SaveWorkingCopyAsync(devSession);
        var undoCallIds = new List<string>();
        var confirmedUndos = new HashSet<string>();
        var skipped = new List<string>();
        int done = 0;

        try
        {
            // 1. Curtain wall with a grid and, when the model has one, a mullion type; the dry run first.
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
                GetText(withHeight).Should().Contain("'profile' defines the wall outline");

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

            // 4. Face-based placement: a family made from the face-based template is placed on the top face of a floor made here;
            // without a host the 'face' selector is refused.
            long? faceType = await FamilyInputs.FromTemplateAsync(client, devSession, undoCallIds, confirmedUndos, skipped, "face-based placement", "Metric Generic Model face based.rft");
            if (faceType is { } faceBased)
            {
                CallToolResult noHost = await CallRawAsync(client, "place_instance", new Dictionary<string, object?>
                {
                    ["typeId"] = faceBased,
                    ["point"] = new[] { 100.0, 100.0 },
                    ["levelId"] = baseLevel,
                    ["face"] = "exterior",
                    ["idempotencyKey"] = NewKey("face-nohost"),
                });
                noHost.IsError.Should().BeTrue();
                GetText(noHost).Should().Contain("'face' needs 'hostId'");

                JsonElement floor = await WriteAsync(client, undoCallIds, "create_floor", new()
                {
                    ["levelId"] = baseLevel,
                    ["outline"] = new[] { new[] { 200.0, 200.0 }, new[] { 206.0, 200.0 }, new[] { 206.0, 206.0 }, new[] { 200.0, 206.0 } },
                });
                long floorId = floor.GetProperty("data").GetProperty("data").GetProperty("element").GetProperty("id").GetInt64();
                var placement = new Dictionary<string, object?>
                {
                    ["typeId"] = faceBased,
                    ["point"] = new[] { 203.0, 203.0 },
                    ["levelId"] = baseLevel,
                    ["hostId"] = floorId,
                    ["face"] = "top",
                };

                JsonElement dryPlacement = await CallSuccessAsync(client, "place_instance", new Dictionary<string, object?>(placement) { ["dryRun"] = true });
                dryPlacement.GetProperty("data").GetProperty("dryRun").GetBoolean().Should().BeTrue();

                JsonElement placed = await WriteAsync(client, undoCallIds, "place_instance", placement);
                JsonElement placedData = placed.GetProperty("data").GetProperty("data");
                placedData.GetProperty("instance").GetProperty("id").GetInt64().Should().BeGreaterThan(0);
                placedData.GetProperty("host").GetProperty("id").GetInt64().Should().Be(floorId);
                placedData.GetProperty("face").GetString().Should().Be("top");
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
                await UndoAsync(client, undoCallIds, confirmedUndos);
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
                    new Dictionary<string, object?> { ["callId"] = undoCallIds[i], ["confirm"] = confirmedUndos.Contains(undoCallIds[i]), ["idempotencyKey"] = NewKey("cleanup-" + i) },
                    cancellationToken: TestContext.Current.CancellationToken);
            }

            await SaveWorkingCopyAsync(devSession);
        }

        // A part that could not run is reported as a skip, never hidden in a pass.
        Assert.SkipWhen(skipped.Count > 0, (done == 0 ? "Nothing could run: " : "Not verified: ") + string.Join("; ", skipped));
    }

    [Fact]
    public async Task Building_model_creates_profile_walls_direct_and_in_a_batch_and_names_the_failing_step()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession devSession = await ConnectDevAsync();

        JsonElement levels = await CallSuccessAsync(client, "list_levels", new Dictionary<string, object?>());
        JsonElement[] levelItems = levels.GetProperty("data").GetProperty("items").EnumerateArray().ToArray();
        Assert.SkipUnless(
            levelItems.Select(l => l.GetProperty("name").GetString()).SequenceEqual(["B L00", "B L01", "B Roof"]),
            "Requires BIMproxy-Test-Building.rvt (levels B L00, B L01, B Roof).");
        long baseLevel = levelItems[0].GetProperty("element").GetProperty("id").GetInt64();

        (long basicType, _, _) = await WallTypesByKindAsync(devSession);
        basicType.Should().NotBe(0, "the model must hold a basic wall type");

        int wallsBefore = await CountAsync(client, "OST_Walls");
        await SaveWorkingCopyAsync(devSession);
        var undoCallIds = new List<string>();

        try
        {
            // Direct: the dry run leaves nothing, then the real call gives one wall whose outline is the gable.
            var gable = new Dictionary<string, object?>
            {
                ["points"] = new[] { new[] { 130.0, 130.0 }, new[] { 136.0, 130.0 } },
                ["typeId"] = basicType,
                ["baseLevelId"] = baseLevel,
                ["profile"] = new[] { new[] { 0.0, 0.0 }, new[] { 6.0, 0.0 }, new[] { 6.0, 3.0 }, new[] { 3.0, 4.0 }, new[] { 0.0, 3.0 } },
            };
            JsonElement dry = await CallSuccessAsync(client, "create_wall", new Dictionary<string, object?>(gable) { ["dryRun"] = true });
            dry.GetProperty("data").GetProperty("dryRun").GetBoolean().Should().BeTrue();
            (await CountAsync(client, "OST_Walls")).Should().Be(wallsBefore);

            JsonElement created = await WriteAsync(client, undoCallIds, "create_wall", gable);
            JsonElement[] walls = created.GetProperty("data").GetProperty("data").GetProperty("walls").EnumerateArray().ToArray();
            walls.Should().HaveCount(1);
            (await CountAsync(client, "OST_Walls")).Should().Be(wallsBefore + 1);
            (await HeightOfBoxAsync(client, walls[0].GetProperty("element").GetProperty("id").GetInt64())).Should().BeApproximately(4.0, 0.05);

            // Batch of the field report: alone (dry run, then real), then after two plain walls; each real run is one undo.
            var fieldProfile = new Dictionary<string, object?>
            {
                ["points"] = new[] { new[] { 150.0, 150.0 }, new[] { 160.27, 150.0 } },
                ["baseLevelId"] = baseLevel,
                ["typeId"] = basicType,
                ["profile"] = new[] { new[] { 0.0, 0.0 }, new[] { 10.27, 0.0 }, new[] { 10.27, 3.6558 }, new[] { 4.03, 3.0 }, new[] { 3.73, 3.0 }, new[] { 0.0, 3.3263 } },
            };
            JsonElement batchDry = await CallSuccessAsync(client, "execute_batch", new Dictionary<string, object?>
            {
                ["operations"] = new object[] { Step("create_wall", fieldProfile) },
                ["dryRun"] = true,
            });
            batchDry.GetProperty("data").GetProperty("dryRun").GetBoolean().Should().BeTrue();
            (await CountAsync(client, "OST_Walls")).Should().Be(wallsBefore + 1);

            _ = await WriteAsync(client, undoCallIds, "execute_batch", new() { ["operations"] = new object[] { Step("create_wall", fieldProfile) } });
            (await CountAsync(client, "OST_Walls")).Should().Be(wallsBefore + 2);
            await UndoAsync(client, undoCallIds);
            (await CountAsync(client, "OST_Walls")).Should().Be(wallsBefore + 1);

            Dictionary<string, object?> Plain(double y) => new()
            {
                ["points"] = new[] { new[] { 170.0, y }, new[] { 176.0, y } },
                ["typeId"] = basicType,
                ["baseLevelId"] = baseLevel,
                ["height"] = 3.0,
            };
            _ = await WriteAsync(client, undoCallIds, "execute_batch", new()
            {
                ["operations"] = new object[] { Step("create_wall", Plain(170.0)), Step("create_wall", Plain(174.0)), Step("create_wall", fieldProfile) },
            });
            (await CountAsync(client, "OST_Walls")).Should().Be(wallsBefore + 4);
            await UndoAsync(client, undoCallIds);
            (await CountAsync(client, "OST_Walls")).Should().Be(wallsBefore + 1);

            // A failing second step: nothing is left and the error names step 2 and its tool.
            Dictionary<string, object?> unknownType = Plain(178.0);
            unknownType["typeId"] = 987654321L;
            CallToolResult failed = await CallRawAsync(client, "execute_batch", new Dictionary<string, object?>
            {
                ["operations"] = new object[] { Step("create_wall", Plain(170.0)), Step("create_wall", unknownType) },
                ["idempotencyKey"] = NewKey("batch-fail"),
            });
            failed.IsError.Should().BeTrue();
            JsonElement error = Parse(GetText(failed)).GetProperty("error");
            error.GetProperty("message").GetString().Should().StartWith("Step 2 (create_wall)");
            error.GetProperty("details").GetProperty("step").GetString().Should().Be("2");
            error.GetProperty("details").GetProperty("tool").GetString().Should().Be("create_wall");
            (await CountAsync(client, "OST_Walls")).Should().Be(wallsBefore + 1);

            while (undoCallIds.Count > 0)
            {
                await UndoAsync(client, undoCallIds);
            }

            (await CountAsync(client, "OST_Walls")).Should().Be(wallsBefore);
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
    }

    private static Dictionary<string, object?> Step(string tool, Dictionary<string, object?> arguments) =>
        new() { ["tool"] = tool, ["arguments"] = arguments };

    private static async Task<double> HeightOfBoxAsync(McpClient client, long id)
    {
        JsonElement geometry = await CallSuccessAsync(client, "get_element_geometry", new Dictionary<string, object?> { ["ids"] = new[] { id } });
        JsonElement box = geometry.GetProperty("data").GetProperty("elements")[0].GetProperty("geometry").GetProperty("box");
        return box.GetProperty("max").GetProperty("z").GetDouble() - box.GetProperty("min").GetProperty("z").GetDouble();
    }

    private static async Task<CallToolResult> CallRawAsync(McpClient client, string tool, Dictionary<string, object?> arguments) =>
        await client.CallToolRoutedAsync(tool, arguments, cancellationToken: TestContext.Current.CancellationToken);

    // Wall kinds come from WallType.Kind (never from a refused call, which would open the circuit breaker). A curtain or
    // stacked type the model lacks is copied from the default project template by the dev hook.
    private static async Task<(long Basic, long Curtain, long Stacked)> WallTypesByKindAsync(ClientSession dev)
    {
        long basic = await WallTypeOfKindAsync(dev, "Basic");
        long curtain = await WallTypeOfKindAsync(dev, "Curtain");
        long stacked = await WallTypeOfKindAsync(dev, "Stacked");
        return (basic, curtain, stacked);
    }

    private static async Task<long> WallTypeOfKindAsync(ClientSession dev, string kind)
    {
        JsonElement result = await dev.Connection.SendRequestAsync(
            MutateLevelMethod,
            Parse("{\"action\":\"wallTypeOfKind\",\"name\":\"" + kind + "\"}"),
            TestContext.Current.CancellationToken);
        return result.GetProperty("id").GetInt64();
    }

    private static string NewKey(string prefix) => "test-" + prefix + "-" + Guid.NewGuid().ToString("N");

    // The server escapes the apostrophe as \u0027 in its JSON.
    private static string GetText(CallToolResult result) =>
        result.Content.OfType<TextContentBlock>().Single().Text.Replace("\\u0027", "'", StringComparison.Ordinal);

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
}
