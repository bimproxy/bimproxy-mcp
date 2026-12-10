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
/// End-to-end Revit 2027 integration tests for <c>execute_batch</c> on <c>BIMproxy-Test-Building.rvt</c>:
/// multi-step creation with <c>$&lt;step&gt;.&lt;path&gt;</c> references (level + 4 walls + parameter edit, noting that
/// door placement <c>place_hosted_instance</c> is covered by its own tests), dry run of the whole batch, rollback of all steps
/// when step 3 fails (in both Plan and Apply), batch-level confirmation policy, idempotency replay, and single-action
/// <c>undo_action</c>; and the read prefix of <c>execute_batch</c> (ADR 0030 phase 2) with its single undo.
/// </summary>
public sealed class ExecuteBatchInRevitTests
{
    private const int MaxMessageBytes = 16 * 1024 * 1024;
    private const string MutateLevelMethod = IpcProtocol.DevMethodPrefix + "mutateLevel";
    private const string ListTestWallsMethod = IpcProtocol.DevMethodPrefix + "listTestWalls";

    [Fact]
    public async Task Building_model_batch_dry_run_real_chaining_idempotency_rollback_and_undo()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession devSession = await ConnectDevAsync();

        JsonElement levelsResp = await CallSuccessAsync(client, "list_levels", new Dictionary<string, object?>());
        JsonElement[] initialLevels = levelsResp.GetProperty("data").GetProperty("items").EnumerateArray().ToArray();
        JsonElement? levelL01 = initialLevels.FirstOrDefault(l => l.GetProperty("name").GetString() == "B L01");
        Assert.SkipUnless(levelL01.Value.ValueKind == JsonValueKind.Object, "Requires BIMproxy-Test-Building.rvt (level B L01).");

        // Resolve the basic wall type used by B-L01-W1 so create_wall uses a valid Basic WallType.
        (long Id, string UniqueId, string Mark)[] initialWalls = await ListTestWallsAsync(devSession);
        long w1Id = initialWalls.Single(w => w.Mark == "B-L01-W1").Id;
        JsonElement w1Meta = await CallSuccessAsync(client, "get_element", new Dictionary<string, object?> { ["ids"] = new[] { w1Id } });
        long wallTypeId = w1Meta.GetProperty("data").GetProperty("elements")[0].GetProperty("typeId").GetInt64();

        int initialLevelCount = initialLevels.Length;
        int initialWallCount = initialWalls.Length;
        var cleanupIds = new List<long>();

        await SaveWorkingCopyAsync(devSession);
        (await GetActiveDocumentIsModifiedAsync(devSession)).Should().BeFalse();

        try
        {
            string versionBefore = (await CallSuccessAsync(client, "list_levels", new Dictionary<string, object?>()))
                .GetProperty("modelVersion").GetString()!;

            object[] threeStepOps =
            [
                new Dictionary<string, object?>
                {
                    ["tool"] = "create_level",
                    ["arguments"] = new Dictionary<string, object?>
                    {
                        ["name"] = "B L02 Batch",
                        ["elevation"] = 6.4,
                        ["createFloorPlan"] = true,
                    },
                },
                new Dictionary<string, object?>
                {
                    ["tool"] = "create_wall",
                    ["arguments"] = new Dictionary<string, object?>
                    {
                        ["points"] = new[]
                        {
                            new[] { 0.0, 0.0 },
                            new[] { 20.0, 0.0 },
                            new[] { 20.0, 12.0 },
                            new[] { 0.0, 12.0 },
                        },
                        ["closed"] = true,
                        ["typeId"] = wallTypeId,
                        ["baseLevelId"] = "$1.created[0].id",
                        ["height"] = 3.2,
                    },
                },
                new Dictionary<string, object?>
                {
                    ["tool"] = "set_parameters",
                    ["arguments"] = new Dictionary<string, object?>
                    {
                        ["changes"] = new object[]
                        {
                            new Dictionary<string, object?>
                            {
                                ["id"] = "$2.data.walls[0].element.id",
                                ["parameter"] = "ALL_MODEL_INSTANCE_COMMENTS",
                                ["value"] = "batch comment",
                            },
                        },
                    },
                },
            ];

            // 1. Validation: read tool and nested execute_batch are refused without modifying the model.
            CallToolResult readInsideBatch = await client.CallToolRoutedAsync(
                "execute_batch",
                new Dictionary<string, object?>
                {
                    ["operations"] = new object[]
                    {
                        new Dictionary<string, object?> { ["tool"] = "list_levels", ["arguments"] = new Dictionary<string, object?>() },
                    },
                    ["idempotencyKey"] = NewKey("read-refused"),
                },
                cancellationToken: TestContext.Current.CancellationToken);
            readInsideBatch.IsError.Should().BeTrue();
            using (JsonDocument doc = JsonDocument.Parse(GetText(readInsideBatch)))
            {
                JsonElement err = doc.RootElement.GetProperty("error");
                err.GetProperty("code").GetString().Should().Be("invalid_arguments");
                err.GetProperty("details").GetProperty("step").GetString().Should().Be("1");
            }

            CallToolResult nestedBatch = await client.CallToolRoutedAsync(
                "execute_batch",
                new Dictionary<string, object?>
                {
                    ["operations"] = new object[]
                    {
                        new Dictionary<string, object?>
                        {
                            ["tool"] = "execute_batch",
                            ["arguments"] = new Dictionary<string, object?> { ["operations"] = Array.Empty<object>() },
                        },
                    },
                    ["idempotencyKey"] = NewKey("nested-refused"),
                },
                cancellationToken: TestContext.Current.CancellationToken);
            nestedBatch.IsError.Should().BeTrue();
            GetText(nestedBatch).Should().Contain("invalid_arguments").And.Contain("Nested");

            // 2. Dry run of the whole 3-step batch previews all steps and leaves modelVersion, IsModified, and counts unchanged.
            JsonElement dryResp = await CallSuccessAsync(client, "execute_batch", new Dictionary<string, object?>
            {
                ["operations"] = threeStepOps,
                ["dryRun"] = true,
                ["modelVersion"] = versionBefore,
                ["idempotencyKey"] = NewKey("dry-run"),
            });

            dryResp.GetProperty("modelVersion").GetString().Should().Be(versionBefore);
            JsonElement dryWrite = dryResp.GetProperty("data");
            dryWrite.GetProperty("dryRun").GetBoolean().Should().BeTrue();
            dryWrite.GetProperty("undo").GetProperty("available").GetBoolean().Should().BeFalse();
            dryWrite.GetProperty("undo").GetProperty("reason").GetString().Should().Be("dry_run");
            JsonElement[] drySteps = dryWrite.GetProperty("data").GetProperty("steps").EnumerateArray().ToArray();
            drySteps.Should().HaveCount(3);
            drySteps[0].GetProperty("tool").GetString().Should().Be("create_level");
            drySteps[1].GetProperty("tool").GetString().Should().Be("create_wall");
            drySteps[1].GetProperty("created").GetArrayLength().Should().BeGreaterThanOrEqualTo(4);
            drySteps[2].GetProperty("tool").GetString().Should().Be("set_parameters");
            dryWrite.GetProperty("changes").EnumerateArray()
                .Any(c => c.GetProperty("field").GetString() == "ALL_MODEL_INSTANCE_COMMENTS")
                .Should().BeTrue();

            (await GetActiveDocumentIsModifiedAsync(devSession)).Should().BeFalse("dry run must not mark the document modified");
            (await ListTestWallsAsync(devSession)).Length.Should().Be(initialWallCount);

            // 3. Failing step 3 during Plan (unknown parameter) rolls back everything and reports step 3.
            CallToolResult planFail = await client.CallToolRoutedAsync(
                "execute_batch",
                new Dictionary<string, object?>
                {
                    ["operations"] = new object[]
                    {
                        new Dictionary<string, object?>
                        {
                            ["tool"] = "create_level",
                            ["arguments"] = new Dictionary<string, object?>
                            {
                                ["name"] = "B L02 PlanFail",
                                ["elevation"] = 9.6,
                                ["createFloorPlan"] = false,
                            },
                        },
                        new Dictionary<string, object?>
                        {
                            ["tool"] = "create_wall",
                            ["arguments"] = new Dictionary<string, object?>
                            {
                                ["points"] = new[] { new[] { 0.0, 0.0 }, new[] { 10.0, 0.0 } },
                                ["typeId"] = wallTypeId,
                                ["baseLevelId"] = "$1.created[0].id",
                                ["height"] = 3.0,
                            },
                        },
                        new Dictionary<string, object?>
                        {
                            ["tool"] = "set_parameters",
                            ["arguments"] = new Dictionary<string, object?>
                            {
                                ["changes"] = new object[]
                                {
                                    new Dictionary<string, object?>
                                    {
                                        ["id"] = "$2.created[0].id",
                                        ["parameter"] = "BIMPROXY_NONEXISTENT_PARAMETER_XYZ",
                                        ["value"] = "fail",
                                    },
                                },
                            },
                        },
                    },
                    ["modelVersion"] = versionBefore,
                    ["idempotencyKey"] = NewKey("fail-step3-plan"),
                },
                cancellationToken: TestContext.Current.CancellationToken);

            planFail.IsError.Should().BeTrue();
            using (JsonDocument doc = JsonDocument.Parse(GetText(planFail)))
            {
                JsonElement err = doc.RootElement.GetProperty("error");
                err.GetProperty("code").GetString().Should().Be("invalid_arguments");
                err.GetProperty("message").GetString().Should().Contain("Step 3");
                err.GetProperty("details").GetProperty("step").GetString().Should().Be("3");
                err.GetProperty("details").GetProperty("tool").GetString().Should().Be("set_parameters");
            }

            (await GetActiveDocumentIsModifiedAsync(devSession)).Should().BeFalse();
            (await ListTestWallsAsync(devSession)).Length.Should().Be(initialWallCount);

            // 4. Failing step 3 during Apply (forbidden ':' in level name rejected by Revit in Apply) rolls back steps 1 and 2.
            CallToolResult applyFail = await client.CallToolRoutedAsync(
                "execute_batch",
                new Dictionary<string, object?>
                {
                    ["operations"] = new object[]
                    {
                        new Dictionary<string, object?>
                        {
                            ["tool"] = "create_level",
                            ["arguments"] = new Dictionary<string, object?>
                            {
                                ["name"] = "B L02 ApplyFail",
                                ["elevation"] = 9.6,
                                ["createFloorPlan"] = false,
                            },
                        },
                        new Dictionary<string, object?>
                        {
                            ["tool"] = "create_wall",
                            ["arguments"] = new Dictionary<string, object?>
                            {
                                ["points"] = new[]
                                {
                                    new[] { 0.0, 0.0 },
                                    new[] { 10.0, 0.0 },
                                    new[] { 10.0, 6.0 },
                                    new[] { 0.0, 6.0 },
                                },
                                ["closed"] = true,
                                ["typeId"] = wallTypeId,
                                ["baseLevelId"] = "$1.created[0].id",
                                ["height"] = 3.0,
                            },
                        },
                        new Dictionary<string, object?>
                        {
                            ["tool"] = "create_level",
                            ["arguments"] = new Dictionary<string, object?>
                            {
                                ["name"] = "B L03:Forbidden",
                                ["elevation"] = 12.8,
                                ["createFloorPlan"] = false,
                            },
                        },
                    },
                    ["modelVersion"] = versionBefore,
                    ["idempotencyKey"] = NewKey("fail-step3-apply"),
                },
                cancellationToken: TestContext.Current.CancellationToken);

            applyFail.IsError.Should().BeTrue();
            using (JsonDocument doc = JsonDocument.Parse(GetText(applyFail)))
            {
                JsonElement err = doc.RootElement.GetProperty("error");
                err.GetProperty("code").GetString().Should().Be("invalid_arguments");
                err.GetProperty("message").GetString().Should().Contain("Step 3");
                err.GetProperty("details").GetProperty("step").GetString().Should().Be("3");
                err.GetProperty("details").GetProperty("tool").GetString().Should().Be("create_level");
            }

            (await GetActiveDocumentIsModifiedAsync(devSession)).Should().BeFalse("failed Apply must roll back the entire TransactionGroup");
            JsonElement levelsAfterFail = await CallSuccessAsync(client, "list_levels", new Dictionary<string, object?>());
            levelsAfterFail.GetProperty("modelVersion").GetString().Should().Be(versionBefore);
            levelsAfterFail.GetProperty("data").GetProperty("items").GetArrayLength().Should().Be(initialLevelCount);
            (await ListTestWallsAsync(devSession)).Length.Should().Be(initialWallCount);

            // 5. Batch containing delete_level without confirm: true triggers confirmation_required and leaves model unchanged.
            CallToolResult confirmReq = await client.CallToolRoutedAsync(
                "execute_batch",
                new Dictionary<string, object?>
                {
                    ["operations"] = new object[]
                    {
                        new Dictionary<string, object?>
                        {
                            ["tool"] = "create_level",
                            ["arguments"] = new Dictionary<string, object?>
                            {
                                ["name"] = "B L02 Confirm",
                                ["elevation"] = 9.6,
                                ["createFloorPlan"] = false,
                            },
                        },
                        new Dictionary<string, object?>
                        {
                            ["tool"] = "delete_level",
                            ["arguments"] = new Dictionary<string, object?>
                            {
                                ["id"] = "$1.created[0].id",
                            },
                        },
                    },
                    ["modelVersion"] = versionBefore,
                    ["idempotencyKey"] = NewKey("confirm-delete-level"),
                },
                cancellationToken: TestContext.Current.CancellationToken);
            confirmReq.IsError.Should().BeTrue();
            using (JsonDocument doc = JsonDocument.Parse(GetText(confirmReq)))
            {
                JsonElement err = doc.RootElement.GetProperty("error");
                err.GetProperty("code").GetString().Should().Be("confirmation_required");
                err.GetProperty("details").GetProperty("reversible").GetString().Should().Be("false");
                err.GetProperty("details").GetProperty("effectiveRisk").GetString().Should().Be("destructive");
            }

            (await GetActiveDocumentIsModifiedAsync(devSession)).Should().BeFalse();

            // 6. Real 3-step batch commits in ONE assimilated TransactionGroup, supports idempotency replay, and undoes in ONE undo_action.
            string realKey = NewKey("real-batch");
            JsonElement realResp = await CallSuccessAsync(client, "execute_batch", new Dictionary<string, object?>
            {
                ["operations"] = threeStepOps,
                ["modelVersion"] = versionBefore,
                ["idempotencyKey"] = realKey,
            });

            JsonElement realWrite = realResp.GetProperty("data");
            realWrite.GetProperty("dryRun").GetBoolean().Should().BeFalse();
            realWrite.GetProperty("undo").GetProperty("available").GetBoolean().Should().BeTrue();
            string batchCallId = realWrite.GetProperty("undo").GetProperty("callId").GetString()!;

            JsonElement[] realSteps = realWrite.GetProperty("data").GetProperty("steps").EnumerateArray().ToArray();
            realSteps.Should().HaveCount(3);
            long createdLevelId = realSteps[0].GetProperty("created")[0].GetProperty("id").GetInt64();
            long[] createdWallIds = realSteps[1].GetProperty("created").EnumerateArray()
                .Select(e => e.GetProperty("id").GetInt64())
                .ToArray();
            long commentedWallId = realSteps[2].GetProperty("modified")[0].GetProperty("id").GetInt64();
            cleanupIds.Add(createdLevelId);
            cleanupIds.AddRange(createdWallIds);

            createdWallIds.Should().HaveCountGreaterThanOrEqualTo(4);
            createdWallIds.Should().Contain(commentedWallId);

            // Verify real model state: level created, 4 walls added, comment written, single assimilated group in change log.
            JsonElement levelsAfterReal = await CallSuccessAsync(client, "list_levels", new Dictionary<string, object?>());
            levelsAfterReal.GetProperty("data").GetProperty("items").EnumerateArray()
                .Select(l => l.GetProperty("element").GetProperty("id").GetInt64())
                .Should().Contain(createdLevelId);
            (await ListTestWallsAsync(devSession)).Length.Should().Be(initialWallCount + 4);

            JsonElement commentRead = await CallSuccessAsync(client, "get_parameters", new Dictionary<string, object?>
            {
                ["id"] = commentedWallId,
                ["parameters"] = new[] { "ALL_MODEL_INSTANCE_COMMENTS" },
            });
            commentRead.GetProperty("data").GetProperty("items")[0].GetProperty("value").GetString()
                .Should().Be("batch comment");

            JsonElement changesSince = await CallSuccessAsync(client, "get_changes_since", new Dictionary<string, object?>
            {
                ["modelVersion"] = versionBefore,
            });
            changesSince.GetProperty("data").GetProperty("transactionNames").EnumerateArray()
                .Select(t => t.GetString())
                .Should().Contain("BIMproxy: execute_batch #" + batchCallId);

            // Replaying the exact same batch with the same idempotencyKey returns replayed: true without creating duplicates.
            JsonElement replayResp = await CallSuccessAsync(client, "execute_batch", new Dictionary<string, object?>
            {
                ["operations"] = threeStepOps,
                ["modelVersion"] = versionBefore,
                ["idempotencyKey"] = realKey,
            });
            replayResp.GetProperty("data").GetProperty("replayed").GetBoolean().Should().BeTrue();
            (await ListTestWallsAsync(devSession)).Length.Should().Be(initialWallCount + 4);

            // Single undo_action reverts the entire batch (level, floor plan, and all 4 walls).
            _ = await CallSuccessAsync(client, "undo_action", new Dictionary<string, object?>
            {
                ["callId"] = batchCallId,
                ["idempotencyKey"] = NewKey("undo-batch"),
            });
            cleanupIds.Clear();

            JsonElement levelsAfterUndo = await CallSuccessAsync(client, "list_levels", new Dictionary<string, object?>());
            levelsAfterUndo.GetProperty("data").GetProperty("items").GetArrayLength().Should().Be(initialLevelCount);
            (await ListTestWallsAsync(devSession)).Length.Should().Be(initialWallCount);
        }
        finally
        {
            if (cleanupIds.Count > 0)
            {
                _ = await client.CallToolRoutedAsync(
                    "delete_elements",
                    new Dictionary<string, object?>
                    {
                        ["ids"] = cleanupIds.Distinct().ToArray(),
                        ["confirm"] = true,
                        ["idempotencyKey"] = NewKey("cleanup"),
                    },
                    cancellationToken: TestContext.Current.CancellationToken);
            }

            await SaveWorkingCopyAsync(devSession);
        }
    }

    [Fact]
    public async Task A_read_prefix_selects_walls_by_a_parameter_filter_and_one_undo_restores_every_comment()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession devSession = await ConnectDevAsync();
        (long Id, string UniqueId, string Mark)[] walls = await ListTestWallsAsync(devSession);
        Assert.SkipUnless(walls.Length >= 3, "Requires the test walls of BIMproxy-Test-Building.rvt.");
        long[] marked = [.. walls.Take(3).Select(w => w.Id)];
        string marker = "p06-" + Guid.NewGuid().ToString("N")[..8];
        const string Done = "p06 done";

        await SaveWorkingCopyAsync(devSession);
        string? markCallId = null;
        try
        {
            // Three walls get a unique comment, so that the read prefix selects exactly them.
            JsonElement mark = await CallSuccessAsync(client, "set_parameters", new Dictionary<string, object?>
            {
                ["changes"] = marked.Select(id => new Dictionary<string, object?> { ["id"] = id, ["parameter"] = "ALL_MODEL_INSTANCE_COMMENTS", ["value"] = marker }).ToArray(),
                ["confirm"] = true,
                ["idempotencyKey"] = NewKey("p06-mark"),
            });
            markCallId = mark.GetProperty("data").GetProperty("undo").GetProperty("callId").GetString();
            (await CountWallsWithCommentAsync(client, marker)).Should().Be(3);

            JsonElement batch = await CallSuccessAsync(client, "execute_batch", new Dictionary<string, object?>
            {
                ["read"] = new Dictionary<string, object?>
                {
                    ["steps"] = new object[]
                    {
                        new Dictionary<string, object?>
                        {
                            ["tool"] = "query_elements",
                            ["arguments"] = new Dictionary<string, object?>
                            {
                                ["categories"] = new[] { "OST_Walls" },
                                ["parameterFilters"] = new object[] { new Dictionary<string, object?> { ["parameter"] = "ALL_MODEL_INSTANCE_COMMENTS", ["op"] = "eq", ["value"] = marker } },
                                ["fields"] = Array.Empty<string>(),
                            },
                        },
                    },
                },
                ["operations"] = new object[]
                {
                    new Dictionary<string, object?>
                    {
                        ["tool"] = "set_parameters",
                        ["arguments"] = new Dictionary<string, object?>
                        {
                            ["changes"] = new Dictionary<string, object?>
                            {
                                ["forEach"] = "$read.1.data.items",
                                ["item"] = new Dictionary<string, object?> { ["id"] = "$item.element.id", ["parameter"] = "ALL_MODEL_INSTANCE_COMMENTS", ["value"] = Done },
                            },
                        },
                    },
                },
                ["confirm"] = true,
                ["idempotencyKey"] = NewKey("p06-batch"),
            });

            JsonElement result = batch.GetProperty("data");
            result.GetProperty("data").GetProperty("read").GetProperty("rows").GetInt32().Should().Be(3);
            result.GetProperty("data").GetProperty("stepCount").GetInt32().Should().Be(1);
            (await CountWallsWithCommentAsync(client, Done)).Should().Be(3, "the count read back matches the rows of the read");
            (await CountWallsWithCommentAsync(client, marker)).Should().Be(0);

            // One undo restores every comment.
            _ = await CallSuccessAsync(client, "undo_action", new Dictionary<string, object?>
            {
                ["callId"] = result.GetProperty("undo").GetProperty("callId").GetString(),
                ["idempotencyKey"] = NewKey("p06-undo"),
            });
            (await CountWallsWithCommentAsync(client, marker)).Should().Be(3);
            (await CountWallsWithCommentAsync(client, Done)).Should().Be(0);
        }
        finally
        {
            if (markCallId is not null)
            {
                _ = await client.CallToolRoutedAsync(
                    "undo_action",
                    new Dictionary<string, object?> { ["callId"] = markCallId, ["idempotencyKey"] = NewKey("p06-unmark") },
                    cancellationToken: TestContext.Current.CancellationToken);
            }

            await SaveWorkingCopyAsync(devSession);
        }
    }

    private static async Task<int> CountWallsWithCommentAsync(McpClient client, string comment)
    {
        JsonElement result = await CallSuccessAsync(client, "query_elements", new Dictionary<string, object?>
        {
            ["categories"] = new[] { "OST_Walls" },
            ["parameterFilters"] = new object[] { new Dictionary<string, object?> { ["parameter"] = "ALL_MODEL_INSTANCE_COMMENTS", ["op"] = "eq", ["value"] = comment } },
            ["fields"] = Array.Empty<string>(),
            ["limit"] = 1,
        });
        return result.GetProperty("data").GetProperty("totalCount").GetInt32();
    }

    private static string NewKey(string prefix) => "test-" + prefix + "-" + Guid.NewGuid().ToString("N");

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
