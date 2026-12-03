// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Text.Json;
using System.Threading.Tasks;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Contracts.Responses;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Privacy;
using BIMproxy.Core.Writes;
using BIMproxy.Server.Tools;

namespace BIMproxy.Server.Tests;

/// <summary>Write pipeline hardening (foundation audit): the server side of the approval flow.</summary>
public sealed class WriteHardeningTests
{
    private static ToolCallResult ConfirmationRequiredForRevitApproval(EgressFilter egress) =>
        egress.Failure(
            new BimproxyException(
                ErrorCodes.ConfirmationRequired,
                "Approve in Revit mode is enabled for Write operations.",
                "Waiting for the user.",
                ErrorDetails.Technical(
                    ("summary", "Change 3 elements."),
                    ("createCount", "0"),
                    ("modifyCount", "3"),
                    ("deleteCount", "0"),
                    ("reversible", "true"),
                    ("approvalTarget", ApprovalProtocol.RevitApprovalTarget),
                    ("tool", "modify_elements"),
                    ("planFingerprint", "c0:m3:d0:k0:abcd1234"))),
            "call-1");

    private static async Task<(ToolCallResult Result, int Replays)> RunAsync(ApprovalWaitOutcome outcome)
    {
        var egress = EgressFilter.ForServer();
        var flow = new ConfirmationFlow(egress);
        using JsonDocument arguments = JsonDocument.Parse("{\"ids\":[1,2,3],\"operation\":\"move\"}");
        int replays = 0;

        ToolCallResult result = await flow.HandleIfRequiredAsync(
            ConfirmationRequiredForRevitApproval(egress),
            arguments.RootElement.Clone(),
            "call-1",
            elicitAsync: null,
            (_, _) =>
            {
                replays++;
                return Task.FromResult(new ToolCallResult([ContentBlock.FromText("{}")], false));
            },
            TestContext.Current.CancellationToken,
            (_, _, _) => Task.FromResult(outcome));
        return (result, replays);
    }

    [Fact]
    public async Task When_the_approval_card_cannot_be_delivered_the_error_says_so_and_nobody_refused()
    {
        (ToolCallResult result, int replays) = await RunAsync(ApprovalWaitOutcome.Unavailable);

        replays.Should().Be(0);
        result.IsError.Should().BeTrue();
        string text = result.Content[0].Text!;
        text.Should().Contain(ErrorCodes.RevitBusy).And.Contain("BIMproxy window");
        text.Should().NotContain(ErrorCodes.ConfirmationDeclined);
        text.Should().NotContain("refused");
    }

    [Fact]
    public async Task A_refusal_and_a_timeout_stay_confirmation_declined_and_an_approval_replays_once()
    {
        (ToolCallResult refused, int refusedReplays) = await RunAsync(ApprovalWaitOutcome.Refused);
        (ToolCallResult timedOut, int timedOutReplays) = await RunAsync(ApprovalWaitOutcome.TimedOut);
        (ToolCallResult approved, int approvedReplays) = await RunAsync(ApprovalWaitOutcome.Approved);

        refused.Content[0].Text.Should().Contain(ErrorCodes.ConfirmationDeclined).And.Contain("refused");
        timedOut.Content[0].Text.Should().Contain(ErrorCodes.ConfirmationDeclined).And.Contain("timed out");
        approved.IsError.Should().BeFalse();
        (refusedReplays, timedOutReplays, approvedReplays).Should().Be((0, 0, 1));
    }
}
