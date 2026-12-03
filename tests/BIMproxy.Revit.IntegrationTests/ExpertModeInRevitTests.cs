// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Tools.Expert;
using BIMproxy.Contracts.Tools.Levels;
using BIMproxy.Contracts.Tools.Meta;
using BIMproxy.Transport.Discovery;
using BIMproxy.Transport.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace BIMproxy.Revit.IntegrationTests;

/// <summary>
/// End-to-end Revit 2027 integration tests for expert mode, ADR 0027: a script reads the model and its answer is anonymized, a script
/// creates a level and one <c>undo_action</c> removes it, nothing runs while expert mode is off or when the user refuses, compile errors and
/// refused APIs never reach Revit, the time limit rolls everything back, and dialog rules answer a dialog raised by a script.
/// The user's switch is set through the Debug dev method <c>bimproxy/dev/expertMode</c> (no tool can do it); every test puts it back to Off.
/// </summary>
public sealed class ExpertModeInRevitTests : IAsyncLifetime
{
    private const string ExpertModeMethod = IpcProtocol.DevMethodPrefix + "expertMode";
    private const string ApprovalModeMethod = IpcProtocol.DevMethodPrefix + "approvalMode";
    private const string ActiveDocumentMethod = IpcProtocol.DevMethodPrefix + "activeDocument";
    private const string SetProjectInfoMethod = IpcProtocol.DevMethodPrefix + "setProjectInfo";
    private const int MaxMessageBytes = 16 * 1024 * 1024;

    private string? _originalActiveDocument;

    /// <summary>Remembers the active document so a test that changes it cannot break the tests after it (wrong_document_kind).</summary>
    public async ValueTask InitializeAsync()
    {
        if (Environment.GetEnvironmentVariable("BIMPROXY_INTEGRATION") != "1")
        {
            return;
        }

        using ClientSession dev = await ConnectDevAsync();
        JsonElement now = await dev.Connection.SendRequestAsync(ActiveDocumentMethod, Json("{}"), TestContext.Current.CancellationToken);
        _originalActiveDocument = now.TryGetProperty("path", out JsonElement path) ? path.GetString() : null;
    }

    /// <summary>Puts the original document back as the active one (only a document that is already open is activated; nothing is closed or saved).</summary>
    public async ValueTask DisposeAsync()
    {
        if (string.IsNullOrEmpty(_originalActiveDocument))
        {
            return;
        }

        using ClientSession dev = await ConnectDevAsync();
        JsonElement now = await dev.Connection.SendRequestAsync(
            ActiveDocumentMethod,
            Json("{\"path\":" + JsonSerializer.Serialize(_originalActiveDocument) + "}"),
            TestContext.Current.CancellationToken);
        string? active = now.TryGetProperty("path", out JsonElement path) ? path.GetString() : null;
        active.Should().Be(_originalActiveDocument, "the test must leave the active document as it found it");
    }

    [Fact]
    public async Task Nothing_runs_while_expert_mode_is_off_and_the_ai_is_told_to_ask_the_user()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        _ = await SetExpertAsync(dev, "{\"mode\":\"off\",\"dialogAnswers\":\"never\",\"rules\":[]}");

        int before = await LevelCountAsync(client);
        CallToolResult result = await RunScriptAsync(client, "var t = new Transaction(ctx.Document, \"x\"); t.Start(); Level.Create(ctx.Document, 77.0); t.Commit();", "write", "Create a level.");

        result.IsError.Should().BeTrue();
        ErrorCodeOf(result).Should().Be(ErrorCodes.ExpertModeOff);
        Text(result).Should().Contain("turn on expert mode").And.Contain("cannot change");
        (await LevelCountAsync(client)).Should().Be(before);
    }

    [Fact]
    public async Task A_read_script_returns_counts_and_the_project_name_comes_back_as_an_alias()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        try
        {
            _ = await dev.Connection.SendRequestAsync(SetProjectInfoMethod, Json("{\"projectName\":\"Canary Tower\"}"), TestContext.Current.CancellationToken);
            _ = await SetExpertAsync(dev, "{\"mode\":\"trust\"}");
            int levels = await LevelCountAsync(client);

            CallToolResult result = await RunScriptAsync(
                client,
                "ctx.Return(new { levels = new FilteredElementCollector(ctx.Document).OfClass(typeof(Level)).GetElementCount(), project = ctx.Document.ProjectInformation.Name });",
                "read",
                "Count the levels and read the project name.");

            result.IsError.Should().NotBe(true, Text(result));
            JsonElement data = Parse(result).GetProperty("data");
            data.GetProperty("data").GetProperty("executed").GetBoolean().Should().BeTrue();
            data.GetProperty("data").GetProperty("approval").GetString().Should().Be("trusted");
            string json = data.GetProperty("data").GetProperty("result").GetString()!;
            using JsonDocument returned = JsonDocument.Parse(json);
            returned.RootElement.GetProperty("levels").GetInt32().Should().Be(levels);
            returned.RootElement.GetProperty("project").GetString().Should().MatchRegex("^PROJECT_[0-9]+$");
            Text(result).Should().NotContain("Canary Tower");
            Parse(result).GetProperty("untrustedFields").EnumerateArray().Select(e => e.GetString()).Should().Contain("data.data.result");
        }
        finally
        {
            _ = await SetExpertAsync(dev, "{\"mode\":\"off\"}");
        }
    }

    [Fact]
    public async Task A_write_script_creates_a_level_and_one_undo_removes_it()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        try
        {
            _ = await SetExpertAsync(dev, "{\"mode\":\"trust\"}");
            int before = await LevelCountAsync(client);
            const string Code = """
                using (var transaction = new Transaction(ctx.Document, "Create a level"))
                {
                    transaction.Start();
                    Level level = Level.Create(ctx.Document, 61.0);
                    level.Name = "Expert script level";
                    transaction.Commit();
                }

                ctx.Log("created");
                """;

            CallToolResult dry = await RunScriptAsync(client, Code, "write", "Create a level named Expert script level.", dryRun: true);
            dry.IsError.Should().NotBe(true, Text(dry));
            Parse(dry).GetProperty("data").GetProperty("data").GetProperty("executed").GetBoolean().Should().BeFalse();
            (await LevelCountAsync(client)).Should().Be(before, "a dry run only compiles");

            CallToolResult created = await RunScriptAsync(client, Code, "write", "Create a level named Expert script level.");

            created.IsError.Should().NotBe(true, Text(created));
            JsonElement data = Parse(created).GetProperty("data");
            data.GetProperty("created").GetArrayLength().Should().BeGreaterThanOrEqualTo(1);
            data.GetProperty("data").GetProperty("logs")[0].GetString().Should().Be("created");
            (await LevelCountAsync(client)).Should().Be(before + 1);
            JsonElement undo = data.GetProperty("undo");
            undo.GetProperty("available").GetBoolean().Should().BeTrue("a script that only created elements is undone by undo_action");

            CallToolResult undone = await client.CallToolRoutedAsync(
                UndoActionTool.Name,
                new Dictionary<string, object?> { ["callId"] = undo.GetProperty("callId").GetString(), ["idempotencyKey"] = "test-undo-" + Guid.NewGuid().ToString("N") },
                cancellationToken: TestContext.Current.CancellationToken);
            undone.IsError.Should().NotBe(true, Text(undone));
            (await LevelCountAsync(client)).Should().Be(before, "one undo removes what the script created");
        }
        finally
        {
            _ = await SetExpertAsync(dev, "{\"mode\":\"off\"}");
        }
    }

    [Fact]
    public async Task Ask_each_time_waits_on_the_approval_card_without_freezing_revit_and_a_refusal_changes_nothing()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        try
        {
            _ = await SetExpertAsync(dev, "{\"mode\":\"ask\"}");
            int before = await LevelCountAsync(client);
            const string Code = "var t = new Transaction(ctx.Document, \"x\"); t.Start(); Level.Create(ctx.Document, 62.0); t.Commit();";

            Task<CallToolResult> refusedTask = RunScriptAsync(client, Code, "write", "Create a level.");
            JsonElement pending = await WaitForPendingApprovalAsync(dev);
            pending.GetProperty("activeTool").GetString().Should().Be(ExecuteCsharpTool.Name);
            (await LevelCountAsync(client)).Should().Be(before, "Revit is not frozen while the card waits, and nothing ran yet");
            _ = await dev.Connection.SendRequestAsync(ApprovalModeMethod, Json("{\"action\":\"refuse\"}"), TestContext.Current.CancellationToken);

            CallToolResult refused = await refusedTask;
            refused.IsError.Should().BeTrue();
            ErrorCodeOf(refused).Should().Be(ErrorCodes.UserRefused);
            (await LevelCountAsync(client)).Should().Be(before);

            Task<CallToolResult> approvedTask = RunScriptAsync(client, "ctx.Return(1);", "read", "Return one.");
            _ = await WaitForPendingApprovalAsync(dev);
            _ = await dev.Connection.SendRequestAsync(ApprovalModeMethod, Json("{\"action\":\"approve\"}"), TestContext.Current.CancellationToken);
            CallToolResult approved = await approvedTask;
            approved.IsError.Should().NotBe(true, Text(approved));
            Parse(approved).GetProperty("data").GetProperty("data").GetProperty("approval").GetString().Should().Be("approved");
        }
        finally
        {
            _ = await SetExpertAsync(dev, "{\"mode\":\"off\"}");
        }
    }

    [Fact]
    public async Task An_alias_written_in_a_string_literal_gets_its_real_value_and_nowhere_else()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        try
        {
            _ = await dev.Connection.SendRequestAsync(SetProjectInfoMethod, Json("{\"projectName\":\"Canary Tower\"}"), TestContext.Current.CancellationToken);
            _ = await SetExpertAsync(dev, "{\"mode\":\"trust\"}");
            _ = await LevelCountAsync(client);
            CallToolResult read = await RunScriptAsync(client, "ctx.Return(ctx.Document.ProjectInformation.Name);", "read", "Read the project name.");
            string alias = JsonDocument.Parse(Parse(read).GetProperty("data").GetProperty("data").GetProperty("result").GetString()!).RootElement.GetString()!;
            alias.Should().MatchRegex("^PROJECT_[0-9]+$");

            CallToolResult compared = await RunScriptAsync(
                client,
                "var PROJECT_1 = 5; ctx.Return(new { same = ctx.Document.ProjectInformation.Name == \"" + alias + "\", unknown = \"PERSON_999\" });",
                "read",
                "Compare the project name with the alias.");

            compared.IsError.Should().NotBe(true, Text(compared));
            using JsonDocument result = JsonDocument.Parse(Parse(compared).GetProperty("data").GetProperty("data").GetProperty("result").GetString()!);
            result.RootElement.GetProperty("same").GetBoolean().Should().BeTrue("the alias in the literal was replaced by the real name before compiling");
            // Restore leaves an unknown alias as it is; the egress filter may then re-alias that alias-shaped text (it never becomes a real value).
            result.RootElement.GetProperty("unknown").GetString().Should().MatchRegex("^(PERSON_999|TEXT_[0-9]+)$", "an alias the table does not know is never turned into a real value");
        }
        finally
        {
            _ = await SetExpertAsync(dev, "{\"mode\":\"off\"}");
        }
    }

    [Fact]
    public async Task A_compile_error_and_a_refused_api_never_reach_revit()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        try
        {
            _ = await SetExpertAsync(dev, "{\"mode\":\"trust\"}");

            CallToolResult broken = await RunScriptAsync(client, "var a = 1;\nint b = \"text\";", "read", "Broken on purpose.");
            ErrorCodeOf(broken).Should().Be(ErrorCodes.ScriptCompileFailed);
            Text(broken).Should().Contain("line 2, column 9");

            CallToolResult refused = await RunScriptAsync(client, "System.IO.File.Delete(\"x.txt\");", "read", "Refused on purpose.");
            ErrorCodeOf(refused).Should().Be(ErrorCodes.ScriptRefused);

            CallToolResult own = await RunScriptAsync(client, "var a = typeof(string).Assembly;", "read", "Refused on purpose (reflection).");
            ErrorCodeOf(own).Should().Be(ErrorCodes.ScriptRefused);
        }
        finally
        {
            _ = await SetExpertAsync(dev, "{\"mode\":\"off\"}");
        }
    }

    [Fact]
    public async Task A_script_that_exceeds_its_time_limit_is_rolled_back_with_script_timeout()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        try
        {
            _ = await SetExpertAsync(dev, "{\"mode\":\"trust\"}");
            int before = await LevelCountAsync(client);
            const string Code = """
                using (var transaction = new Transaction(ctx.Document, "Create a level"))
                {
                    transaction.Start();
                    Level.Create(ctx.Document, 63.0);
                    transaction.Commit();
                }

                var end = DateTime.UtcNow.AddSeconds(3);
                while (DateTime.UtcNow < end)
                {
                }
                """;

            CallToolResult result = await RunScriptAsync(client, Code, "write", "Too slow on purpose.", timeoutSeconds: 1);

            result.IsError.Should().BeTrue();
            ErrorCodeOf(result).Should().Be(ErrorCodes.ScriptTimeout);
            (await LevelCountAsync(client)).Should().Be(before, "the level created before the timeout was rolled back");
        }
        finally
        {
            _ = await SetExpertAsync(dev, "{\"mode\":\"off\"}");
        }
    }

    [Fact]
    public async Task A_script_that_throws_is_rolled_back_with_script_failed()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        try
        {
            _ = await SetExpertAsync(dev, "{\"mode\":\"trust\"}");
            int before = await LevelCountAsync(client);

            CallToolResult result = await RunScriptAsync(
                client,
                "using (var t = new Transaction(ctx.Document, \"x\")) { t.Start(); Level.Create(ctx.Document, 64.0); t.Commit(); } throw new InvalidOperationException(\"boom\");",
                "write",
                "Fails on purpose.");

            ErrorCodeOf(result).Should().Be(ErrorCodes.ScriptFailed);
            (await LevelCountAsync(client)).Should().Be(before);
        }
        finally
        {
            _ = await SetExpertAsync(dev, "{\"mode\":\"off\"}");
        }
    }

    [Fact]
    public async Task A_dialog_raised_by_a_script_is_answered_by_the_rule_of_the_user_and_only_then()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        try
        {
            // The user's rule: this dialog text, button Close (a static TaskDialog.Show has only Close). Without a rule the dialog would stay open
            // (revit_dialog_open); not tested here because it would block Revit until somebody answers it.
            _ = await SetExpertAsync(dev, "{\"mode\":\"trust\",\"dialogAnswers\":\"rules\",\"rules\":[{\"pattern\":\"Expert dialog text*\",\"button\":\"close\"}]}");

            CallToolResult result = await RunScriptAsync(
                client,
                "ctx.Return(TaskDialog.Show(\"Expert\", \"Expert dialog text: continue?\").ToString());",
                "read",
                "Show a dialog; the rule of the user answers it.");

            JsonElement state = await SetExpertAsync(dev, "{}");
            string seen = state.TryGetProperty("recentDialogs", out JsonElement dialogs) ? dialogs.ToString() : "(no dialog list)";
            result.IsError.Should().NotBe(true, Text(result) + " | dialogs seen while the script ran: " + seen);
            string json = Parse(result).GetProperty("data").GetProperty("data").GetProperty("result").GetString()!;
            JsonDocument.Parse(json).RootElement.GetString().Should().Be("Close", seen);
            seen.Should().Contain("answered", seen);
        }
        finally
        {
            _ = await SetExpertAsync(dev, "{\"mode\":\"off\",\"dialogAnswers\":\"never\",\"rules\":[]}");
        }
    }

    [Fact]
    public async Task The_ai_cannot_register_dialog_answers_unless_the_user_chose_as_the_ai_decides()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        try
        {
            _ = await SetExpertAsync(dev, "{\"dialogAnswers\":\"rules\"}");
            CallToolResult refused = await client.CallToolRoutedAsync(
                SetDialogAnswersTool.Name,
                new Dictionary<string, object?> { ["answers"] = new[] { new Dictionary<string, object?> { ["match"] = "Dialog_Revit_X", ["button"] = "ok" } } },
                cancellationToken: TestContext.Current.CancellationToken);
            ErrorCodeOf(refused).Should().Be(ErrorCodes.DialogAnswersOff);

            _ = await SetExpertAsync(dev, "{\"dialogAnswers\":\"ai\"}");
            CallToolResult registered = await client.CallToolRoutedAsync(
                SetDialogAnswersTool.Name,
                new Dictionary<string, object?> { ["answers"] = new[] { new Dictionary<string, object?> { ["match"] = "Dialog_Revit_X", ["button"] = "ok" } } },
                cancellationToken: TestContext.Current.CancellationToken);
            registered.IsError.Should().NotBe(true, Text(registered));
            Parse(registered).GetProperty("data").GetProperty("registered").GetInt32().Should().Be(1);
        }
        finally
        {
            _ = await SetExpertAsync(dev, "{\"dialogAnswers\":\"never\",\"rules\":[]}");
        }
    }

    [Fact]
    public async Task Describe_capabilities_tells_the_ai_what_the_user_chose_but_gives_it_no_way_to_change_it()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        try
        {
            _ = await SetExpertAsync(dev, "{\"mode\":\"ask\"}");
            CallToolResult capabilities = await client.CallToolAsync(DescribeCapabilitiesTool.Name, new Dictionary<string, object?>(), cancellationToken: TestContext.Current.CancellationToken);
            Parse(capabilities).GetProperty("data").GetProperty("permissions").GetProperty("script").GetString().Should().Be("ask_each_time");

            _ = await SetExpertAsync(dev, "{\"mode\":\"off\"}");
            capabilities = await client.CallToolAsync(DescribeCapabilitiesTool.Name, new Dictionary<string, object?>(), cancellationToken: TestContext.Current.CancellationToken);
            Parse(capabilities).GetProperty("data").GetProperty("permissions").GetProperty("script").GetString().Should().Be("disabled");
        }
        finally
        {
            _ = await SetExpertAsync(dev, "{\"mode\":\"off\"}");
        }
    }

    private static async Task<CallToolResult> RunScriptAsync(McpClient client, string code, string mode, string purpose, bool dryRun = false, int? timeoutSeconds = null)
    {
        var arguments = new Dictionary<string, object?>
        {
            ["code"] = code,
            ["purpose"] = purpose,
            ["mode"] = mode,
            ["dryRun"] = dryRun,
            ["idempotencyKey"] = "test-" + Guid.NewGuid().ToString("N"),
        };
        if (timeoutSeconds is { } seconds)
        {
            arguments["timeoutSeconds"] = seconds;
        }

        return await client.CallToolRoutedAsync(ExecuteCsharpTool.Name, arguments, cancellationToken: TestContext.Current.CancellationToken);
    }

    private static async Task<JsonElement> WaitForPendingApprovalAsync(ClientSession dev)
    {
        for (int attempt = 0; attempt < 100; attempt++)
        {
            JsonElement status = await dev.Connection.SendRequestAsync(ApprovalModeMethod, Json("{\"action\":\"status\"}"), TestContext.Current.CancellationToken);
            if (status.GetProperty("pendingCount").GetInt32() > 0)
            {
                return status;
            }

            await Task.Delay(300, TestContext.Current.CancellationToken);
        }

        throw new TimeoutException("No approval card appeared.");
    }

    private static async Task<int> LevelCountAsync(McpClient client)
    {
        CallToolResult levels = await client.CallToolRoutedAsync(ListLevelsTool.Name, new Dictionary<string, object?> { ["limit"] = 500 }, cancellationToken: TestContext.Current.CancellationToken);
        levels.IsError.Should().NotBe(true, Text(levels));
        return Parse(levels).GetProperty("data").GetProperty("items").GetArrayLength();
    }

    private static async Task<JsonElement> SetExpertAsync(ClientSession dev, string json) =>
        await dev.Connection.SendRequestAsync(ExpertModeMethod, Json(json), TestContext.Current.CancellationToken);

    private static string Text(CallToolResult result) => result.Content.OfType<TextContentBlock>().First().Text;

    private static JsonElement Parse(CallToolResult result) => Json(Text(result));

    private static string ErrorCodeOf(CallToolResult result)
    {
        result.IsError.Should().BeTrue(Text(result));
        return Parse(result).GetProperty("error").GetProperty("code").GetString()!;
    }

    private static JsonElement Json(string text)
    {
        using JsonDocument document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    private static async Task<ClientSession> ConnectDevAsync()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("BIMPROXY_INTEGRATION") == "1", "Integration tests run with scripts/test.ps1 -Integration, against Revit 2027.");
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
