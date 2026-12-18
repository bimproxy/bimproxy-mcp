// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Analysis;
using BIMproxy.Contracts.Tools.Documents;
using BIMproxy.Contracts.Tools.Elements;
using BIMproxy.Contracts.Tools.Exports;
using BIMproxy.Contracts.Tools.Levels;
using BIMproxy.Contracts.Tools.Meta;
using BIMproxy.Contracts.Tools.Views;
using BIMproxy.Contracts.Tools.Vision;
using BIMproxy.Core;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Execution;
using BIMproxy.Core.Privacy;
using BIMproxy.Core.Writes;
using BIMproxy.Server.Revit;
using BIMproxy.Server.Tools;
using BIMproxy.Transport.Discovery;
using BIMproxy.Transport.Rpc;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace BIMproxy.Server.Tests;

/// <summary>Tests of the MCP server hardening that follows the foundation audit.</summary>
public sealed class AuditHardeningTests : IAsyncLifetime
{
    private static readonly ToolDescriptor FakeSheetWriteTool = new(
        name: "create_fake_sheet",
        version: 1,
        toolset: Toolsets.Sheets,
        risk: RiskLevel.Write,
        title: "Create fake sheet",
        description: "Test-only optional write tool.",
        requestType: typeof(CreateLevelRequest),
        resultType: typeof(WriteResult<CreateLevelResult>),
        modelFields: [new("document.title", DataClass.FilePath)],
        typicalResponseSize: "about 500 bytes");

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

    // ---- user-only confirmation ----------------------------------------------------------------------------------

    [Fact]
    public async Task Elicitation_client_cannot_confirm_for_the_user_the_ai_confirm_is_removed_and_added_back_after_accept()
    {
        await using Harness h = Harness.Create(_sessions, ConfirmingResponder);
        int prompts = 0;

        CallToolResult result = await h.CallAsync(
            DeleteElementsTool.Name,
            new { ids = new[] { 311L }, confirm = true, idempotencyKey = "k-strip-1" },
            elicit: (_, _) =>
            {
                prompts++;
                return ValueTask.FromResult(Accepted());
            });

        result.IsError.Should().NotBe(true);
        prompts.Should().Be(1, "the user was asked although the AI claimed to have confirmed");
        ToolCallParams[] calls = h.Revit.Calls.ToArray();
        calls.Should().HaveCount(2);
        calls[0].Arguments.TryGetProperty("confirm", out _).Should().BeFalse("the AI-supplied confirm never reaches Revit");
        calls[1].Arguments.GetProperty("confirm").GetBoolean().Should().BeTrue();
        calls[1].Arguments.GetProperty("idempotencyKey").GetString().Should().Be("k-strip-1");
    }

    [Fact]
    public async Task Elicitation_client_declining_leaves_an_ai_confirmed_write_unapplied()
    {
        await using Harness h = Harness.Create(_sessions, ConfirmingResponder);

        CallToolResult result = await h.CallAsync(
            DeleteElementsTool.Name,
            new { ids = new[] { 311L }, confirm = true },
            elicit: (_, _) => ValueTask.FromResult(new ElicitResult { Action = "decline" }));

        ErrorCode(result).Should().Be(ErrorCodes.ConfirmationDeclined);
        h.Revit.Calls.Should().ContainSingle().Which.Arguments.TryGetProperty("confirm", out _).Should().BeFalse();
    }

    [Fact]
    public async Task Client_that_cannot_elicit_keeps_the_ai_supplied_confirm()
    {
        await using Harness h = Harness.Create(_sessions, ConfirmingResponder);

        CallToolResult result = await h.CallAsync(DeleteElementsTool.Name, new { ids = new[] { 311L }, confirm = true });

        result.IsError.Should().NotBe(true);
        h.Revit.Calls.Should().ContainSingle().Which.Arguments.GetProperty("confirm").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task Elicitation_client_execute_batch_loses_the_confirm_of_the_batch_and_of_each_step()
    {
        await using Harness h = Harness.Create(_sessions, ConfirmingResponder);
        var args = new
        {
            confirm = true,
            operations = new object[]
            {
                new { tool = "delete_level", arguments = new { id = 5, confirm = true } },
                new { tool = "create_level", arguments = new { name = "L", elevation = 3.0 } },
            },
        };

        CallToolResult result = await h.CallAsync(ExecuteBatchTool.Name, args, elicit: (_, _) => ValueTask.FromResult(Accepted()));

        result.IsError.Should().NotBe(true);
        ToolCallParams[] calls = h.Revit.Calls.ToArray();
        calls.Should().HaveCount(2);
        calls[0].Arguments.TryGetProperty("confirm", out _).Should().BeFalse();
        JsonElement[] steps = calls[0].Arguments.GetProperty("operations").EnumerateArray().ToArray();
        steps[0].GetProperty("arguments").TryGetProperty("confirm", out _).Should().BeFalse();
        steps[0].GetProperty("arguments").GetProperty("id").GetInt32().Should().Be(5);
        steps[1].GetProperty("arguments").GetProperty("name").GetString().Should().Be("L");
        calls[1].Arguments.GetProperty("confirm").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task Elicitation_client_run_write_tool_inner_arguments_lose_the_confirm()
    {
        await using Harness h = Harness.Create(_sessions, ConfirmingResponder, catalog: new McpToolCatalog([.. ToolCatalog.All, FakeSheetWriteTool]));

        CallToolResult result = await h.CallAsync(
            GatewayTools.RunWriteToolName,
            new { tool = FakeSheetWriteTool.Name, arguments = new { name = "L", elevation = 1.0, confirm = true } },
            elicit: (_, _) => ValueTask.FromResult(Accepted()));

        result.IsError.Should().NotBe(true);
        ToolCallParams[] calls = h.Revit.Calls.ToArray();
        calls.Should().HaveCount(2);
        calls[0].Tool.Should().Be(FakeSheetWriteTool.Name);
        calls[0].Arguments.TryGetProperty("confirm", out _).Should().BeFalse();
        calls[1].Arguments.GetProperty("confirm").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public void StripAiConfirm_leaves_other_arguments_and_tools_alone()
    {
        JsonElement args = Json("""{"ids":[1],"confirm":false,"operations":[{"tool":"x","arguments":{"confirm":true}}]}""");

        JsonElement plain = ConfirmationFlow.StripAiConfirm("delete_elements", args);
        plain.TryGetProperty("confirm", out _).Should().BeFalse();
        plain.GetProperty("operations")[0].GetProperty("arguments").GetProperty("confirm").GetBoolean().Should().BeTrue("only execute_batch has steps");

        JsonElement untouched = Json("""{"ids":[1]}""");
        ConfirmationFlow.StripAiConfirm("delete_elements", untouched).GetRawText().Should().Be(untouched.GetRawText());
    }

    // ---- gateways ------------------------------------------------------------------------------------------------

    [Fact]
    public void Run_tool_is_a_pure_read_gateway_and_view_tools_with_side_effects_go_through_run_write_tool()
    {
        GatewayTools.RunTool.Annotations.ReadOnly.Should().BeTrue();
        GatewayTools.RunTool.Annotations.Idempotent.Should().BeTrue();
        GatewayTools.RunWriteTool.Annotations.ReadOnly.Should().BeFalse();

        OptionalToolGateway.CallWith(ExportTools.Export).Should().Be(GatewayTools.RunWriteToolName);
        OptionalToolGateway.CallWith(ViewSetupTools.ShowElements).Should().Be(GatewayTools.RunWriteToolName);
        foreach (ToolDescriptor d in ToolCatalog.All.Where(d => d.Toolset != Toolsets.Core && !d.ExecutesInServer))
        {
            (OptionalToolGateway.CallWith(d) == GatewayTools.RunToolName).Should().Be(
                d.Risk == RiskLevel.Read,
                "{0} has risk {1}: only pure reads are reachable through the read-only gateway",
                d.Name,
                d.Risk);
        }
    }

    [Fact]
    public async Task Export_is_refused_by_run_tool_and_runs_through_run_write_tool_and_describe_tool_says_so()
    {
        await using Harness h = Harness.Create(_sessions, _ => FakeRevitHost.CannedResult());

        CallToolResult refused = await h.CallAsync(GatewayTools.RunToolName, new { tool = ExportTools.ExportName, arguments = new { format = "pdf" } });
        ErrorCode(refused).Should().Be(ErrorCodes.InvalidArguments);
        Text(refused).Should().Contain("run_write_tool");
        h.Revit.Calls.Should().BeEmpty();

        CallToolResult allowed = await h.CallAsync(GatewayTools.RunWriteToolName, new { tool = ExportTools.ExportName, arguments = new { format = "pdf" } });
        allowed.IsError.Should().NotBe(true);
        h.Revit.Calls.Should().ContainSingle().Which.Tool.Should().Be(ExportTools.ExportName);

        CallToolResult described = await h.CallAsync(GatewayTools.DescribeToolName, new { tool = ViewSetupTools.ShowElementsName });
        using JsonDocument doc = JsonDocument.Parse(Text(described));
        doc.RootElement.GetProperty("data").GetProperty("callWith").GetString().Should().Be(GatewayTools.RunWriteToolName);
    }

    // ---- approve in Revit regardless of risk ---------------------------------------------------------------------

    [Fact]
    public async Task Export_overwrite_with_approve_in_revit_shows_the_approval_and_the_retry_carries_the_grant()
    {
        ServerApprovalWaiter? waiter = null;
        var shown = new List<ApprovalRequestMessage>();
        await using Harness h = Harness.Create(
            _sessions,
            call =>
            {
                bool confirmed = call.Arguments.TryGetProperty("confirm", out JsonElement c) && c.ValueKind == JsonValueKind.True;
                return confirmed
                    ? FakeRevitHost.CannedResult()
                    : Egress.Failure(
                        new BimproxyException(
                            ErrorCodes.ConfirmationRequired,
                            "A file of the same name exists.",
                            "Wait for the approval in Revit.",
                            ErrorDetails.Technical(
                                ("summary", "Overwrite 1 file."),
                                ("createCount", "0"),
                                ("modifyCount", "0"),
                                ("deleteCount", "0"),
                                ("reversible", "false"),
                                ("effectiveRisk", "view"),
                                ("tool", ExportTools.ExportName),
                                ("approvalTarget", ApprovalProtocol.RevitApprovalTarget))),
                        call.CallId);
            },
            onApproval: request =>
            {
                shown.Add(request);
                _ = waiter!.TryComplete(request.ApprovalId, approved: true);
            },
            createWaiter: w => waiter = w);

        CallToolResult result = await h.CallAsync(GatewayTools.RunWriteToolName, new { tool = ExportTools.ExportName, arguments = new { format = "pdf" } });

        result.IsError.Should().NotBe(true);
        shown.Should().ContainSingle().Which.Tool.Should().Be(ExportTools.ExportName);
        ToolCallParams[] calls = h.Revit.Calls.ToArray();
        calls.Should().HaveCount(2);
        calls[1].Arguments.GetProperty("confirm").GetBoolean().Should().BeTrue();
    }

    // ---- timeouts ------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_long_running_tool_gets_the_long_timeout_and_a_default_tool_does_not()
    {
        BimproxyLimits limits = BimproxyLimits.Default with { CallTimeout = TimeSpan.FromMilliseconds(300), LongCallTimeout = TimeSpan.FromSeconds(15) };
        int served = 0;
        await using Harness h = Harness.Create(_sessions, asyncResponder: async (_, _, ct) =>
        {
            // The first call only opens the connection to the fake Revit (cold pipe and JSON paths on a loaded machine
            // can take longer than the 300 ms default timeout under test): it answers at once, so the timing below
            // measures the call and not the connection set-up.
            if (Interlocked.Increment(ref served) > 1)
            {
                await Task.Delay(2500, ct);
            }

            return FakeRevitHost.CannedResult();
        }, limits: limits);

        CallToolResult warmUp = await h.CallAsync(GatewayTools.RunToolName, new { tool = AnalysisTools.FindClashesName, arguments = new { } });
        warmUp.IsError.Should().NotBe(true);

        CallToolResult slow = await h.CallAsync(ListLevelsTool.Name, new { });
        ErrorCode(slow).Should().Be(ErrorCodes.Timeout);

        AnalysisTools.FindClashes.LongRunning.Should().BeTrue();
        ExportTools.Export.LongRunning.Should().BeTrue();
        ExecuteBatchTool.Descriptor.LongRunning.Should().BeTrue();
        CallToolResult clashes = await h.CallAsync(GatewayTools.RunToolName, new { tool = AnalysisTools.FindClashesName, arguments = new { } });
        clashes.IsError.Should().NotBe(true);
    }

    [Fact]
    public async Task Progress_notifications_extend_the_deadline()
    {
        // Generous margins: the test suite runs next to other work and can starve this test for seconds. That a silent call
        // times out is proven by the other timeout tests. The first call only opens the connection (its cold start must
        // not eat the silence limit); the measured call then does 7.5 s of work, longer than the 6 s limit, with a
        // progress every 2.5 s (3.5 s of slack).
        BimproxyLimits limits = BimproxyLimits.Default with { CallTimeout = TimeSpan.FromSeconds(6) };
        int served = 0;
        await using Harness h = Harness.Create(_sessions, asyncResponder: async (call, notifications, ct) =>
        {
            if (Interlocked.Increment(ref served) == 1)
            {
                return FakeRevitHost.CannedResult();
            }

            for (int i = 1; i <= 3; i++)
            {
                await Task.Delay(2500, ct);
                JsonElement payload = JsonSerializer.SerializeToElement(new ProgressParams(call.CallId, i, 3), ContractsJsonContext.Default.ProgressParams);
                notifications.TrySendNotification(IpcProtocol.ProgressMethod, payload);
            }

            return FakeRevitHost.CannedResult();
        }, limits: limits);

        (await h.CallAsync(ListLevelsTool.Name, new { })).IsError.Should().NotBe(true);
        CallToolResult result = await h.CallAsync(ListLevelsTool.Name, new { });

        result.IsError.Should().NotBe(true, "7.5 s of work with a progress every 2.5 s fits a 6 s silence limit");
    }

    // ---- timeout of a write --------------------------------------------------------------------------------------

    [Fact]
    public async Task A_write_that_times_out_says_the_change_may_have_been_applied_and_to_retry_with_the_same_key()
    {
        BimproxyLimits limits = BimproxyLimits.Default with { CallTimeout = TimeSpan.FromMilliseconds(250) };
        await using Harness h = Harness.Create(_sessions, asyncResponder: async (_, _, ct) =>
        {
            await Task.Delay(2000, ct);
            return FakeRevitHost.CannedResult();
        }, limits: limits);

        CallToolResult write = await h.CallAsync(DeleteElementsTool.Name, new { ids = new[] { 1L }, idempotencyKey = "k-timeout-1" });
        ErrorCode(write).Should().Be(ErrorCodes.Timeout);
        Hint(write).Should().Contain("may have been applied").And.Contain("idempotencyKey");

        CallToolResult read = await h.CallAsync(ListLevelsTool.Name, new { });
        ErrorCode(read).Should().Be(ErrorCodes.Timeout);
        Hint(read).Should().NotContain("may have been applied");
    }

    // ---- gateway connection errors -------------------------------------------------------------------------------

    [Fact]
    public async Task A_rejected_handshake_becomes_revit_unavailable_with_a_hint_and_never_an_exception()
    {
        await using var wrongToken = new FakeRevitHost(_sessions, publishedTokenOverride: "wrong-token");
        using var gateway = new RevitGateway(new SessionStore(_sessions), BimproxyLimits.Default, EgressFilter.ForServer(), NullLogger<RevitGateway>.Instance);
        using JsonDocument empty = JsonDocument.Parse("{}");

        ToolCallResult result = await gateway.CallToolAsync(ListLevelsTool.Name, empty.RootElement, "c1", null, TestContext.Current.CancellationToken);

        result.IsError.Should().BeTrue();
        using JsonDocument doc = JsonDocument.Parse(result.Content[0].Text!);
        doc.RootElement.GetProperty("error").GetProperty("code").GetString().Should().Be(ErrorCodes.RevitUnavailable);
        doc.RootElement.GetProperty("error").GetProperty("hint").GetString().Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task Notifying_the_circuit_state_never_throws_when_the_handshake_is_rejected()
    {
        await using var wrongToken = new FakeRevitHost(_sessions, publishedTokenOverride: "wrong-token");
        using var gateway = new RevitGateway(new SessionStore(_sessions), BimproxyLimits.Default, EgressFilter.ForServer(), NullLogger<RevitGateway>.Instance);

        await gateway.Invoking(g => g.NotifyCircuitStateAsync(CircuitBreakerStateNotification.Closed, TestContext.Current.CancellationToken))
            .Should().NotThrowAsync();
    }

    // ---- active document change before a write -------------------------------------------------------------------

    [Fact]
    public async Task A_write_without_document_id_is_refused_once_when_the_active_document_changed_since_the_last_call()
    {
        // The add-in compares the id the server sends with its active document; this fake does the same.
        string active = "fakedoc";
        await using Harness h = Harness.Create(_sessions, call =>
        {
            if (call.Tool == ListLevelsTool.Name)
            {
                return Ok("{\"document\":{\"documentId\":\"" + active + "\",\"isActive\":true},\"data\":{}}");
            }

            return call.ExpectedActiveDocumentId is { } expected && expected != active
                ? EgressFilter.ForServer().Failure(
                    new BimproxyException(
                        ErrorCodes.InvalidArguments,
                        "The active Revit document changed since your last call; nothing was changed.",
                        "Pass 'documentId' (the active one is now '" + active + "').",
                        ErrorDetails.Technical(("tool", call.Tool), ("activeDocumentId", active), ("previousDocumentId", expected))),
                    call.CallId)
                : FakeRevitHost.CannedResult();
        });

        (await h.CallAsync(ListLevelsTool.Name, new { })).IsError.Should().NotBe(true);
        h.Session.ActiveDocument.LastActiveDocumentId.Should().Be("fakedoc");

        // The user did not switch yet: the write goes through.
        (await h.CallAsync(DeleteElementsTool.Name, new { ids = new[] { 1L } })).IsError.Should().NotBe(true);

        active = "otherdoc";
        CallToolResult refused = await h.CallAsync(DeleteElementsTool.Name, new { ids = new[] { 2L } });
        ErrorCode(refused).Should().Be(ErrorCodes.InvalidArguments);
        Hint(refused).Should().Contain("documentId").And.Contain("otherdoc");
        h.Session.ActiveDocument.LastActiveDocumentId.Should().Be("otherdoc", "the refusal is the new baseline of the session");

        // Once told, the retry targets the new active document; naming the document needs no check at all.
        (await h.CallAsync(DeleteElementsTool.Name, new { ids = new[] { 2L } })).IsError.Should().NotBe(true);
        (await h.CallAsync(DeleteElementsTool.Name, new { ids = new[] { 3L }, documentId = "otherdoc" })).IsError.Should().NotBe(true);
    }

    [Fact]
    public async Task Dry_runs_and_writes_naming_their_document_do_not_trigger_the_active_document_check()
    {
        await using Harness h = Harness.Create(_sessions, _ => FakeRevitHost.CannedResult());
        (await h.CallAsync(ListLevelsTool.Name, new { })).IsError.Should().NotBe(true);

        await h.CallAsync(DeleteElementsTool.Name, new { ids = new[] { 1L }, dryRun = true });
        await h.CallAsync(DeleteElementsTool.Name, new { ids = new[] { 1L }, documentId = "fakedoc" });

        h.Revit.Calls.Should().NotContain(c => c.Tool == ListDocumentsTool.Name);
    }

    [Fact]
    public async Task The_active_document_check_before_a_write_makes_no_call_of_its_own()
    {
        await using Harness h = Harness.Create(_sessions, call => call.Tool switch
        {
            ListLevelsTool.Name => Ok("{\"document\":{\"documentId\":\"fakedoc\",\"isActive\":true},\"data\":{}}"),
            _ => FakeRevitHost.CannedResult(),
        });

        (await h.CallAsync(ListLevelsTool.Name, new { })).IsError.Should().NotBe(true);
        for (int i = 1; i <= 5; i++)
        {
            (await h.CallAsync(DeleteElementsTool.Name, new { ids = new[] { (long)i } })).IsError.Should().NotBe(true);
        }

        // One read and five writes: nothing else reaches Revit, and the id travels with each write.
        h.Revit.Calls.Select(c => c.Tool).Should().Equal([ListLevelsTool.Name, .. Enumerable.Repeat(DeleteElementsTool.Name, 5)]);
        h.Revit.Calls.Should().OnlyContain(c => !c.Internal);
        h.Revit.Calls.Where(c => c.Tool == DeleteElementsTool.Name).Should().OnlyContain(c => c.ExpectedActiveDocumentId == "fakedoc");
    }

    // ---- response cap --------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_response_above_the_cap_becomes_limit_exceeded_with_a_pagination_hint()
    {
        BimproxyLimits limits = BimproxyLimits.Default with { MaxResponseChars = 1000 };
        await using Harness h = Harness.Create(_sessions, call => Ok("{\"data\":{\"items\":[\"" + new string('x', 5000) + "\"]}}"), limits: limits);

        CallToolResult result = await h.CallAsync(ListLevelsTool.Name, new { });

        ErrorCode(result).Should().Be(ErrorCodes.LimitExceeded);
        Hint(result).Should().Contain("smaller 'limit'").And.Contain("fields");
        Text(result).Length.Should().BeLessThan(1000);
    }

    [Fact]
    public async Task A_response_below_the_cap_is_returned_unchanged()
    {
        await using Harness h = Harness.Create(_sessions, _ => FakeRevitHost.CannedResult());

        CallToolResult result = await h.CallAsync(ListLevelsTool.Name, new { });

        result.IsError.Should().NotBe(true);
        Text(result).Should().Contain("Level 0");
        BimproxyLimits.Default.MaxResponseChars.Should().Be(100_000);
        BimproxyLimits.Default.ResponseBudgetChars.Should().Be(50_000);
    }

    // ---- cursors -------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_cursor_is_short_bound_to_its_call_and_unwrapped_for_revit()
    {
        await using Harness h = Harness.Create(_sessions, call => PageWithCursor("RAW-CURSOR-1"));

        string cursor = NextCursor(await h.CallAsync(ListDocumentsTool.Name, new { limit = 1 }));
        cursor.Should().StartWith(CursorBinder.Prefix);
        cursor.Length.Should().BeLessThan(40);
        cursor.Should().NotContain("RAW-CURSOR-1");

        // Same tool, same document and filters (the page size may change): accepted and unwrapped.
        (await h.CallAsync(ListDocumentsTool.Name, new { limit = 5, cursor })).IsError.Should().NotBe(true);
        h.Revit.Calls.Last().Arguments.GetProperty("cursor").GetString().Should().Be("RAW-CURSOR-1");
        h.Revit.Calls.Last().Arguments.GetProperty("limit").GetInt32().Should().Be(5);
    }

    [Theory]
    [InlineData("other_document")]
    [InlineData("other_filters")]
    [InlineData("other_tool")]
    [InlineData("not_issued")]
    [InlineData("tampered")]
    public async Task A_cursor_replayed_on_another_call_is_refused_without_reaching_revit(string mismatch)
    {
        await using Harness h = Harness.Create(_sessions, call => PageWithCursor("RAW-CURSOR-1"));
        string cursor = NextCursor(await h.CallAsync(ListDocumentsTool.Name, new { limit = 1 }));
        int calls = h.Revit.Calls.Count;

        CallToolResult result = mismatch switch
        {
            "other_document" => await h.CallAsync(ListDocumentsTool.Name, new { cursor, documentId = "doc-b" }),
            "other_filters" => await h.CallAsync(ListDocumentsTool.Name, new { cursor, includeLinked = true }),
            "other_tool" => await h.CallAsync(ListLevelsTool.Name, new { cursor }),
            "not_issued" => await h.CallAsync(ListDocumentsTool.Name, new { cursor = "o1:5" }),
            _ => await h.CallAsync(ListDocumentsTool.Name, new { cursor = cursor[..^1] + (cursor[^1] == 'A' ? "B" : "A") }),
        };

        ErrorCode(result).Should().Be(ErrorCodes.InvalidArguments);
        Hint(result).Should().Contain("nextCursor");
        h.Revit.Calls.Count.Should().Be(calls);
    }

    [Fact]
    public void A_cursor_of_another_server_run_is_refused()
    {
        var first = new CursorBinder([.. Enumerable.Repeat((byte)1, 32)]);
        var second = new CursorBinder([.. Enumerable.Repeat((byte)2, 32)]);
        JsonElement args = Json("""{"limit":1}""");
        string cursor = first.Seal("list_documents", args, "doc-a", "RAW");

        second.TryUnbind("list_documents", Json($$"""{"cursor":"{{cursor}}"}"""), "doc-a", "c1", out _).Should().NotBeNull();
        first.TryUnbind("list_documents", Json($$"""{"cursor":"{{cursor}}"}"""), "doc-a", "c1", out JsonElement unwrapped).Should().BeNull();
        unwrapped.GetProperty("cursor").GetString().Should().Be("RAW");
    }

    // ---- describe_capabilities -----------------------------------------------------------------------------------

    [Fact]
    public async Task Describe_capabilities_is_compact_without_annotations_and_can_be_limited_to_one_toolset()
    {
        await using Harness h = Harness.Create(_sessions, _ => FakeRevitHost.CannedResult());

        CallToolResult all = await h.CallAsync(DescribeCapabilitiesTool.Name, new { });
        string allText = Text(all);
        allText.Should().NotContain("\"annotations\"");

        // Size before the change: the same answer plus the annotations of every tool.
        int annotationBytes = 0;
        foreach (ToolDescriptor d in ToolCatalog.All)
        {
            annotationBytes += ",\"annotations\":".Length + JsonSerializer.Serialize(d.Annotations, ContractsJsonContext.Default.ToolAnnotations).Length;
        }

        int before = allText.Length + annotationBytes;
        int after = allText.Length;
        after.Should().BeLessThan(before * 6 / 10, "dropping the per-tool annotations saves at least 40% (measured 26357 -> 13432 characters) ({0} -> {1})", before, after);
        after.Should().BeLessThan(17_500, "budget of the complete list ({0} characters)", after);

        CallToolResult one = await h.CallAsync(DescribeCapabilitiesTool.Name, new { toolset = Toolsets.Sheets });
        using JsonDocument doc = JsonDocument.Parse(Text(one));
        JsonElement[] toolsets = doc.RootElement.GetProperty("data").GetProperty("toolsets").EnumerateArray().ToArray();
        toolsets.Should().ContainSingle().Which.GetProperty("name").GetString().Should().Be(Toolsets.Sheets);
        Text(one).Length.Should().BeLessThan(after / 4);
        Text(one).Length.Should().BeLessThan(2_000, "budget of one toolset (measured 639 characters for sheets)");

        ErrorCode(await h.CallAsync(DescribeCapabilitiesTool.Name, new { toolset = "nope" })).Should().Be(ErrorCodes.InvalidArguments);
    }

    [Fact]
    public async Task Describe_capabilities_of_a_toolset_carries_a_one_sentence_summary_per_tool_and_the_full_list_does_not()
    {
        await using Harness h = Harness.Create(_sessions, _ => FakeRevitHost.CannedResult());

        string all = Text(await h.CallAsync(DescribeCapabilitiesTool.Name, new { }));
        all.Should().NotContain("\"summary\"");

        string views = Text(await h.CallAsync(DescribeCapabilitiesTool.Name, new { toolset = Toolsets.Views }));
        using JsonDocument doc = JsonDocument.Parse(views);
        JsonElement[] tools = doc.RootElement.GetProperty("data").GetProperty("toolsets")[0].GetProperty("tools").EnumerateArray().ToArray();
        tools.Should().NotBeEmpty();
        foreach (JsonElement tool in tools)
        {
            string summary = tool.GetProperty("summary").GetString()!;
            summary.Should().NotBeEmpty().And.NotContain(". ");
            summary.Length.Should().BeLessThanOrEqualTo(160);
            ToolCatalog.All.Single(d => d.Name == tool.GetProperty("name").GetString()).Description.Should().StartWith(summary.TrimEnd('.'));
        }

        views.Length.Should().BeLessThan(6_000, "budget of one toolset with summaries ({0} characters)", views.Length);
    }

    [Fact]
    public async Task Describe_tool_describes_several_tools_in_one_call_and_keeps_the_single_tool_shape()
    {
        await using Harness h = Harness.Create(_sessions, _ => FakeRevitHost.CannedResult());

        using JsonDocument many = JsonDocument.Parse(Text(await h.CallAsync(GatewayTools.DescribeToolName, new { tools = new[] { CreateViewTool.Name, CreateSectionTool.Name } })));
        JsonElement[] items = many.RootElement.GetProperty("data").EnumerateArray().ToArray();
        items.Select(i => i.GetProperty("name").GetString()).Should().Equal(CreateViewTool.Name, CreateSectionTool.Name);
        items.Should().OnlyContain(i => i.GetProperty("inputSchema").ValueKind == JsonValueKind.Object && i.GetProperty("callWith").GetString() == GatewayTools.RunWriteToolName);

        using JsonDocument one = JsonDocument.Parse(Text(await h.CallAsync(GatewayTools.DescribeToolName, new { tool = CreateSectionTool.Name })));
        one.RootElement.GetProperty("data").GetProperty("name").GetString().Should().Be(CreateSectionTool.Name);
    }

    [Fact]
    public async Task Describe_tool_needs_exactly_one_of_tool_and_tools_and_at_most_ten_names()
    {
        await using Harness h = Harness.Create(_sessions, _ => FakeRevitHost.CannedResult());

        ErrorCode(await h.CallAsync(GatewayTools.DescribeToolName, new { })).Should().Be(ErrorCodes.InvalidArguments);
        ErrorCode(await h.CallAsync(GatewayTools.DescribeToolName, new { tool = CreateViewTool.Name, tools = new[] { CreateSectionTool.Name } })).Should().Be(ErrorCodes.InvalidArguments);
        ErrorCode(await h.CallAsync(GatewayTools.DescribeToolName, new { tools = Array.Empty<string>() })).Should().Be(ErrorCodes.InvalidArguments);
        ErrorCode(await h.CallAsync(GatewayTools.DescribeToolName, new { tools = Enumerable.Repeat(CreateViewTool.Name, 11).ToArray() })).Should().Be(ErrorCodes.InvalidArguments);
    }

    [Fact]
    public async Task Describe_tool_with_an_unknown_name_fails_as_a_whole_and_lists_the_unknown_names()
    {
        await using Harness h = Harness.Create(_sessions, _ => FakeRevitHost.CannedResult());

        CallToolResult result = await h.CallAsync(GatewayTools.DescribeToolName, new { tools = new[] { CreateViewTool.Name, "no_such_tool", "other_missing" } });

        ErrorCode(result).Should().Be(ErrorCodes.ToolNotFound);
        Text(result).Should().Contain("no_such_tool").And.Contain("other_missing").And.NotContain("\"inputSchema\"");
    }

    [Fact]
    public async Task The_json_path_of_an_invalid_argument_of_create_section_is_visible_to_the_ai_through_run_write_tool()
    {
        // Same error as the add-in: Parse fails before the document is resolved, so the details go through ForUnresolvedDocument.
        await using Harness h = Harness.Create(
            _sessions,
            call => EgressFilter.ForServer().Failure(
                new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "Arguments do not match the tool input schema (unknown property, wrong type or invalid value).",
                    "Check the input schema of 'create_section' and retry with valid arguments.",
                    ErrorDetails.ForUnresolvedDocument(ErrorDetails.Technical(("path", "$.modelVersion")))),
                call.CallId));

        CallToolResult result = await h.CallAsync(
            GatewayTools.RunWriteToolName,
            new { tool = CreateSectionTool.Name, arguments = new { modelVersion = "x", ids = new[] { 1 } } });

        ErrorCode(result).Should().Be(ErrorCodes.InvalidArguments);
        Text(result).Should().Contain("$.modelVersion").And.NotContain("MASKED");
    }

    [Fact]
    public async Task A_detail_carrying_model_text_of_an_unresolved_document_error_is_still_masked()
    {
        await using Harness h = Harness.Create(
            _sessions,
            call => EgressFilter.ForServer().Failure(
                new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "Invalid.",
                    "Fix it.",
                    ErrorDetails.ForUnresolvedDocument(ErrorDetails.Technical(("path", "$.modelVersion"), ("name", "Villa Secret")))),
                call.CallId));

        CallToolResult result = await h.CallAsync(
            GatewayTools.RunWriteToolName,
            new { tool = CreateSectionTool.Name, arguments = new { ids = new[] { 1 } } });

        Text(result).Should().Contain("$.modelVersion").And.Contain("[MASKED:FreeText:12]").And.NotContain("Villa Secret");
    }

    // ---- resources -----------------------------------------------------------------------------------------------

    [Fact]
    public void A_failed_resource_read_becomes_an_mcp_error_carrying_the_message_and_hint()
    {
        string envelope = """{"error":{"code":"revit_unavailable","message":"No Revit.","hint":"Start Revit."}}""";

        McpProtocolException ex = BimproxyMcpServer.ToProtocolException(envelope);

        ex.ErrorCode.Should().Be(McpErrorCode.InternalError);
        ex.Message.Should().Contain("revit_unavailable").And.Contain("No Revit.").And.Contain("Start Revit.");
        BimproxyMcpServer.ToProtocolException("""{"error":{"code":"invalid_arguments","message":"m","hint":"h"}}""").ErrorCode.Should().Be(McpErrorCode.InvalidParams);
        BimproxyMcpServer.ToProtocolException("not json").ErrorCode.Should().Be(McpErrorCode.InternalError);
    }

    [Fact]
    public async Task Reading_a_resource_whose_read_tool_fails_throws_instead_of_returning_an_error_body()
    {
        await using var revit = new FakeRevitHost(_sessions, _ => Egress.Failure(new BimproxyException(ErrorCodes.NoDocument, "No document is open.", "Open a model."), "c"));
        string serverDll = Path.Combine(AppContext.BaseDirectory, "BIMproxy.Server.dll");
        var transport = new StdioClientTransport(new StdioClientTransportOptions
        {
            Name = "bimproxy-resource-error-test",
            Command = "dotnet",
            Arguments = [serverDll],
            EnvironmentVariables = new Dictionary<string, string?> { ["BIMPROXY_SESSIONS_DIR"] = _sessions, ["BIMPROXY_LOG_DIR"] = _logs },
        });
        await using McpClient client = await McpClient.CreateAsync(transport, cancellationToken: TestContext.Current.CancellationToken);

        Func<Task> read = async () => await client.ReadResourceAsync("bimproxy://active/levels", cancellationToken: TestContext.Current.CancellationToken);

        (await read.Should().ThrowAsync<McpException>()).Which.Message.Should().NotBeNullOrWhiteSpace();
    }

    // ---- argument depth ------------------------------------------------------------------------------------------

    [Fact]
    public async Task Arguments_nested_deeper_than_the_limit_are_invalid_arguments_with_a_hint()
    {
        await using Harness h = Harness.Create(_sessions, _ => FakeRevitHost.CannedResult());
        string deep = new string('[', 40) + new string(']', 40);
        Dictionary<string, JsonElement> args = new() { ["ids"] = Json(deep) };

        CallToolResult result = await h.Bridge.CallAsync(DeleteElementsTool.Name, args, h.Session, "tests", TestContext.Current.CancellationToken);

        ErrorCode(result).Should().Be(ErrorCodes.InvalidArguments);
        Hint(result).Should().Contain("Flatten");
        h.Revit.Calls.Should().BeEmpty();
    }

    [Fact]
    public void Json_depth_counts_nesting_levels()
    {
        JsonDepth.Of(Json("1")).Should().Be(0);
        JsonDepth.Of(Json("{}")).Should().Be(1);
        JsonDepth.Of(Json("""{"a":[{"b":1}]}""")).Should().Be(3);
    }

    // ---- helpers -------------------------------------------------------------------------------------------------

    private static EgressFilter Egress { get; } = new(PrivacyLevel.Protected, new AliasTable());

    private static ToolCallResult ConfirmingResponder(ToolCallParams call)
    {
        bool confirmed = call.Arguments.TryGetProperty("confirm", out JsonElement c) && c.ValueKind == JsonValueKind.True;
        return confirmed
            ? FakeRevitHost.CannedResult()
            : Egress.Failure(
                new BimproxyException(
                    ErrorCodes.ConfirmationRequired,
                    "The change needs the user's confirmation.",
                    "Ask the user to confirm.",
                    ErrorDetails.Technical(
                        ("summary", "Delete 1 element(s)."),
                        ("createCount", "0"),
                        ("modifyCount", "0"),
                        ("deleteCount", "1"),
                        ("reversible", "false"),
                        ("effectiveRisk", "destructive"))),
                call.CallId);
    }

    private static ElicitResult Accepted() => new()
    {
        Action = "accept",
        Content = new Dictionary<string, JsonElement>(StringComparer.Ordinal) { ["approve"] = JsonDocument.Parse("true").RootElement.Clone() },
    };

    private static ToolCallResult Ok(string json) => new([Contracts.Ipc.ContentBlock.FromText(json)], IsError: false);

    private static ToolCallResult PageWithCursor(string cursor) =>
        Ok("{\"data\":{\"items\":[],\"total\":9,\"nextCursor\":\"" + cursor + "\"},\"document\":{\"documentId\":\"fakedoc\",\"title\":\"x\",\"isActive\":true}}");

    private static string NextCursor(CallToolResult result)
    {
        using JsonDocument doc = JsonDocument.Parse(Text(result));
        return doc.RootElement.GetProperty("data").GetProperty("nextCursor").GetString()!;
    }

    private static JsonElement Json(string text)
    {
        using JsonDocument doc = JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 128 });
        return doc.RootElement.Clone();
    }

    private static string Text(CallToolResult result) => result.Content.OfType<TextContentBlock>().Single().Text;

    private static string ErrorCode(CallToolResult result)
    {
        using JsonDocument doc = JsonDocument.Parse(Text(result));
        return doc.RootElement.GetProperty("error").GetProperty("code").GetString()!;
    }

    private static string Hint(CallToolResult result)
    {
        using JsonDocument doc = JsonDocument.Parse(Text(result));
        return doc.RootElement.GetProperty("error").GetProperty("hint").GetString()!;
    }

    private sealed class Harness : IAsyncDisposable
    {
        private Harness(FakeRevitHost revit, RevitGateway gateway, ToolCallBridge bridge)
        {
            Revit = revit;
            Gateway = gateway;
            Bridge = bridge;
        }

        public FakeRevitHost Revit { get; }

        public RevitGateway Gateway { get; }

        public ToolCallBridge Bridge { get; }

        public ToolsetSessionState Session { get; } = new();

        public static Harness Create(
            string sessions,
            Func<ToolCallParams, ToolCallResult>? responder = null,
            Func<ToolCallParams, IJsonRpcNotificationSender, CancellationToken, Task<ToolCallResult>>? asyncResponder = null,
            BimproxyLimits? limits = null,
            McpToolCatalog? catalog = null,
            Action<ApprovalRequestMessage>? onApproval = null,
            Action<ServerApprovalWaiter>? createWaiter = null)
        {
            BimproxyLimits effective = limits ?? BimproxyLimits.Default;
            McpToolCatalog effectiveCatalog = catalog ?? new McpToolCatalog();
            EgressFilter egress = EgressFilter.ForServer();
            var waiter = new ServerApprovalWaiter();
            createWaiter?.Invoke(waiter);
            var revit = new FakeRevitHost(sessions, responder, asyncResponder: asyncResponder, onApprovalRequest: onApproval);
            var gateway = new RevitGateway(new SessionStore(sessions), effective, egress, NullLogger<RevitGateway>.Instance);
            var serverTools = new ServerToolExecutor(effectiveCatalog, egress, gateway);
            var bridge = new ToolCallBridge(effectiveCatalog, gateway, serverTools, effective, egress, approvalWaiter: waiter);
            return new Harness(revit, gateway, bridge);
        }

        public Task<CallToolResult> CallAsync(
            string name,
            object arguments,
            Func<ElicitRequestParams, CancellationToken, ValueTask<ElicitResult>>? elicit = null)
        {
            JsonElement element = JsonSerializer.SerializeToElement(arguments);
            var dictionary = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (JsonProperty property in element.EnumerateObject())
            {
                dictionary[property.Name] = property.Value.Clone();
            }

            return Bridge.CallAsync(name, dictionary, Session, "tests", TestContext.Current.CancellationToken, elicit);
        }

        public async ValueTask DisposeAsync()
        {
            Gateway.Dispose();
            await Revit.DisposeAsync();
        }
    }
}
