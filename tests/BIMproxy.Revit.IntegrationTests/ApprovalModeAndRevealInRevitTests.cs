// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Tools.Documents;
using BIMproxy.Contracts.Tools.Levels;
using BIMproxy.Contracts.Tools.Meta;
using BIMproxy.Transport.Discovery;
using BIMproxy.Transport.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace BIMproxy.Revit.IntegrationTests;

/// <summary>
/// End-to-end Revit 2027 integration tests for optional "Approve in Revit" mode and one-shot reveal:
/// approval card approve / refuse / timeout without blocking Revit's main thread, single approval for
/// <c>execute_batch</c> with aggregated totals, and one-shot alias reveal for the next response only
/// (journaled with the alias, never the value in server logs).
/// </summary>
public sealed class ApprovalModeAndRevealInRevitTests
{
    private const string ApprovalModeMethod = IpcProtocol.DevMethodPrefix + "approvalMode";
    private const string RevealMethod = IpcProtocol.DevMethodPrefix + "reveal";
    private const string SetProjectInfoMethod = IpcProtocol.DevMethodPrefix + "setProjectInfo";
    private const string CapturePanelMethod = IpcProtocol.DevMethodPrefix + "capturePanel";
    private const string ApprovalTimeoutMsVariable = "BIMPROXY_APPROVAL_TIMEOUT_MS";
    private const int MaxMessageBytes = 16 * 1024 * 1024;

    [Fact]
    public async Task Approval_mode_approve_waits_without_blocking_reads_renders_card_and_journals()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();

        string captureDir = Path.Combine(Path.GetTempPath(), "bimproxy-approval-capture-" + Guid.NewGuid().ToString("N"));
        string? createdCallId = null;
        try
        {
            // Enable "Approve in Revit" for Write operations.
            JsonElement configured = await dev.Connection.SendRequestAsync(
                ApprovalModeMethod,
                ParseJson("{\"action\":\"configure\",\"enabled\":true,\"write\":true,\"destructive\":true,\"script\":true}"),
                TestContext.Current.CancellationToken);
            configured.GetProperty("enabled").GetBoolean().Should().BeTrue();

            string levelName = string.Concat("Approval_Approve_", Guid.NewGuid().ToString("N").AsSpan(0, 6));
            Task<CallToolResult> createTask = client.CallToolRoutedAsync(
                CreateLevelTool.Name,
                new Dictionary<string, object?>
                {
                    ["name"] = levelName,
                    ["elevation"] = 18.5,
                    ["idempotencyKey"] = "test-revit-approve-" + Guid.NewGuid().ToString("N"),
                },
                cancellationToken: TestContext.Current.CancellationToken).AsTask();

            // Wait until the BIMproxy window displays the pending approval card.
            JsonElement status = await WaitForPendingApprovalAsync(dev, TestContext.Current.CancellationToken);
            status.GetProperty("activeTool").GetString().Should().Be(CreateLevelTool.Name);
            // create_level creates the level and its floor plan.
            status.GetProperty("createCount").GetInt32().Should().BeGreaterThanOrEqualTo(1);
            status.GetProperty("reversible").GetBoolean().Should().BeTrue();

            // Revit's main thread must stay completely unblocked while the approval card waits.
            CallToolResult readWhileWaiting = await client.CallToolRoutedAsync(
                ListLevelsTool.Name,
                new Dictionary<string, object?>(),
                cancellationToken: TestContext.Current.CancellationToken);
            readWhileWaiting.IsError.Should().NotBe(true);
            createTask.IsCompleted.Should().BeFalse();

            // Render compact panel and approvals/settings pages while the approval card is visible.
            string escapedDir = JsonEncodedText.Encode(captureDir).ToString();
            JsonElement captured = await dev.Connection.SendRequestAsync(
                CapturePanelMethod,
                ParseJson("{\"theme\":\"light\",\"view\":\"all\",\"outputDirectory\":\"" + escapedDir + "\"}"),
                TestContext.Current.CancellationToken);
            captured.GetProperty("images").GetArrayLength().Should().BeGreaterThan(0);

            // Approve through PanelViewModel (exact same path as clicking Approve).
            JsonElement approved = await dev.Connection.SendRequestAsync(
                ApprovalModeMethod,
                ParseJson("{\"action\":\"approve\"}"),
                TestContext.Current.CancellationToken);
            approved.GetProperty("acted").GetBoolean().Should().BeTrue();
            approved.GetProperty("pendingCount").GetInt32().Should().Be(0);

            CallToolResult createResult = await createTask.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            createResult.IsError.Should().NotBe(true);
            using (JsonDocument doc = ParseResult(createResult))
            {
                createdCallId = doc.RootElement.GetProperty("data").GetProperty("undo").GetProperty("callId").GetString();
            }

            // Audit journal records approved-revit.
            JsonElement journal = await dev.Connection.SendRequestAsync(
                RevealMethod,
                ParseJson("{\"action\":\"recentJournal\"}"),
                TestContext.Current.CancellationToken);
            journal.GetProperty("recentJournal").EnumerateArray()
                .Any(e => e.GetProperty("tool").GetString() == CreateLevelTool.Name
                    && e.GetProperty("approval").GetString() == "approved-revit")
                .Should().BeTrue();
        }
        finally
        {
            _ = await dev.Connection.SendRequestAsync(
                ApprovalModeMethod,
                ParseJson("{\"action\":\"configure\",\"enabled\":false}"),
                TestContext.Current.CancellationToken);

            if (!string.IsNullOrEmpty(createdCallId))
            {
                _ = await client.CallToolRoutedAsync(
                    "undo_action",
                    new Dictionary<string, object?>
                    {
                        ["callId"] = createdCallId,
                        ["idempotencyKey"] = "test-revit-undo-" + Guid.NewGuid().ToString("N"),
                    },
                    cancellationToken: TestContext.Current.CancellationToken);
            }

            if (Directory.Exists(captureDir))
            {
                Directory.Delete(captureDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task Approval_mode_refuse_returns_confirmation_declined_and_journals()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();

        try
        {
            _ = await dev.Connection.SendRequestAsync(
                ApprovalModeMethod,
                ParseJson("{\"action\":\"configure\",\"enabled\":true,\"write\":true,\"destructive\":true,\"script\":true}"),
                TestContext.Current.CancellationToken);

            string levelName = string.Concat("Approval_Refuse_", Guid.NewGuid().ToString("N").AsSpan(0, 6));
            Task<CallToolResult> createTask = client.CallToolRoutedAsync(
                CreateLevelTool.Name,
                new Dictionary<string, object?>
                {
                    ["name"] = levelName,
                    ["elevation"] = 19.5,
                    ["idempotencyKey"] = "test-revit-refuse-" + Guid.NewGuid().ToString("N"),
                },
                cancellationToken: TestContext.Current.CancellationToken).AsTask();

            _ = await WaitForPendingApprovalAsync(dev, TestContext.Current.CancellationToken);

            JsonElement refused = await dev.Connection.SendRequestAsync(
                ApprovalModeMethod,
                ParseJson("{\"action\":\"refuse\"}"),
                TestContext.Current.CancellationToken);
            refused.GetProperty("acted").GetBoolean().Should().BeTrue();

            CallToolResult result = await createTask.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
            result.IsError.Should().BeTrue();
            using (JsonDocument doc = ParseResult(result))
            {
                doc.RootElement.GetProperty("error").GetProperty("code").GetString().Should().Be(ErrorCodes.ConfirmationDeclined);
            }

            // Verify level was NOT created and refusal was journaled.
            CallToolResult levels = await client.CallToolRoutedAsync(
                ListLevelsTool.Name,
                new Dictionary<string, object?>(),
                cancellationToken: TestContext.Current.CancellationToken);
            levels.Content.OfType<TextContentBlock>().Single().Text.Should().NotContain(levelName);

            JsonElement journal = await dev.Connection.SendRequestAsync(
                RevealMethod,
                ParseJson("{\"action\":\"recentJournal\"}"),
                TestContext.Current.CancellationToken);
            journal.GetProperty("recentJournal").EnumerateArray()
                .Any(e => e.GetProperty("tool").GetString() == CreateLevelTool.Name
                    && e.GetProperty("approval").GetString() == "refused-revit")
                .Should().BeTrue();
        }
        finally
        {
            _ = await dev.Connection.SendRequestAsync(
                ApprovalModeMethod,
                ParseJson("{\"action\":\"configure\",\"enabled\":false}"),
                TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task Approval_mode_timeout_returns_confirmation_declined_and_clears_card()
    {
        await using McpClient client = await StartServerAsync(approvalTimeoutMs: 1500);
        using ClientSession dev = await ConnectDevAsync();

        try
        {
            _ = await dev.Connection.SendRequestAsync(
                ApprovalModeMethod,
                ParseJson("{\"action\":\"configure\",\"enabled\":true,\"write\":true,\"destructive\":true,\"script\":true}"),
                TestContext.Current.CancellationToken);

            CallToolResult result = await client.CallToolRoutedAsync(
                CreateLevelTool.Name,
                new Dictionary<string, object?>
                {
                    ["name"] = string.Concat("Approval_Timeout_", Guid.NewGuid().ToString("N").AsSpan(0, 6)),
                    ["elevation"] = 20.5,
                    ["idempotencyKey"] = "test-revit-timeout-" + Guid.NewGuid().ToString("N"),
                },
                cancellationToken: TestContext.Current.CancellationToken);

            result.IsError.Should().BeTrue();
            using (JsonDocument doc = ParseResult(result))
            {
                JsonElement error = doc.RootElement.GetProperty("error");
                error.GetProperty("code").GetString().Should().Be(ErrorCodes.ConfirmationDeclined);
                error.GetProperty("details").GetProperty("reason").GetString().Should().Be("timeout");
            }

            JsonElement status = await dev.Connection.SendRequestAsync(
                ApprovalModeMethod,
                ParseJson("{\"action\":\"status\"}"),
                TestContext.Current.CancellationToken);
            status.GetProperty("pendingCount").GetInt32().Should().Be(0);
        }
        finally
        {
            _ = await dev.Connection.SendRequestAsync(
                ApprovalModeMethod,
                ParseJson("{\"action\":\"configure\",\"enabled\":false}"),
                TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task Execute_batch_is_approved_once_with_aggregated_totals()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();

        string? batchCallId = null;
        try
        {
            _ = await dev.Connection.SendRequestAsync(
                ApprovalModeMethod,
                ParseJson("{\"action\":\"configure\",\"enabled\":true,\"write\":true,\"destructive\":true,\"script\":true}"),
                TestContext.Current.CancellationToken);

            string suffix = Guid.NewGuid().ToString("N")[..6];
            Task<CallToolResult> batchTask = client.CallToolRoutedAsync(
                ExecuteBatchTool.Name,
                new Dictionary<string, object?>
                {
                    ["operations"] = new object[]
                    {
                        new Dictionary<string, object?>
                        {
                            ["tool"] = CreateLevelTool.Name,
                            ["arguments"] = new Dictionary<string, object?> { ["name"] = "Approval_B1_" + suffix, ["elevation"] = 21.0 },
                        },
                        new Dictionary<string, object?>
                        {
                            ["tool"] = CreateLevelTool.Name,
                            ["arguments"] = new Dictionary<string, object?> { ["name"] = "Approval_B2_" + suffix, ["elevation"] = 24.0 },
                        },
                    },
                    ["idempotencyKey"] = "test-revit-batch-" + Guid.NewGuid().ToString("N"),
                },
                cancellationToken: TestContext.Current.CancellationToken).AsTask();

            JsonElement status = await WaitForPendingApprovalAsync(dev, TestContext.Current.CancellationToken);
            status.GetProperty("activeTool").GetString().Should().Be(ExecuteBatchTool.Name);
            status.GetProperty("createCount").GetInt32().Should().Be(4, "two levels, each with its floor plan");
            status.GetProperty("reversible").GetBoolean().Should().BeTrue();

            _ = await dev.Connection.SendRequestAsync(
                ApprovalModeMethod,
                ParseJson("{\"action\":\"approve\"}"),
                TestContext.Current.CancellationToken);

            CallToolResult batchResult = await batchTask.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            batchResult.IsError.Should().NotBe(true);
            using (JsonDocument doc = ParseResult(batchResult))
            {
                batchCallId = doc.RootElement.GetProperty("data").GetProperty("undo").GetProperty("callId").GetString();
            }
        }
        finally
        {
            _ = await dev.Connection.SendRequestAsync(
                ApprovalModeMethod,
                ParseJson("{\"action\":\"configure\",\"enabled\":false}"),
                TestContext.Current.CancellationToken);

            if (!string.IsNullOrEmpty(batchCallId))
            {
                _ = await client.CallToolRoutedAsync(
                    "undo_action",
                    new Dictionary<string, object?>
                    {
                        ["callId"] = batchCallId,
                        ["idempotencyKey"] = "test-revit-batch-undo-" + Guid.NewGuid().ToString("N"),
                    },
                    cancellationToken: TestContext.Current.CancellationToken);
            }
        }
    }

    [Fact]
    public async Task One_shot_reveal_sends_alias_in_clear_for_next_response_only_then_masks_again_and_journals()
    {
        string logDir = Path.Combine(Path.GetTempPath(), "bimproxy-reveal-logs-" + Guid.NewGuid().ToString("N"));
        await using McpClient client = await StartServerAsync(logDirectory: logDir);
        using ClientSession dev = await ConnectDevAsync();

        try
        {
            const string canaryProject = "Tour Lumiere Reveal Canary 50";
            JsonElement infoResult = await dev.Connection.SendRequestAsync(
                SetProjectInfoMethod,
                ParseJson("{\"projectName\":\"" + canaryProject + "\"}"),
                TestContext.Current.CancellationToken);
            string projectKey = infoResult.GetProperty("projectKey").GetString()!;

            // 1. Baseline call: the file title is masked as FILE_n (get_document_info does not return Project
            // Information values, so the reveal is checked on the document title alias).
            const string realTitlePrefix = "BIMproxy-Test-";
            CallToolResult baseline = await client.CallToolRoutedAsync(
                GetDocumentInfoTool.Name,
                new Dictionary<string, object?>(),
                cancellationToken: TestContext.Current.CancellationToken);
            baseline.IsError.Should().NotBe(true);
            string baselineText = baseline.Content.OfType<TextContentBlock>().Single().Text;
            baselineText.Should().NotContain(realTitlePrefix);

            string projectAlias;
            using (JsonDocument doc = JsonDocument.Parse(baselineText))
            {
                projectAlias = doc.RootElement.GetProperty("document").GetProperty("title").GetString()!;
            }

            projectAlias.Should().StartWith("FILE_");

            // 2. Authorize one-shot reveal for this alias in the active MCP session.
            JsonElement revealed = await dev.Connection.SendRequestAsync(
                RevealMethod,
                ParseJson("{\"action\":\"authorize\",\"alias\":\"" + projectAlias + "\",\"projectKey\":\"" + projectKey + "\"}"),
                TestContext.Current.CancellationToken);
            revealed.GetProperty("authorized").GetBoolean().Should().BeTrue();
            revealed.GetProperty("isPending").GetBoolean().Should().BeTrue();

            // Audit journal contains a 'reveal' entry with the alias and never the real canary value.
            JsonElement journalEntry = revealed.GetProperty("recentJournal").EnumerateArray()
                .First(e => e.GetProperty("tool").GetString() == "reveal");
            journalEntry.GetProperty("approval").GetString().Should().Be("reveal");
            journalEntry.GetProperty("argumentsJson").GetString().Should().Contain(projectAlias).And.NotContain(realTitlePrefix);

            // 3. Next response in the same MCP session receives the value in clear.
            CallToolResult nextResponse = await client.CallToolRoutedAsync(
                GetDocumentInfoTool.Name,
                new Dictionary<string, object?>(),
                cancellationToken: TestContext.Current.CancellationToken);
            nextResponse.IsError.Should().NotBe(true);
            string nextText = nextResponse.Content.OfType<TextContentBlock>().Single().Text;
            nextText.Should().Contain(realTitlePrefix);

            // 4. Subsequent response in the same MCP session masks it again.
            CallToolResult subsequentResponse = await client.CallToolRoutedAsync(
                GetDocumentInfoTool.Name,
                new Dictionary<string, object?>(),
                cancellationToken: TestContext.Current.CancellationToken);
            subsequentResponse.IsError.Should().NotBe(true);
            string subsequentText = subsequentResponse.Content.OfType<TextContentBlock>().Single().Text;
            subsequentText.Should().NotContain(realTitlePrefix).And.Contain(projectAlias);

            // 5. Server logs never contain the revealed real value.
            if (Directory.Exists(logDir))
            {
                foreach (string logFile in Directory.GetFiles(logDir, "*", SearchOption.AllDirectories))
                {
                    ReadShared(logFile).Should().NotContain(realTitlePrefix);
                }
            }
        }
        finally
        {
            // Stop the server first: it keeps its log file open.
            await client.DisposeAsync();
            if (Directory.Exists(logDir))
            {
                Directory.Delete(logDir, recursive: true);
            }
        }
    }

    // The server is still running and writing its log: open it with shared access.
    private static string ReadShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static async Task<JsonElement> WaitForPendingApprovalAsync(ClientSession dev, CancellationToken cancellationToken)
    {
        DateTimeOffset deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(15);
        while (DateTimeOffset.UtcNow < deadline)
        {
            JsonElement status = await dev.Connection.SendRequestAsync(
                ApprovalModeMethod,
                ParseJson("{\"action\":\"status\"}"),
                cancellationToken);
            if (status.GetProperty("pendingCount").GetInt32() > 0)
            {
                return status;
            }

            await Task.Delay(100, cancellationToken);
        }

        throw new TimeoutException("Timed out waiting for the BIMproxy window approval card to appear.");
    }

    private static JsonDocument ParseResult(CallToolResult result) =>
        JsonDocument.Parse(result.Content.OfType<TextContentBlock>().Single().Text);

    private static JsonElement ParseJson(string json)
    {
        using JsonDocument doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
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

    private static Task<McpClient> StartServerAsync(int? approvalTimeoutMs = null, string? logDirectory = null)
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("BIMPROXY_INTEGRATION") == "1", "Integration tests run with scripts/test.ps1 -Integration, against Revit 2027.");
        var env = new Dictionary<string, string?>();
        if (approvalTimeoutMs is { } ms)
        {
            env[ApprovalTimeoutMsVariable] = ms.ToString(CultureInfo.InvariantCulture);
        }

        if (!string.IsNullOrWhiteSpace(logDirectory))
        {
            env["BIMPROXY_LOG_DIR"] = logDirectory;
        }

        var transport = new StdioClientTransport(new StdioClientTransportOptions
        {
            Name = "bimproxy-integration",
            Command = "dotnet",
            Arguments = [Path.Combine(AppContext.BaseDirectory, "BIMproxy.Server.dll")],
            EnvironmentVariables = env,
        });
        return McpClient.CreateAsync(transport, cancellationToken: TestContext.Current.CancellationToken);
    }
}
