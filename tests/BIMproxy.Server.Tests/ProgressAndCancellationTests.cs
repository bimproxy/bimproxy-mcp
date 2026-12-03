// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools.Elements;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Privacy;
using BIMproxy.Transport.Rpc;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace BIMproxy.Server.Tests;

/// <summary>
/// Full MCP client / BIMproxy.Server / FakeRevitHost tests for progress and cancellation:
/// forwarding <c>notifications/progress</c> only when a progress token was supplied,
/// propagating client cancellation (<c>notifications/cancelled</c>) to Revit via <c>$/cancelRequest</c>,
/// and returning <c>cancelled</c> cleanly when Revit cancels from the window.
/// </summary>
public sealed class ProgressAndCancellationTests : IAsyncLifetime
{
    private readonly string _sessions = FakeRevitHost.NewSessionsDirectory();
    private readonly string _logs = FakeRevitHost.NewSessionsDirectory();

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public ValueTask DisposeAsync()
    {
        if (Directory.Exists(_sessions))
        {
            Directory.Delete(_sessions, recursive: true);
        }

        if (Directory.Exists(_logs))
        {
            Directory.Delete(_logs, recursive: true);
        }

        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task Progress_notifications_are_forwarded_when_client_provides_progress_token()
    {
        var received = new ConcurrentQueue<(float Progress, float? Total)>();
        var allReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var progress = new ImmediateProgress(value =>
        {
            received.Enqueue((value.Progress, value.Total));
            if (received.Count >= 5)
            {
                allReceived.TrySetResult();
            }
        });

        await using var revit = new FakeRevitHost(
            _sessions,
            asyncResponder: async (call, notifications, _) =>
            {
                foreach (int done in new[] { 100, 200, 300, 400, 500 })
                {
                    EmitProgress(notifications, call.CallId, done, 500);
                }

                // The MCP client drops a progress notification handled after the result of its call, and it dispatches them
                // concurrently: the result is held back until the client has seen all of them (not a fixed sleep).
                await WaitForClientAsync(allReceived.Task);
                return BuildSetParametersSuccess(500);
            });

        await using McpClient client = await StartServerAsync();

        CallToolResult result = await client.CallToolAsync(
            SetParametersTool.Name,
            BuildSampleSetParametersArgs("test-prog-1"),
            progress: progress,
            cancellationToken: TestContext.Current.CancellationToken);

        result.IsError.Should().NotBe(true);

        // The server forwards in order, but the test client may see them out of order: check the set, not the order.
        await allReceived.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

        received.ToArray().Should().BeEquivalentTo(new[]
        {
            (100f, 500f),
            (200f, 500f),
            (300f, 500f),
            (400f, 500f),
            (500f, 500f),
        });
    }

    [Fact]
    public async Task No_progress_notifications_are_sent_when_client_omits_progress_token()
    {
        await using var revit = new FakeRevitHost(
            _sessions,
            asyncResponder: (call, notifications, _) =>
            {
                foreach (int done in new[] { 100, 200, 300 })
                {
                    EmitProgress(notifications, call.CallId, done, 300);
                }

                return Task.FromResult(BuildSetParametersSuccess(300));
            });

        await using McpClient client = await StartServerAsync();
        int rawProgressCount = 0;
        await using IAsyncDisposable subscription = client.RegisterNotificationHandler(
            NotificationMethods.ProgressNotification,
            (_, _) =>
            {
                Interlocked.Increment(ref rawProgressCount);
                return ValueTask.CompletedTask;
            });

        CallToolResult result = await client.CallToolAsync(
            SetParametersTool.Name,
            BuildSampleSetParametersArgs("test-notoken-1"),
            progress: null,
            cancellationToken: TestContext.Current.CancellationToken);

        result.IsError.Should().NotBe(true);
        rawProgressCount.Should().Be(0, "progress notifications must only be sent when a progressToken was provided");
    }

    [Fact]
    public async Task Client_cancellation_after_first_chunk_propagates_to_revit_host()
    {
        var hostSawCancellation = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int chunksExecuted = 0;

        await using var revit = new FakeRevitHost(
            _sessions,
            asyncResponder: async (call, notifications, ct) =>
            {
                if (call.Tool == SetParametersTool.Name)
                {
                    Interlocked.Increment(ref chunksExecuted);
                    EmitProgress(notifications, call.CallId, 100, 500);
                    try
                    {
                        await Task.Delay(TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        hostSawCancellation.TrySetResult(true);
                        throw;
                    }

                    // Should never reach chunk 2 once cancelled.
                    Interlocked.Increment(ref chunksExecuted);
                    return BuildSetParametersSuccess(500);
                }

                return FakeRevitHost.CannedResult();
            });

        await using McpClient client = await StartServerAsync();
        using var callCts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var firstChunkReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var progress = new ImmediateProgress(value =>
        {
            if (value.Progress >= 100)
            {
                firstChunkReceived.TrySetResult();
                callCts.Cancel();
            }
        });

        Func<Task> act = async () => _ = await client.CallToolAsync(
            SetParametersTool.Name,
            BuildSampleSetParametersArgs("test-cancel-1"),
            progress: progress,
            cancellationToken: callCts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        await firstChunkReceived.Task.WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);
        (await hostSawCancellation.Task.WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken)).Should().BeTrue();
        chunksExecuted.Should().Be(1);

        // Connection stays healthy for subsequent calls.
        CallToolResult followUp = await client.CallToolAsync(
            "list_levels",
            new Dictionary<string, object?>(),
            cancellationToken: TestContext.Current.CancellationToken);
        followUp.IsError.Should().NotBe(true);
    }

    [Fact]
    public async Task Window_cancellation_returns_cancelled_error_and_does_not_cache_idempotency_key()
    {
        int attempt = 0;
        var egress = new EgressFilter(PrivacyLevel.Protected, new AliasTable());

        var received = new ConcurrentQueue<(float Progress, float? Total)>();
        var lastReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var progress = new ImmediateProgress(value =>
        {
            received.Enqueue((value.Progress, value.Total));
            if (value.Progress >= 500)
            {
                lastReceived.TrySetResult();
            }
        });

        await using var revit = new FakeRevitHost(
            _sessions,
            asyncResponder: async (call, notifications, _) =>
            {
                int current = Interlocked.Increment(ref attempt);
                EmitProgress(notifications, call.CallId, 100, 500);
                if (current == 1)
                {
                    return egress.Failure(new BimproxyException(ErrorCodes.Cancelled, "The call was cancelled."), call.CallId);
                }

                EmitProgress(notifications, call.CallId, 500, 500);

                // The MCP client drops a progress notification handled after the result of its call: the result is held
                // back until the client has seen the last one (not a fixed sleep).
                await WaitForClientAsync(lastReceived.Task);
                return BuildSetParametersSuccess(500);
            });

        await using McpClient client = await StartServerAsync();
        CallToolResult cancelled = await client.CallToolAsync(
            SetParametersTool.Name,
            BuildSampleSetParametersArgs("test-win-cancel-1"),
            progress: progress,
            cancellationToken: TestContext.Current.CancellationToken);

        cancelled.IsError.Should().BeTrue();
        using (JsonDocument doc = JsonDocument.Parse(cancelled.Content.OfType<TextContentBlock>().Single().Text))
        {
            doc.RootElement.GetProperty("error").GetProperty("code").GetString().Should().Be(ErrorCodes.Cancelled);
        }

        // Retrying with the same idempotencyKey must re-execute (not replay the cancelled error).
        CallToolResult retried = await client.CallToolAsync(
            SetParametersTool.Name,
            BuildSampleSetParametersArgs("test-win-cancel-1"),
            progress: progress,
            cancellationToken: TestContext.Current.CancellationToken);

        retried.IsError.Should().NotBe(true);
        attempt.Should().Be(2);

        await lastReceived.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        received.ToArray().Should().Contain((100f, 500f)).And.Contain((500f, 500f));
    }

    private static async Task WaitForClientAsync(Task clientSawEverything)
    {
        try
        {
            await clientSawEverything.WaitAsync(TimeSpan.FromSeconds(30));
        }
        catch (TimeoutException)
        {
            // The assertions of the test report what the client really received.
        }
    }

    private static void EmitProgress(IJsonRpcNotificationSender notifications, string callId, int done, int total)
    {
        JsonElement payload = JsonSerializer.SerializeToElement(
            new ProgressParams(callId, done, total),
            ContractsJsonContext.Default.ProgressParams);
        notifications.TrySendNotification(IpcProtocol.ProgressMethod, payload);
    }

    private static Dictionary<string, object?> BuildSampleSetParametersArgs(string idempotencyKey) => new()
    {
        ["idempotencyKey"] = idempotencyKey,
        ["changes"] = new object[]
        {
            new Dictionary<string, object?>
            {
                ["id"] = 1001L,
                ["parameter"] = "ALL_MODEL_INSTANCE_COMMENTS",
                ["value"] = "Updated comment",
            },
        },
    };

    private static ToolCallResult BuildSetParametersSuccess(int count)
    {
        var egress = new EgressFilter(PrivacyLevel.Protected, new AliasTable());
        var response = new ToolResponse<WriteResult<SetParametersResult>>(
            new WriteResult<SetParametersResult>(
                new SetParametersResult(count, count, 0, 1, 0),
                DryRun: false,
                Summary: "Set parameters.",
                Created: [],
                Modified: [new ElementRef(1001L, "u-1001")],
                Deleted: [],
                Changes: [],
                TotalChanges: count,
                Undo: UndoAvailability.ForCall("call-ok")),
            new DocumentRef("fakedoc", new ModelText("Fake.rvt", false, DataClass.FilePath, Aliases.File), true),
            "fakedoc.epoch.1",
            UnitsInfo.MetresProject,
            SetParametersTool.Descriptor.UntrustedFields,
            []);
        return egress.Success(response, ContractsJsonContext.Default.ToolResponseWriteResultSetParametersResult);
    }

    private Task<McpClient> StartServerAsync()
    {
        string serverDll = Path.Combine(AppContext.BaseDirectory, "BIMproxy.Server.dll");
        var transport = new StdioClientTransport(new StdioClientTransportOptions
        {
            Name = "bimproxy-progress-test",
            Command = "dotnet",
            Arguments = [serverDll],
            EnvironmentVariables = new Dictionary<string, string?>
            {
                ["BIMPROXY_SESSIONS_DIR"] = _sessions,
                ["BIMPROXY_LOG_DIR"] = _logs,
            },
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
