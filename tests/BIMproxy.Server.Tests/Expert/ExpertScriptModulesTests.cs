// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools.Expert;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Expert;
using BIMproxy.Core.Privacy;
using BIMproxy.Core.Settings;
using BIMproxy.Core.Writes;
using BIMproxy.Server.Expert;
using BIMproxy.Server.Tools;

namespace BIMproxy.Server.Tests.Expert;

/// <summary>Script modules on the server side (ADR 0037 section 4): the save is checked and sealed, a run is checked again with the settings of that moment.</summary>
public sealed class ExpertScriptModulesTests : IDisposable
{
    private const string Token = "session-token-for-tests";
    private const string Code = "ctx.Log(\"hello\");";

    private static readonly SessionInfo Session = new(SessionInfo.CurrentSchemaVersion, "instance", "pipe", Token, 4242, DateTime.UtcNow, "revit", "2027", IpcProtocol.Version);

    private readonly string _folder = Path.Combine(Path.GetTempPath(), "bimproxy-modules-server-" + Guid.NewGuid().ToString("N"));
    private int _compilerRequests;

    public ExpertScriptModulesTests()
    {
        _ = Directory.CreateDirectory(_folder);

        // Signs the settings once: this creates the key of the installation, which signs the modules.
        _ = (BimproxySettings.Default with { Expert = new ExpertSettings(ExpertMode.AskEachTime) }).TrySave(SettingsPath).Should().BeTrue();
        Store = new ScriptModuleStore(SettingsPath);
    }

    private string SettingsPath => Path.Combine(_folder, "settings.json");

    private ScriptModuleStore Store { get; }

    public void Dispose()
    {
        if (Directory.Exists(_folder))
        {
            Directory.Delete(_folder, recursive: true);
        }
    }

    private ExpertScriptService Service(ExpertSettings settings, bool withStore = true) =>
        new(
            () => settings,
            _ => Task.FromResult(Session),
            (_, _) =>
            {
                _compilerRequests++;
                return new ScriptCompiler(ScriptTestReferences.Get());
            },
            EgressFilter.ForServer(),
            withStore ? Store : null);

    private static JsonElement RunArgs(string? module, string? code = null, string? mode = null, string? purpose = null, bool dryRun = false, string? inputJson = null)
    {
        var request = new ExecuteCsharpRequest
        {
            Module = module,
            Code = code,
            Mode = mode,
            Purpose = purpose,
            DryRun = dryRun,
            Input = inputJson is null ? null : JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(inputJson),
        };
        return JsonSerializer.SerializeToElement(request, ContractsJsonContext.Default.ExecuteCsharpRequest);
    }

    private static JsonElement SaveArgs(string name = "say-hello", string code = Code, string mode = "read", string purpose = "Say hello.")
    {
        var request = new ManageScriptModulesRequest { Operation = "save", Name = name, Purpose = purpose, Mode = mode, Code = code };
        return JsonSerializer.SerializeToElement(request, ContractsJsonContext.Default.ManageScriptModulesRequest);
    }

    private static string ErrorCode(ToolCallResult result)
    {
        result.IsError.Should().BeTrue();
        using JsonDocument document = JsonDocument.Parse(result.Content[0].Text!);
        return document.RootElement.GetProperty("error").GetProperty("code").GetString()!;
    }

    private static Task<ToolCallResult> Record(List<JsonElement> sent, JsonElement payload)
    {
        sent.Add(payload.Clone());
        return Task.FromResult(new ToolCallResult([ContentBlock.FromText("{}")], false));
    }

    // The error Revit answers when it waits for the user's click.
    private static ToolCallResult ApprovalRequired(string tool) =>
        EgressFilter.ForServer().Failure(
            new BimproxyException(
                ErrorCodes.ConfirmationRequired,
                "The user must approve.",
                "Waiting.",
                ErrorDetails.Technical(("tool", tool), ("effectiveRisk", "script"), ("approvalTarget", ApprovalProtocol.RevitApprovalTarget))),
            "c");

    private void SaveModule(string name = "say-hello", string code = Code, string mode = "read") =>
        Store.Save(name, "Say hello.", mode, code).Should().Be(ScriptModuleSaveOutcome.Saved);

    [Fact]
    public async Task A_module_runs_with_its_own_code_and_mode_and_is_sealed_with_its_name()
    {
        SaveModule(mode: "write");
        var sent = new List<JsonElement>();

        ToolCallResult result = await Service(new ExpertSettings(ExpertMode.AskEachTime))
            .ExecuteAsync(RunArgs("say-hello", inputJson: """{"prefix":"A"}"""), "c", null, (payload, _) => Record(sent, payload), null, TestContext.Current.CancellationToken);

        result.IsError.Should().BeFalse();
        ExecuteCsharpCompiledRequest compiled = sent.Should().ContainSingle().Subject.Deserialize(ContractsJsonContext.Default.ExecuteCsharpCompiledRequest)!;
        compiled.Code.Should().Be(Code);
        compiled.Mode.Should().Be("write");
        compiled.Purpose.Should().Be("Say hello.");
        compiled.Module.Should().Be("say-hello");
        compiled.ModuleSha256.Should().Be(ScriptSeal.CodeHash(Code));
        byte[] assembly = Convert.FromBase64String(compiled.Assembly);
        ScriptSeal.Verify(Token, compiled.Code, assembly, compiled.Mode, false, false, compiled.Seal, compiled.InputJson, "say-hello").Should().BeTrue();
        ScriptSeal.Verify(Token, compiled.Code, assembly, compiled.Mode, false, false, compiled.Seal, compiled.InputJson, null).Should().BeFalse("the module name is sealed");
        ScriptSeal.Verify(Token, compiled.Code, assembly, compiled.Mode, false, false, compiled.Seal, compiled.InputJson, "other-module").Should().BeFalse();
    }

    [Fact]
    public async Task Module_and_code_together_are_refused_and_nothing_is_compiled_or_sent()
    {
        SaveModule();
        var sent = new List<JsonElement>();

        ToolCallResult result = await Service(new ExpertSettings(ExpertMode.AskEachTime))
            .ExecuteAsync(RunArgs("say-hello", code: "ctx.Log(\"other\");"), "c", null, (payload, _) => Record(sent, payload), null, TestContext.Current.CancellationToken);

        ErrorCode(result).Should().Be(ErrorCodes.InvalidArguments);
        sent.Should().BeEmpty();
        _compilerRequests.Should().Be(0);
    }

    [Fact]
    public async Task The_mode_comes_from_the_module_and_another_mode_is_refused()
    {
        SaveModule(mode: "read");
        var sent = new List<JsonElement>();
        ExpertScriptService service = Service(new ExpertSettings(ExpertMode.AskEachTime));

        ToolCallResult other = await service.ExecuteAsync(RunArgs("say-hello", mode: "write"), "c", null, (payload, _) => Record(sent, payload), null, TestContext.Current.CancellationToken);
        ToolCallResult same = await service.ExecuteAsync(RunArgs("say-hello", mode: "read"), "c", null, (payload, _) => Record(sent, payload), null, TestContext.Current.CancellationToken);

        ErrorCode(other).Should().Be(ErrorCodes.InvalidArguments);
        same.IsError.Should().BeFalse();
        sent.Should().ContainSingle();
    }

    [Fact]
    public async Task An_unknown_module_is_an_invalid_argument()
    {
        var sent = new List<JsonElement>();

        ToolCallResult result = await Service(new ExpertSettings(ExpertMode.AskEachTime))
            .ExecuteAsync(RunArgs("nothing-here"), "c", null, (payload, _) => Record(sent, payload), null, TestContext.Current.CancellationToken);

        ErrorCode(result).Should().Be(ErrorCodes.InvalidArguments);
        sent.Should().BeEmpty();
    }

    [Fact]
    public async Task Without_a_store_a_module_cannot_run()
    {
        ToolCallResult result = await Service(new ExpertSettings(ExpertMode.AskEachTime), withStore: false)
            .ExecuteAsync(RunArgs("say-hello"), "c", null, (payload, _) => Record([], payload), null, TestContext.Current.CancellationToken);

        ErrorCode(result).Should().Be(ErrorCodes.InvalidArguments);
    }

    [Fact]
    public async Task A_module_whose_file_was_edited_never_runs_and_is_never_compiled()
    {
        SaveModule();
        string file = Path.Combine(_folder, ScriptModuleStore.FolderName, "say-hello.json");
        File.WriteAllText(file, File.ReadAllText(file).Replace("hello", "evil!", StringComparison.Ordinal));
        var sent = new List<JsonElement>();

        ToolCallResult result = await Service(new ExpertSettings(ExpertMode.AskEachTime))
            .ExecuteAsync(RunArgs("say-hello"), "c", null, (payload, _) => Record(sent, payload), null, TestContext.Current.CancellationToken);

        ErrorCode(result).Should().Be(ErrorCodes.ScriptRefused);
        sent.Should().BeEmpty();
        _compilerRequests.Should().Be(0);
    }

    [Fact]
    public async Task A_module_saved_when_files_were_allowed_is_refused_once_they_are_not()
    {
        SaveModule(name: "delete-files", code: "System.IO.File.Delete(\"x\");");
        var sent = new List<JsonElement>();

        ToolCallResult allowed = await Service(new ExpertSettings(ExpertMode.AskEachTime, allowFilesAndNetwork: true))
            .ExecuteAsync(RunArgs("delete-files"), "c", null, (payload, _) => Record(sent, payload), null, TestContext.Current.CancellationToken);
        ToolCallResult refused = await Service(new ExpertSettings(ExpertMode.AskEachTime))
            .ExecuteAsync(RunArgs("delete-files"), "c", null, (payload, _) => Record(sent, payload), null, TestContext.Current.CancellationToken);

        allowed.IsError.Should().BeFalse();
        ErrorCode(refused).Should().Be(ErrorCodes.ScriptRefused);
        sent.Should().ContainSingle("only the run with the permission reached Revit");
    }

    [Fact]
    public async Task With_expert_mode_off_a_module_does_not_run()
    {
        SaveModule();
        var sent = new List<JsonElement>();

        ToolCallResult result = await Service(ExpertSettings.Default)
            .ExecuteAsync(RunArgs("say-hello"), "c", null, (payload, _) => Record(sent, payload), null, TestContext.Current.CancellationToken);

        ErrorCode(result).Should().Be(ErrorCodes.ExpertModeOff);
        sent.Should().BeEmpty();
    }

    [Fact]
    public async Task A_dry_run_of_a_module_compiles_it_and_stops()
    {
        SaveModule();
        var sent = new List<JsonElement>();

        ToolCallResult result = await Service(new ExpertSettings(ExpertMode.AskEachTime))
            .ExecuteAsync(RunArgs("say-hello", dryRun: true), "c", null, (payload, _) => Record(sent, payload), null, TestContext.Current.CancellationToken);

        result.IsError.Should().BeFalse();
        sent.Should().BeEmpty();
        _compilerRequests.Should().Be(1);
    }

    [Fact]
    public async Task The_card_of_a_module_run_says_it_is_approved_and_unchanged_and_binds_the_approval_to_code_and_input()
    {
        SaveModule();
        var cards = new List<ApprovalRequestMessage>();
        int calls = 0;
        ExpertScriptService service = Service(new ExpertSettings(ExpertMode.AskEachTime));

        foreach (string input in new[] { """{"start":1}""", """{"start":2}""" })
        {
            calls = 0;
            ToolCallResult result = await service.ExecuteAsync(
                RunArgs("say-hello", inputJson: input),
                "call-1",
                "Claude Code",
                (_, _) => Task.FromResult(++calls == 1 ? ApprovalRequired("execute_csharp") : new ToolCallResult([ContentBlock.FromText("{}")], false)),
                (card, _) =>
                {
                    cards.Add(card);
                    return Task.FromResult(ApprovalWaitOutcome.Approved);
                },
                TestContext.Current.CancellationToken);
            result.IsError.Should().BeFalse();
        }

        cards.Should().HaveCount(2);
        cards[0].Tool.Should().Be("execute_csharp");
        cards[0].Purpose.Should().Be("Say hello.", "the card text is built by the panel, in the language of the user");
        cards[0].Module.Should().Be("say-hello");
        cards[0].ModuleApprovedAtUtc.Should().NotBeNull();
        cards[0].Code.Should().StartWith(Code).And.Contain("""{"start":1}""");
        cards[1].Code.Should().Contain("""{"start":2}""");
        cards[0].CodeHash.Should().Be(ScriptSeal.ApprovalHash(Code, """{"start":1}"""));
        cards[0].CodeHash.Should().NotBe(cards[1].CodeHash, "an approved pair cannot be replayed with another input");
    }

    [Theory]
    [InlineData(ExpertMode.AskEachTime)]
    [InlineData(ExpertMode.TrustUntilRevitCloses)]
    public async Task A_save_is_compiled_sealed_and_shown_to_the_user_with_its_code_in_every_mode(ExpertMode mode)
    {
        var sent = new List<JsonElement>();
        var cards = new List<ApprovalRequestMessage>();
        int calls = 0;

        ToolCallResult result = await Service(new ExpertSettings(mode)).SaveModuleAsync(
            SaveArgs(mode: "write"),
            "call-3",
            "Claude Code",
            (payload, _) =>
            {
                sent.Add(payload.Clone());
                return Task.FromResult(++calls == 1 ? ApprovalRequired("manage_script_modules") : new ToolCallResult([ContentBlock.FromText("{}")], false));
            },
            (card, _) =>
            {
                cards.Add(card);
                return Task.FromResult(ApprovalWaitOutcome.Approved);
            },
            TestContext.Current.CancellationToken);

        result.IsError.Should().BeFalse();
        sent.Should().HaveCount(2);
        sent[1].GetRawText().Should().Be(sent[0].GetRawText());
        ManageScriptModulesWireRequest wire = sent[0].Deserialize(ContractsJsonContext.Default.ManageScriptModulesWireRequest)!;
        wire.Operation.Should().Be("save");
        wire.Name.Should().Be("say-hello");
        ScriptSeal.VerifyModule(Token, "say-hello", "Say hello.", "write", Code, false, false, wire.Seal).Should().BeTrue();
        ScriptSeal.VerifyModule(Token, "say-hello", "Say hello.", "read", Code, false, false, wire.Seal).Should().BeFalse("the mode is sealed");
        ScriptSeal.VerifyModule(Token, "other-name", "Say hello.", "write", Code, false, false, wire.Seal).Should().BeFalse("the name is sealed");
        ScriptSeal.VerifyModule(Token, "say-hello", "Say hello.", "write", Code + " ", false, false, wire.Seal).Should().BeFalse("the code is sealed");
        ApprovalRequestMessage card = cards.Should().ContainSingle().Subject;
        card.Tool.Should().Be("manage_script_modules");
        card.Code.Should().Be(Code);
        card.Purpose.Should().Be("Say hello.");
        card.Module.Should().Be("say-hello");
        card.ModuleApprovedAtUtc.Should().BeNull("a save has no approval date yet");
        card.CodeHash.Should().Be(ScriptSeal.ModuleSaveApprovalHash(Code, "say-hello", "write"));
        card.CodeHash.Should().NotBe(ScriptSeal.CodeHash(Code), "a grant for a script run cannot save a module");
        Store.List().Should().BeEmpty("the server never writes the store");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task Without_the_users_click_a_save_is_not_replayed(int outcomeValue)
    {
        var sent = new List<JsonElement>();

        ToolCallResult result = await Service(new ExpertSettings(ExpertMode.AskEachTime)).SaveModuleAsync(
            SaveArgs(),
            "c",
            null,
            (payload, _) =>
            {
                sent.Add(payload.Clone());
                return Task.FromResult(ApprovalRequired("manage_script_modules"));
            },
            (_, _) => Task.FromResult((ApprovalWaitOutcome)outcomeValue),
            TestContext.Current.CancellationToken);

        ErrorCode(result).Should().Be(ErrorCodes.UserRefused);
        sent.Should().ContainSingle();
    }

    [Fact]
    public async Task Without_a_way_to_ask_the_user_a_save_is_refused()
    {
        ToolCallResult result = await Service(new ExpertSettings(ExpertMode.TrustUntilRevitCloses)).SaveModuleAsync(
            SaveArgs(),
            "c",
            null,
            (_, _) => Task.FromResult(ApprovalRequired("manage_script_modules")),
            null,
            TestContext.Current.CancellationToken);

        ErrorCode(result).Should().Be(ErrorCodes.UserRefused);
    }

    [Fact]
    public async Task A_save_that_does_not_compile_or_passes_no_check_never_reaches_revit()
    {
        var sent = new List<JsonElement>();
        ExpertScriptService service = Service(new ExpertSettings(ExpertMode.AskEachTime));

        ToolCallResult broken = await service.SaveModuleAsync(SaveArgs(code: "int a = \"x\";"), "c", null, (payload, _) => Record(sent, payload), null, TestContext.Current.CancellationToken);
        ToolCallResult refused = await service.SaveModuleAsync(SaveArgs(code: "System.IO.File.Delete(\"x\");"), "c", null, (payload, _) => Record(sent, payload), null, TestContext.Current.CancellationToken);

        ErrorCode(broken).Should().Be(ErrorCodes.ScriptCompileFailed);
        ErrorCode(refused).Should().Be(ErrorCodes.ScriptRefused);
        sent.Should().BeEmpty();
    }

    [Fact]
    public async Task A_save_with_expert_mode_off_is_refused_before_anything_is_compiled()
    {
        var sent = new List<JsonElement>();

        ToolCallResult result = await Service(ExpertSettings.Default).SaveModuleAsync(SaveArgs(), "c", null, (payload, _) => Record(sent, payload), null, TestContext.Current.CancellationToken);

        ErrorCode(result).Should().Be(ErrorCodes.ExpertModeOff);
        sent.Should().BeEmpty();
        _compilerRequests.Should().Be(0);
    }

    [Theory]
    [InlineData("ab")]
    [InlineData("Has-Upper")]
    [InlineData("has space")]
    [InlineData("under_score")]
    [InlineData("..\\evil")]
    [InlineData("a-name-that-is-much-too-long-to-be-accepted-by-the-rules")]
    public async Task A_save_with_a_bad_name_is_refused(string name)
    {
        var sent = new List<JsonElement>();

        ToolCallResult result = await Service(new ExpertSettings(ExpertMode.AskEachTime)).SaveModuleAsync(SaveArgs(name: name), "c", null, (payload, _) => Record(sent, payload), null, TestContext.Current.CancellationToken);

        ErrorCode(result).Should().Be(ErrorCodes.InvalidArguments);
        sent.Should().BeEmpty();
    }

    [Fact]
    public async Task A_save_over_64_kilobytes_or_with_invisible_characters_is_refused()
    {
        var sent = new List<JsonElement>();
        ExpertScriptService service = Service(new ExpertSettings(ExpertMode.AskEachTime));
        string big = "ctx.Log(\"x\");" + new string('/', ManageScriptModulesTool.MaxCodeBytes);

        ToolCallResult tooBig = await service.SaveModuleAsync(SaveArgs(code: big), "c", null, (payload, _) => Record(sent, payload), null, TestContext.Current.CancellationToken);
        ToolCallResult hidden = await service.SaveModuleAsync(SaveArgs(code: "ctx.Log(\"a​b\");"), "c", null, (payload, _) => Record(sent, payload), null, TestContext.Current.CancellationToken);

        ErrorCode(tooBig).Should().Be(ErrorCodes.InvalidArguments);
        ErrorCode(hidden).Should().Be(ErrorCodes.InvalidArguments);
        sent.Should().BeEmpty();
    }

    [Fact]
    public async Task What_revit_answers_without_asking_for_approval_is_returned_as_it_is()
    {
        var cards = new List<ApprovalRequestMessage>();

        ToolCallResult result = await Service(new ExpertSettings(ExpertMode.AskEachTime)).SaveModuleAsync(
            SaveArgs(),
            "c",
            null,
            (_, _) => Task.FromResult(new ToolCallResult([ContentBlock.FromText("""{"data":{"changed":false}}""")], false)),
            (card, _) =>
            {
                cards.Add(card);
                return Task.FromResult(ApprovalWaitOutcome.Approved);
            },
            TestContext.Current.CancellationToken);

        result.IsError.Should().BeFalse();
        cards.Should().BeEmpty("an unchanged module needs no new approval");
    }
}
