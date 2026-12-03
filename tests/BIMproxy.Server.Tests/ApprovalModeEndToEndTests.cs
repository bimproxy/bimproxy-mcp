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
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools.Levels;
using BIMproxy.Contracts.Tools.Meta;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Privacy;
using BIMproxy.Core.Writes;
using BIMproxy.Server.Tools;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace BIMproxy.Server.Tests;

/// <summary>
/// Full MCP client -> BIMproxy.Server -> FakeRevitHost end-to-end tests for "Approve in Revit" mode:
/// approve, refuse, timeout (-> confirmation_declined), non-blocking concurrent reads while waiting,
/// and single batch approval for <c>execute_batch</c> with aggregated totals.
/// </summary>
public sealed class ApprovalModeEndToEndTests : IAsyncLifetime
{
    private readonly string _sessions = FakeRevitHost.NewSessionsDirectory();
    private readonly string _logs = FakeRevitHost.NewSessionsDirectory();

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public ValueTask DisposeAsync()
    {
        foreach (string dir in new[] { _sessions, _logs })
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }

        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task Approve_in_revit_waits_server_side_allows_concurrent_reads_and_replays_on_approve()
    {
        var stateMachine = new ApprovalStateMachine();
        var approvalShown = new TaskCompletionSource<ApprovalRequestMessage>(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var revit = new FakeRevitHost(
            _sessions,
            responder: call =>
            {
                if (call.Tool == ListLevelsTool.Name)
                {
                    return FakeRevitHost.CannedResult();
                }

                return WriteResponder(call, stateMachine, createCount: 1, modifyCount: 0, deleteCount: 0, summary: "Create level 'L02' at 6.40 m.");
            },
            onApprovalRequest: req =>
            {
                stateMachine.Submit(PendingApproval.FromMessage(req));
                _ = approvalShown.TrySetResult(req);
            });

        await using McpClient client = await StartServerAsync();

        // Start a write that triggers "Approve in Revit" mode.
        Task<CallToolResult> writeTask = client.CallToolAsync(
            CreateLevelTool.Name,
            new Dictionary<string, object?>
            {
                ["name"] = "L02",
                ["elevation"] = 6.4,
                ["idempotencyKey"] = "test-e2e-approve-1",
            },
            cancellationToken: TestContext.Current.CancellationToken).AsTask();

        // Wait for the approval card payload to arrive in Revit.
        ApprovalRequestMessage pending = await approvalShown.Task.WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);
        pending.Tool.Should().Be(CreateLevelTool.Name);
        pending.CreateCount.Should().Be(1);
        pending.ModifyCount.Should().Be(0);
        pending.DeleteCount.Should().Be(0);
        pending.Reversible.Should().BeTrue();
        pending.Summary.Should().Contain("Create level");

        // While the write waits server-side for user approval, Revit stays completely unblocked for reads.
        CallToolResult concurrentRead = await client.CallToolAsync(
            ListLevelsTool.Name,
            new Dictionary<string, object?>(),
            cancellationToken: TestContext.Current.CancellationToken);
        concurrentRead.IsError.Should().NotBe(true);
        writeTask.IsCompleted.Should().BeFalse("write must still be waiting for the user's approval");

        // User clicks Approve in the BIMproxy window -> state machine grants one-shot token and notifies server.
        stateMachine.Decide(pending.ApprovalId, approved: true).Should().NotBeNull();
        (await revit.SendApprovalDecisionAsync(pending.ApprovalId, approved: true, TestContext.Current.CancellationToken)).Should().Be(1);

        CallToolResult writeResult = await writeTask.WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);
        writeResult.IsError.Should().NotBe(true);

        ToolCallParams[] writeCalls = revit.Calls.Where(c => c.Tool == CreateLevelTool.Name).ToArray();
        writeCalls.Should().HaveCount(2);
        writeCalls[0].CallId.Should().Be(writeCalls[1].CallId);
        writeCalls[1].Arguments.GetProperty("idempotencyKey").GetString().Should().Be("test-e2e-approve-1");
    }

    [Fact]
    public async Task Refuse_in_revit_returns_confirmation_declined_without_replaying()
    {
        var stateMachine = new ApprovalStateMachine();
        var approvalShown = new TaskCompletionSource<ApprovalRequestMessage>(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var revit = new FakeRevitHost(
            _sessions,
            responder: call => WriteResponder(call, stateMachine, createCount: 1, modifyCount: 0, deleteCount: 0, summary: "Create level 'L02'."),
            onApprovalRequest: req =>
            {
                stateMachine.Submit(PendingApproval.FromMessage(req));
                _ = approvalShown.TrySetResult(req);
            });

        await using McpClient client = await StartServerAsync();

        Task<CallToolResult> writeTask = client.CallToolAsync(
            CreateLevelTool.Name,
            new Dictionary<string, object?>
            {
                ["name"] = "L02",
                ["elevation"] = 6.4,
                ["idempotencyKey"] = "test-e2e-refuse-1",
            },
            cancellationToken: TestContext.Current.CancellationToken).AsTask();

        ApprovalRequestMessage pending = await approvalShown.Task.WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);
        stateMachine.Decide(pending.ApprovalId, approved: false).Should().NotBeNull();
        (await revit.SendApprovalDecisionAsync(pending.ApprovalId, approved: false, TestContext.Current.CancellationToken)).Should().Be(1);

        CallToolResult writeResult = await writeTask.WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);
        writeResult.IsError.Should().BeTrue();
        using JsonDocument doc = Parse(writeResult);
        doc.RootElement.GetProperty("error").GetProperty("code").GetString().Should().Be(ErrorCodes.ConfirmationDeclined);

        revit.Calls.Where(c => c.Tool == CreateLevelTool.Name).Should().ContainSingle("refused write must never be replayed");
    }

    [Fact]
    public async Task Timeout_in_revit_cancels_card_and_returns_confirmation_declined()
    {
        var stateMachine = new ApprovalStateMachine();
        var approvalCancelled = new TaskCompletionSource<ApprovalCancelMessage>(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var revit = new FakeRevitHost(
            _sessions,
            responder: call => WriteResponder(call, stateMachine, createCount: 1, modifyCount: 0, deleteCount: 0, summary: "Create level 'L02'."),
            onApprovalRequest: req => stateMachine.Submit(PendingApproval.FromMessage(req)),
            onApprovalCancel: cancel =>
            {
                _ = stateMachine.Cancel(cancel.ApprovalId, timedOut: cancel.Reason == "timeout");
                _ = approvalCancelled.TrySetResult(cancel);
            });

        // Use a short 250 ms approval timeout so the test runs deterministically without waiting 2 real minutes.
        await using McpClient client = await StartServerAsync(approvalTimeoutMs: 250);

        CallToolResult result = await client.CallToolAsync(
            CreateLevelTool.Name,
            new Dictionary<string, object?>
            {
                ["name"] = "L02",
                ["elevation"] = 6.4,
                ["idempotencyKey"] = "test-e2e-timeout-1",
            },
            cancellationToken: TestContext.Current.CancellationToken);

        result.IsError.Should().BeTrue();
        using (JsonDocument doc = Parse(result))
        {
            JsonElement error = doc.RootElement.GetProperty("error");
            error.GetProperty("code").GetString().Should().Be(ErrorCodes.ConfirmationDeclined);
            error.GetProperty("details").GetProperty("reason").GetString().Should().Be("timeout");
        }

        ApprovalCancelMessage cancel = await approvalCancelled.Task.WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);
        cancel.Reason.Should().Be("timeout");
        stateMachine.PendingCount.Should().Be(0);
    }

    [Fact]
    public async Task Execute_batch_is_approved_once_with_aggregated_totals()
    {
        var stateMachine = new ApprovalStateMachine();
        var approvalShown = new TaskCompletionSource<ApprovalRequestMessage>(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var revit = new FakeRevitHost(
            _sessions,
            responder: call => WriteResponder(
                call,
                stateMachine,
                createCount: 5,
                modifyCount: 2,
                deleteCount: 0,
                summary: "Batch of 3 operation(s): create 5, modify 2, delete 0."),
            onApprovalRequest: req =>
            {
                stateMachine.Submit(PendingApproval.FromMessage(req));
                _ = approvalShown.TrySetResult(req);
            });

        await using McpClient client = await StartServerAsync();

        Task<CallToolResult> batchTask = client.CallToolAsync(
            ExecuteBatchTool.Name,
            new Dictionary<string, object?>
            {
                ["operations"] = new object[]
                {
                    new Dictionary<string, object?> { ["tool"] = "create_level", ["arguments"] = new Dictionary<string, object?> { ["name"] = "B L02", ["elevation"] = 6.4 } },
                },
                ["idempotencyKey"] = "test-e2e-batch-1",
            },
            cancellationToken: TestContext.Current.CancellationToken).AsTask();

        ApprovalRequestMessage pending = await approvalShown.Task.WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);
        pending.Tool.Should().Be(ExecuteBatchTool.Name);
        pending.CreateCount.Should().Be(5);
        pending.ModifyCount.Should().Be(2);
        pending.DeleteCount.Should().Be(0);
        pending.Reversible.Should().BeTrue();

        stateMachine.Decide(pending.ApprovalId, approved: true).Should().NotBeNull();
        (await revit.SendApprovalDecisionAsync(pending.ApprovalId, approved: true, TestContext.Current.CancellationToken)).Should().Be(1);

        CallToolResult batchResult = await batchTask.WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);
        batchResult.IsError.Should().NotBe(true);
        revit.ApprovalRequests.Should().ContainSingle("execute_batch must prompt exactly once for the whole batch");
    }

    private static ToolCallResult WriteResponder(
        ToolCallParams call,
        ApprovalStateMachine stateMachine,
        int createCount,
        int modifyCount,
        int deleteCount,
        string summary)
    {
        var egress = new EgressFilter(PrivacyLevel.Protected, new AliasTable());
        bool approvedInRevit = stateMachine.TryConsumeGrant(call.CallId, call.Tool);
        if (!approvedInRevit)
        {
            var ex = new BimproxyException(
                ErrorCodes.ConfirmationRequired,
                "Approve in Revit mode is enabled for Write operations.",
                "Waiting for the user to approve or refuse this change in the BIMproxy window in Revit.",
                ErrorDetails.Technical(
                    ("summary", summary),
                    ("createCount", createCount.ToString(CultureInfo.InvariantCulture)),
                    ("modifyCount", modifyCount.ToString(CultureInfo.InvariantCulture)),
                    ("deleteCount", deleteCount.ToString(CultureInfo.InvariantCulture)),
                    ("reversible", deleteCount == 0 ? "true" : "false"),
                    ("effectiveRisk", "write"),
                    ("reason", "Approve in Revit mode is enabled for Write operations."),
                    ("tool", call.Tool),
                    ("approvalTarget", ApprovalProtocol.RevitApprovalTarget)));
            return egress.Failure(ex, call.CallId);
        }

        var response = new ToolResponse<WriteResult<CreateLevelResult>>(
            new WriteResult<CreateLevelResult>(
                new CreateLevelResult(new LevelInfo(new ElementRef(900, "u-900"), new ModelText("L02", false, DataClass.Technical), 6.4, false), FloorPlanView: null),
                DryRun: false,
                Summary: summary,
                Created: [new ElementRef(900, "u-900")],
                Modified: [],
                Deleted: [],
                Changes: [],
                TotalChanges: 0,
                Undo: UndoAvailability.ForCall(call.CallId)),
            new DocumentRef("fakedoc", new ModelText("Fake.rvt", false, DataClass.FilePath, Aliases.File), true),
            "fakedoc.epoch.2",
            UnitsInfo.MetresProject,
            CreateLevelTool.Descriptor.UntrustedFields,
            []);
        return egress.Success(response, ContractsJsonContext.Default.ToolResponseWriteResultCreateLevelResult);
    }

    private static JsonDocument Parse(CallToolResult result) =>
        JsonDocument.Parse(result.Content.OfType<TextContentBlock>().Single().Text);

    private Task<McpClient> StartServerAsync(int? approvalTimeoutMs = null)
    {
        string serverDll = Path.Combine(AppContext.BaseDirectory, "BIMproxy.Server.dll");
        var env = new Dictionary<string, string?>
        {
            ["BIMPROXY_SESSIONS_DIR"] = _sessions,
            ["BIMPROXY_LOG_DIR"] = _logs,
        };
        if (approvalTimeoutMs is { } ms)
        {
            env[ServerApprovalWaiter.ApprovalTimeoutMsVariable] = ms.ToString(CultureInfo.InvariantCulture);
        }

        var transport = new StdioClientTransport(new StdioClientTransportOptions
        {
            Name = "bimproxy-approval-test",
            Command = "dotnet",
            Arguments = [serverDll],
            EnvironmentVariables = env,
        });
        return McpClient.CreateAsync(transport, cancellationToken: TestContext.Current.CancellationToken);
    }
}
