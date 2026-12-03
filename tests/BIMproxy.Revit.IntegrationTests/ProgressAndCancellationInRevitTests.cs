// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Transport.Discovery;
using BIMproxy.Transport.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace BIMproxy.Revit.IntegrationTests;

/// <summary>
/// End-to-end Revit 2027 integration tests for progress and cancellation of long writes:
/// chunked progress notifications for 500 <c>set_parameters</c> comments, zero extra notifications
/// without a progress token, and full <c>TransactionGroup</c> rollback when cancelled after the first chunk.
/// </summary>
public sealed class ProgressAndCancellationInRevitTests
{
    private const int MaxMessageBytes = 16 * 1024 * 1024;
    private const string ListTestWallsMethod = IpcProtocol.DevMethodPrefix + "listTestWalls";
    private const string MutateLevelMethod = IpcProtocol.DevMethodPrefix + "mutateLevel";

    [Fact]
    public async Task Set_parameters_500_comments_reports_five_progress_chunks_and_omits_notifications_without_token()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession devSession = await ConnectDevAsync();

        (long Id, string Comment)[] wallsBefore = await ListTestWallsAsync(devSession);
        Assert.SkipUnless(wallsBefore.Length >= 2, "Requires a model with at least 2 walls (Levels, Offset or Building); the active model has fewer.");
        object[] changes = Build500CommentChanges(wallsBefore, "dryrun comment");

        // 1. With a progress token: 500 entries run in 5 chunks of 100 and report 100..500 / 500.
        var received = new ConcurrentQueue<(float Progress, float? Total)>();
        var progress = new ImmediateProgress(value => received.Enqueue((value.Progress, value.Total)));

        CallToolResult dryRun = await client.CallToolRoutedAsync(
            "set_parameters",
            new Dictionary<string, object?>
            {
                ["idempotencyKey"] = NewKey("progress-dryrun"),
                ["dryRun"] = true,
                ["changes"] = changes,
            },
            progress: progress,
            cancellationToken: TestContext.Current.CancellationToken);

        dryRun.IsError.Should().NotBe(true, dryRun.Content.OfType<TextContentBlock>().FirstOrDefault()?.Text);
        // The server forwards in order; the MCP client library may hand them to the test out of order or just
        // after the result. Check the set.
        for (int wait = 0; wait < 50 && received.Count < 5; wait++)
        {
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }

        received.ToArray().Should().BeEquivalentTo(new[] { (100f, 500f), (200f, 500f), (300f, 500f), (400f, 500f), (500f, 500f) });

        // 2. Without a progress token: zero progress notifications emitted.
        int rawProgressCount = 0;
        await using IAsyncDisposable subscription = client.RegisterNotificationHandler(
            NotificationMethods.ProgressNotification,
            (_, _) =>
            {
                Interlocked.Increment(ref rawProgressCount);
                return ValueTask.CompletedTask;
            });

        CallToolResult noToken = await client.CallToolRoutedAsync(
            "set_parameters",
            new Dictionary<string, object?>
            {
                ["idempotencyKey"] = NewKey("notoken-dryrun"),
                ["dryRun"] = true,
                ["changes"] = changes,
            },
            progress: null,
            cancellationToken: TestContext.Current.CancellationToken);

        noToken.IsError.Should().NotBe(true, noToken.Content.OfType<TextContentBlock>().FirstOrDefault()?.Text);
        rawProgressCount.Should().Be(0);

        // Verify dry runs changed nothing.
        (long Id, string Comment)[] wallsAfter = await ListTestWallsAsync(devSession);
        wallsAfter.Should().Equal(wallsBefore);
    }

    [Fact]
    public async Task Set_parameters_500_comments_cancelled_after_first_chunk_leaves_no_comment_changed()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession devSession = await ConnectDevAsync();

        await SaveWorkingCopyAsync(devSession);
        (await GetActiveDocumentIsModifiedAsync(devSession)).Should().BeFalse();

        (long Id, string Comment)[] wallsBefore = await ListTestWallsAsync(devSession);
        Assert.SkipUnless(wallsBefore.Length >= 2, "Requires a model with at least 2 walls (Levels, Offset or Building); the active model has fewer.");
        object[] changes = Build500CommentChanges(wallsBefore, "cancelled comment");

        try
        {
            using var callCts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            var firstChunkSeen = new TaskCompletionSource<float>(TaskCreationOptions.RunContinuationsAsynchronously);
            var progress = new ImmediateProgress(value =>
            {
                if (value.Progress >= 100f && firstChunkSeen.TrySetResult(value.Progress))
                {
                    callCts.Cancel();
                }
            });

            bool cancelled = false;
            try
            {
                CallToolResult result = await client.CallToolRoutedAsync(
                    "set_parameters",
                    new Dictionary<string, object?>
                    {
                        ["idempotencyKey"] = NewKey("cancel-after-chunk1"),
                        ["changes"] = changes,
                    },
                    progress: progress,
                    cancellationToken: callCts.Token);

                // If cancellation returned as a structured tool error rather than throwing locally, it must be ErrorCodes.Cancelled.
                result.IsError.Should().BeTrue("a cancelled write must not succeed");
                using JsonDocument errDoc = JsonDocument.Parse(result.Content.OfType<TextContentBlock>().Single().Text);
                errDoc.RootElement.GetProperty("error").GetProperty("code").GetString().Should().Be(ErrorCodes.Cancelled);
                cancelled = true;
            }
            catch (OperationCanceledException) when (callCts.IsCancellationRequested)
            {
                cancelled = true;
            }

            cancelled.Should().BeTrue();
            float reportedProgress = await firstChunkSeen.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            reportedProgress.Should().BeGreaterThanOrEqualTo(100f);

            // listTestWalls runs on the same FIFO RevitExecutor queue, so by the time it returns the TransactionGroup has rolled back.
            (long Id, string Comment)[] wallsAfter = await ListTestWallsAsync(devSession);
            wallsAfter.Should().Equal(wallsBefore, "cancelling after the first chunk must roll back the entire TransactionGroup so no comment is changed");
            (await GetActiveDocumentIsModifiedAsync(devSession)).Should().BeFalse("rolled-back write must leave the document unmodified");
        }
        finally
        {
            // Defensive cleanup in case anything modified a wall before failure.
            (long Id, string Comment)[] currentWalls = await ListTestWallsAsync(devSession);
            if (!currentWalls.SequenceEqual(wallsBefore))
            {
                object[] restore = wallsBefore.Select(w => (object)new Dictionary<string, object?>
                {
                    ["id"] = w.Id,
                    ["parameter"] = "ALL_MODEL_INSTANCE_COMMENTS",
                    ["value"] = w.Comment,
                }).ToArray();

                _ = await client.CallToolRoutedAsync(
                    "set_parameters",
                    new Dictionary<string, object?>
                    {
                        ["idempotencyKey"] = NewKey("restore-comments"),
                        ["changes"] = restore,
                    },
                    cancellationToken: TestContext.Current.CancellationToken);
            }

            await SaveWorkingCopyAsync(devSession);
        }
    }

    private static object[] Build500CommentChanges((long Id, string Comment)[] walls, string prefix)
    {
        var changes = new object[500];
        for (int i = 0; i < changes.Length; i++)
        {
            long wallId = walls[i % walls.Length].Id;
            changes[i] = new Dictionary<string, object?>
            {
                ["id"] = wallId,
                ["parameter"] = "ALL_MODEL_INSTANCE_COMMENTS",
                ["value"] = string.Format(CultureInfo.InvariantCulture, "{0} #{1}", prefix, i),
            };
        }

        return changes;
    }

    private static string NewKey(string prefix) => "test-" + prefix + "-" + Guid.NewGuid().ToString("N");

    private static async Task<(long Id, string Comment)[]> ListTestWallsAsync(ClientSession session)
    {
        JsonElement result = await session.Connection.SendRequestAsync(ListTestWallsMethod, ParseJson("{}"), TestContext.Current.CancellationToken);
        return result.GetProperty("walls")
            .EnumerateArray()
            .Select(w => (
                w.GetProperty("id").GetInt64(),
                w.GetProperty("comment").GetString() ?? string.Empty))
            .ToArray();
    }

    private static async Task<bool> GetActiveDocumentIsModifiedAsync(ClientSession session)
    {
        JsonElement raw = await session.Connection.SendRequestAsync(IpcProtocol.HostStatusMethod, ParseJson("{}"), TestContext.Current.CancellationToken);
        HostStatusResult status = raw.Deserialize(ContractsJsonContext.Default.HostStatusResult)!;
        return status.Documents.Single(d => d.IsActive).IsModified;
    }

    private static async Task SaveWorkingCopyAsync(ClientSession session) =>
        await session.Connection.SendRequestAsync(MutateLevelMethod, ParseJson("{\"action\":\"save\"}"), TestContext.Current.CancellationToken);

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
        Assert.SkipUnless(
            Environment.GetEnvironmentVariable("BIMPROXY_INTEGRATION") == "1",
            "Integration tests run with scripts/test.ps1 -Integration, against Revit 2027.");
        var transport = new StdioClientTransport(new StdioClientTransportOptions
        {
            Name = "bimproxy-integration",
            Command = "dotnet",
            Arguments = [Path.Combine(AppContext.BaseDirectory, "BIMproxy.Server.dll")],
        });
        return McpClient.CreateAsync(transport, cancellationToken: TestContext.Current.CancellationToken);
    }

    private sealed class ImmediateProgress : IProgress<ProgressNotificationValue>
    {
        private readonly Action<ProgressNotificationValue> _onReport;

        public ImmediateProgress(Action<ProgressNotificationValue> onReport)
        {
            _onReport = onReport;
        }

        public void Report(ProgressNotificationValue value) => _onReport(value);
    }
}
