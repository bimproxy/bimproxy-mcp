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
using BIMproxy.Core.Expert;
using BIMproxy.Core.Settings;
using BIMproxy.Transport.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using static BIMproxy.Revit.IntegrationTests.AcceptanceSupport;

namespace BIMproxy.Revit.IntegrationTests;

/// <summary>
/// Revit 2027 integration tests of script modules (ADR 0037 section 4): nothing is stored without the user's click, in every mode;
/// a run goes through the approval of a new script with its input; a module saved when files were allowed is refused once they are
/// not; a file edited on disk is invalid and never runs; delete needs a confirmation; at Strict the result is masked. The user's
/// click is the Debug dev method <c>bimproxy/dev/approvalMode</c>. Every test deletes the modules it saved and puts expert mode back to Off.
/// </summary>
public sealed class ScriptModulesInRevitTests
{
    private const string ExpertModeMethod = IpcProtocol.DevMethodPrefix + "expertMode";
    private const string ApprovalModeMethod = IpcProtocol.DevMethodPrefix + "approvalMode";
    private const string DoubleIt = "ctx.Return(ctx.Input.GetProperty(\"n\").GetInt32() * 2);";

    [Fact]
    public async Task A_save_without_a_click_stores_nothing_in_ask_and_in_trust_mode()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        string name = NewName();
        try
        {
            foreach (string mode in new[] { "ask", "trust" })
            {
                _ = await SetExpertAsync(dev, "{\"mode\":\"" + mode + "\"}");

                Task<CallToolResult> save = ManageAsync(client, new() { ["operation"] = "save", ["name"] = name, ["purpose"] = "Doubles n.", ["mode"] = "read", ["code"] = DoubleIt });
                JsonElement pending = await WaitForPendingApprovalAsync(dev);
                pending.GetProperty("activeTool").GetString().Should().Be(ManageScriptModulesTool.Name, "the card is shown even in " + mode + " mode");
                _ = await dev.Connection.SendRequestAsync(ApprovalModeMethod, Json("{\"action\":\"refuse\"}"), TestContext.Current.CancellationToken);

                CallToolResult refused = await save;
                refused.IsError.Should().BeTrue(Text(refused));
                ErrorCodeOf(refused).Should().Be(ErrorCodes.UserRefused);
                (await ListAsync(client)).Select(m => m.GetProperty("name").GetString()).Should().NotContain(name);
                File.Exists(FileOf(name)).Should().BeFalse();
            }
        }
        finally
        {
            await CleanUpAsync(client, dev, name);
        }
    }

    [Fact]
    public async Task A_save_with_the_users_click_stores_the_module_and_the_same_save_again_asks_nothing()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        string name = NewName();
        try
        {
            _ = await SetExpertAsync(dev, "{\"mode\":\"trust\"}");
            await SaveWithClickAsync(client, dev, name, DoubleIt, "read");

            JsonElement module = (await ListAsync(client)).Single(m => m.GetProperty("name").GetString() == name);
            module.GetProperty("status").GetString().Should().Be("ok");
            module.GetProperty("mode").GetString().Should().Be("read");
            module.GetProperty("purpose").GetString().Should().Be("Doubles n.");
            JsonElement got = Parse(await ManageAsync(client, new() { ["operation"] = "get", ["name"] = name })).GetProperty("data");
            got.GetProperty("code").GetString().Should().Be(DoubleIt);
            Parse(await ManageAsync(client, new() { ["operation"] = "get", ["name"] = name })).GetProperty("untrustedFields").EnumerateArray()
                .Select(e => e.GetString()).Should().Contain(["data.modules[].name", "data.modules[].purpose", "data.code"]);

            // Same name, same code: nothing to approve, nothing changed. Other code under the same name: refused.
            CallToolResult again = await ManageAsync(client, new() { ["operation"] = "save", ["name"] = name, ["purpose"] = "Doubles n.", ["mode"] = "read", ["code"] = DoubleIt });
            again.IsError.Should().NotBe(true, Text(again));
            Parse(again).GetProperty("data").GetProperty("changed").GetBoolean().Should().BeFalse();
            CallToolResult other = await ManageAsync(client, new() { ["operation"] = "save", ["name"] = name, ["purpose"] = "Doubles n.", ["mode"] = "read", ["code"] = DoubleIt + " " });
            other.IsError.Should().BeTrue();
            ErrorCodeOf(other).Should().Be(ErrorCodes.InvalidArguments);
        }
        finally
        {
            await CleanUpAsync(client, dev, name);
        }
    }

    [Fact]
    public async Task A_module_runs_twice_with_two_inputs_and_each_run_asks_the_user()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        string name = NewName();
        try
        {
            _ = await SetExpertAsync(dev, "{\"mode\":\"ask\"}");
            await SaveWithClickAsync(client, dev, name, DoubleIt, "read");

            foreach (int n in new[] { 4, 21 })
            {
                Task<CallToolResult> run = client.CallToolRoutedAsync(
                    ExecuteCsharpTool.Name,
                    new Dictionary<string, object?> { ["module"] = name, ["input"] = new Dictionary<string, object?> { ["n"] = n }, ["idempotencyKey"] = "test-" + Guid.NewGuid().ToString("N") },
                    cancellationToken: TestContext.Current.CancellationToken).AsTask();
                _ = await WaitForPendingApprovalAsync(dev);
                _ = await dev.Connection.SendRequestAsync(ApprovalModeMethod, Json("{\"action\":\"approve\"}"), TestContext.Current.CancellationToken);

                CallToolResult result = await run;
                result.IsError.Should().NotBe(true, Text(result));
                JsonElement data = Parse(result).GetProperty("data").GetProperty("data");
                data.GetProperty("approval").GetString().Should().Be("approved");
                JsonDocument.Parse(data.GetProperty("result").GetString()!).RootElement.GetInt32().Should().Be(n * 2);
            }

            // Code and module together, or another mode, are refused before anything runs.
            CallToolResult both = await client.CallToolRoutedAsync(
                ExecuteCsharpTool.Name,
                new Dictionary<string, object?> { ["module"] = name, ["code"] = "ctx.Return(1);", ["purpose"] = "x", ["mode"] = "read" },
                cancellationToken: TestContext.Current.CancellationToken);
            ErrorCodeOf(both).Should().Be(ErrorCodes.InvalidArguments);
        }
        finally
        {
            await CleanUpAsync(client, dev, name);
        }
    }

    [Fact]
    public async Task A_module_saved_when_files_were_allowed_is_refused_once_they_are_not()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        string name = NewName();
        try
        {
            _ = await SetExpertAsync(dev, "{\"mode\":\"trust\",\"allowFilesAndNetwork\":true}");
            await SaveWithClickAsync(client, dev, name, "ctx.Return(System.IO.File.Exists(System.IO.Path.GetTempPath()));", "read");

            _ = await SetExpertAsync(dev, "{\"mode\":\"trust\",\"allowFilesAndNetwork\":false}");
            CallToolResult refused = await client.CallToolRoutedAsync(ExecuteCsharpTool.Name, new Dictionary<string, object?> { ["module"] = name }, cancellationToken: TestContext.Current.CancellationToken);

            ErrorCodeOf(refused).Should().Be(ErrorCodes.ScriptRefused);
        }
        finally
        {
            await CleanUpAsync(client, dev, name);
        }
    }

    [Fact]
    public async Task A_file_edited_on_disk_is_invalid_and_never_runs()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        string name = NewName();
        try
        {
            _ = await SetExpertAsync(dev, "{\"mode\":\"trust\"}");
            await SaveWithClickAsync(client, dev, name, DoubleIt, "read");
            File.WriteAllText(FileOf(name), File.ReadAllText(FileOf(name)).Replace("* 2", "* 3", StringComparison.Ordinal));

            JsonElement module = (await ListAsync(client)).Single(m => m.GetProperty("name").GetString() == name);
            module.GetProperty("status").GetString().Should().Be("invalid");
            CallToolResult run = await client.CallToolRoutedAsync(
                ExecuteCsharpTool.Name,
                new Dictionary<string, object?> { ["module"] = name, ["input"] = new Dictionary<string, object?> { ["n"] = 5 } },
                cancellationToken: TestContext.Current.CancellationToken);
            ErrorCodeOf(run).Should().Be(ErrorCodes.ScriptRefused);
            Parse(await ManageAsync(client, new() { ["operation"] = "get", ["name"] = name })).GetProperty("data").TryGetProperty("code", out JsonElement code)
                .Should().BeFalse("the code of an invalid file is never returned: " + code);
        }
        finally
        {
            await CleanUpAsync(client, dev, name);
        }
    }

    [Fact]
    public async Task Delete_needs_confirm_and_removes_the_file()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        string name = NewName();
        try
        {
            _ = await SetExpertAsync(dev, "{\"mode\":\"trust\"}");
            await SaveWithClickAsync(client, dev, name, DoubleIt, "read");

            CallToolResult asked = await ManageAsync(client, new() { ["operation"] = "delete", ["name"] = name });
            asked.IsError.Should().BeTrue();
            File.Exists(FileOf(name)).Should().BeTrue("nothing is deleted without confirm");

            CallToolResult deleted = await ManageAsync(client, new() { ["operation"] = "delete", ["name"] = name, ["confirm"] = true });
            deleted.IsError.Should().NotBe(true, Text(deleted));
            File.Exists(FileOf(name)).Should().BeFalse();
            (await ListAsync(client)).Select(m => m.GetProperty("name").GetString()).Should().NotContain(name);
        }
        finally
        {
            await CleanUpAsync(client, dev, name);
        }
    }

    [Fact]
    public async Task Nothing_works_while_expert_mode_is_off()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        _ = await SetExpertAsync(dev, "{\"mode\":\"off\"}");

        CallToolResult list = await ManageAsync(client, new() { ["operation"] = "list" });
        CallToolResult save = await ManageAsync(client, new() { ["operation"] = "save", ["name"] = NewName(), ["purpose"] = "p", ["mode"] = "read", ["code"] = DoubleIt });

        ErrorCodeOf(list).Should().Be(ErrorCodes.ExpertModeOff);
        ErrorCodeOf(save).Should().Be(ErrorCodes.ExpertModeOff);
    }

    [Fact]
    public async Task At_the_strict_level_the_result_of_a_module_is_masked_and_numbers_survive()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        string name = NewName();
        try
        {
            _ = await SetExpertAsync(dev, "{\"mode\":\"trust\"}");
            await SaveWithClickAsync(client, dev, name, "ctx.Return(new { text = \"visible words\", number = ctx.Input.GetProperty(\"n\").GetInt32() });", "read");

            CallToolResult run = await client.CallToolRoutedAsync(
                ExecuteCsharpTool.Name,
                new Dictionary<string, object?> { ["module"] = name, ["input"] = new Dictionary<string, object?> { ["n"] = 42 } },
                cancellationToken: TestContext.Current.CancellationToken);

            run.IsError.Should().NotBe(true, Text(run));
            JsonElement response = Parse(run);
            Assert.SkipUnless(response.GetProperty("privacy").GetString() == "strict", "The privacy level of this Revit session is not Strict.");
            using JsonDocument result = JsonDocument.Parse(response.GetProperty("data").GetProperty("data").GetProperty("result").GetString()!);
            result.RootElement.GetProperty("text").GetString().Should().NotBe("visible words");
            result.RootElement.GetProperty("number").GetInt32().Should().Be(42);
        }
        finally
        {
            await CleanUpAsync(client, dev, name);
        }
    }

    private static string NewName() => "itest-" + Guid.NewGuid().ToString("N")[..12];

    // The store lives beside the settings of the Revit session under test (the same override as the add-in's).
    private static string FileOf(string name) =>
        Path.Combine(Path.GetDirectoryName(Path.GetFullPath(BimproxySettings.DefaultPath))!, ScriptModuleStore.FolderName, name + ".json");

    private static async Task SaveWithClickAsync(McpClient client, ClientSession dev, string name, string code, string mode)
    {
        Task<CallToolResult> save = ManageAsync(client, new() { ["operation"] = "save", ["name"] = name, ["purpose"] = "Doubles n.", ["mode"] = mode, ["code"] = code });
        _ = await WaitForPendingApprovalAsync(dev);
        _ = await dev.Connection.SendRequestAsync(ApprovalModeMethod, Json("{\"action\":\"approve\"}"), TestContext.Current.CancellationToken);
        CallToolResult saved = await save;
        saved.IsError.Should().NotBe(true, Text(saved));
        Parse(saved).GetProperty("data").GetProperty("changed").GetBoolean().Should().BeTrue();
        File.Exists(FileOf(name)).Should().BeTrue();
    }

    private static async Task CleanUpAsync(McpClient client, ClientSession dev, string name)
    {
        _ = await SetExpertAsync(dev, "{\"mode\":\"trust\",\"allowFilesAndNetwork\":false}");
        try
        {
            _ = await ManageAsync(client, new() { ["operation"] = "delete", ["name"] = name, ["confirm"] = true });
        }
        finally
        {
            if (File.Exists(FileOf(name)))
            {
                File.Delete(FileOf(name));
            }

            _ = await SetExpertAsync(dev, "{\"mode\":\"off\"}");
        }
    }

    private static async Task<List<JsonElement>> ListAsync(McpClient client)
    {
        CallToolResult list = await ManageAsync(client, new() { ["operation"] = "list" });
        list.IsError.Should().NotBe(true, Text(list));
        return [.. Parse(list).GetProperty("data").GetProperty("modules").EnumerateArray().Select(e => e.Clone())];
    }

    private static Task<CallToolResult> ManageAsync(McpClient client, Dictionary<string, object?> arguments) =>
        client.CallToolRoutedAsync(ManageScriptModulesTool.Name, arguments, cancellationToken: TestContext.Current.CancellationToken).AsTask();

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

    private static async Task<JsonElement> SetExpertAsync(ClientSession dev, string json) =>
        await dev.Connection.SendRequestAsync(ExpertModeMethod, Json(json), TestContext.Current.CancellationToken);

    private static string Text(CallToolResult result) => result.Content.OfType<TextContentBlock>().First().Text;

    private static JsonElement Parse(CallToolResult result) => Json(Text(result));

    private static string ErrorCodeOf(CallToolResult result)
    {
        result.IsError.Should().BeTrue(Text(result));
        return Parse(result).GetProperty("error").GetProperty("code").GetString()!;
    }

    private static async Task<ClientSession> ConnectDevAsync()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("BIMPROXY_INTEGRATION") == "1", "Integration tests run with scripts/test.ps1 -Integration, against Revit 2027.");
        return await PipeClient.ConnectAsync(
            TestInstance.Session(),
            "BIMproxy.IntegrationTests",
            "0",
            MaxMessageBytes,
            TimeSpan.FromSeconds(10),
            NullLogger.Instance,
            TestContext.Current.CancellationToken);
    }
}
