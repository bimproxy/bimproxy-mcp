// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading.Tasks;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools.Expert;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Expert;
using BIMproxy.Core.Privacy;
using BIMproxy.Core.Writes;
using BIMproxy.Server.Tools;
using BIMproxy.Server.Expert;

namespace BIMproxy.Server.Tests.Expert;

/// <summary>The server side of <c>execute_csharp</c>: the settings gate, compile errors and refusals that never reach Revit, dry runs, and the sealed payload.</summary>
public sealed class ExpertScriptServiceTests
{
    private const string Token = "session-token-for-tests";

    private static readonly SessionInfo Session = new(SessionInfo.CurrentSchemaVersion, "instance", "pipe", Token, 4242, DateTime.UtcNow, "revit", "2027", IpcProtocol.Version);

    private int _compilerRequests;

    private static JsonElement Args(string code, string mode = "read", bool dryRun = false, string purpose = "Count the walls.", int? timeout = null)
    {
        var request = new ExecuteCsharpRequest { Code = code, Purpose = purpose, Mode = mode, DryRun = dryRun, TimeoutSeconds = timeout };
        return JsonSerializer.SerializeToElement(request, ContractsJsonContext.Default.ExecuteCsharpRequest);
    }

    private ExpertScriptService Service(ExpertSettings settings) =>
        new(
            () => settings,
            _ => Task.FromResult(Session),
            (_, _) =>
            {
                _compilerRequests++;
                return new ScriptCompiler(ScriptTestReferences.Get());
            },
            EgressFilter.ForServer());

    private static string ErrorCode(ToolCallResult result)
    {
        result.IsError.Should().BeTrue();
        using JsonDocument document = JsonDocument.Parse(result.Content[0].Text!);
        return document.RootElement.GetProperty("error").GetProperty("code").GetString()!;
    }

    private static string Text(ToolCallResult result) => result.Content[0].Text!;

    [Fact]
    public async Task Off_refuses_before_anything_is_compiled_or_sent()
    {
        var sent = new List<JsonElement>();
        ExpertScriptService service = Service(ExpertSettings.Default);

        ToolCallResult result = await service.ExecuteAsync(Args("ctx.Log(\"x\");"), "call-1", null, (payload, _) => Record(sent, payload), null, TestContext.Current.CancellationToken);

        ErrorCode(result).Should().Be(ErrorCodes.ExpertModeOff);
        Text(result).Should().Contain("turn on expert mode");
        sent.Should().BeEmpty();
        _compilerRequests.Should().Be(0);
    }

    [Theory]
    [InlineData(ExpertMode.AskEachTime)]
    [InlineData(ExpertMode.TrustUntilRevitCloses)]
    public async Task A_compiled_script_is_sent_to_revit_with_its_code_its_assembly_and_a_valid_seal(ExpertMode mode)
    {
        var sent = new List<JsonElement>();
        ExpertScriptService service = Service(new ExpertSettings(mode));
        const string code = "ctx.Return(new FilteredElementCollector(ctx.Document).OfClass(typeof(Wall)).GetElementCount());";

        ToolCallResult result = await service.ExecuteAsync(Args(code, "write", timeout: 45), "call-1", null, (payload, _) => Record(sent, payload), null, TestContext.Current.CancellationToken);

        result.IsError.Should().BeFalse();
        sent.Should().ContainSingle();
        ExecuteCsharpCompiledRequest compiled = sent[0].Deserialize(ContractsJsonContext.Default.ExecuteCsharpCompiledRequest)!;
        compiled.Code.Should().Be(code);
        compiled.Mode.Should().Be("write");
        compiled.TimeoutSeconds.Should().Be(45);
        compiled.Purpose.Should().Be("Count the walls.");
        byte[] assembly = Convert.FromBase64String(compiled.Assembly);
        assembly.Length.Should().BeGreaterThan(1000);
        ScriptSeal.Verify(Token, compiled.Code, assembly, compiled.Mode, compiled.AllowFilesAndNetwork, compiled.AllowPrograms, compiled.Seal).Should().BeTrue();
    }

    [Fact]
    public async Task The_seal_does_not_survive_a_change_of_code_assembly_mode_or_permissions()
    {
        var sent = new List<JsonElement>();
        await Service(new ExpertSettings(ExpertMode.AskEachTime)).ExecuteAsync(Args("ctx.Log(\"a\");"), "c", null, (payload, _) => Record(sent, payload), null, TestContext.Current.CancellationToken);
        ExecuteCsharpCompiledRequest compiled = sent[0].Deserialize(ContractsJsonContext.Default.ExecuteCsharpCompiledRequest)!;
        byte[] assembly = Convert.FromBase64String(compiled.Assembly);

        ScriptSeal.Verify(Token, compiled.Code + " ", assembly, compiled.Mode, false, false, compiled.Seal).Should().BeFalse("other code");
        ScriptSeal.Verify(Token, compiled.Code, [.. assembly, 0], compiled.Mode, false, false, compiled.Seal).Should().BeFalse("other assembly");
        ScriptSeal.Verify(Token, compiled.Code, assembly, "write", false, false, compiled.Seal).Should().BeFalse("other mode");
        ScriptSeal.Verify(Token, compiled.Code, assembly, compiled.Mode, true, false, compiled.Seal).Should().BeFalse("other permission");
        ScriptSeal.Verify("another-token", compiled.Code, assembly, compiled.Mode, false, false, compiled.Seal).Should().BeFalse("other session");
        ScriptSeal.Verify(Token, compiled.Code, assembly, compiled.Mode, false, false, null).Should().BeFalse("no seal");
    }

    [Fact]
    public async Task Compile_errors_come_back_with_line_and_column_and_nothing_is_sent()
    {
        var sent = new List<JsonElement>();

        ToolCallResult result = await Service(new ExpertSettings(ExpertMode.AskEachTime))
            .ExecuteAsync(Args("var a = 1;\nint b = \"x\";"), "call-1", null, (payload, _) => Record(sent, payload), null, TestContext.Current.CancellationToken);

        ErrorCode(result).Should().Be(ErrorCodes.ScriptCompileFailed);
        Text(result).Should().Contain("line 2, column 9").And.Contain("CS0029");
        sent.Should().BeEmpty();
    }

    [Fact]
    public async Task A_refused_api_is_reported_and_nothing_is_sent_and_the_hint_does_not_tell_how_to_change_settings_itself()
    {
        var sent = new List<JsonElement>();

        ToolCallResult result = await Service(new ExpertSettings(ExpertMode.TrustUntilRevitCloses))
            .ExecuteAsync(Args("System.IO.File.Delete(\"x\");"), "call-1", null, (payload, _) => Record(sent, payload), null, TestContext.Current.CancellationToken);

        ErrorCode(result).Should().Be(ErrorCodes.ScriptRefused);
        Text(result).Should().Contain("line 1").And.Contain("you cannot change it");
        sent.Should().BeEmpty();
    }

    [Fact]
    public async Task A_sub_option_of_the_user_lets_the_script_through_and_is_sealed_with_it()
    {
        var sent = new List<JsonElement>();

        ToolCallResult result = await Service(new ExpertSettings(ExpertMode.AskEachTime, allowFilesAndNetwork: true))
            .ExecuteAsync(Args("ctx.Return(System.IO.File.Exists(\"x\"));"), "call-1", null, (payload, _) => Record(sent, payload), null, TestContext.Current.CancellationToken);

        result.IsError.Should().BeFalse();
        ExecuteCsharpCompiledRequest compiled = sent[0].Deserialize(ContractsJsonContext.Default.ExecuteCsharpCompiledRequest)!;
        compiled.AllowFilesAndNetwork.Should().BeTrue();
        compiled.AllowPrograms.Should().BeFalse();
        compiled.Notes.Should().Equal(ScriptNotes.FilesAndNetwork);
    }

    [Fact]
    public async Task A_dry_run_compiles_and_checks_but_never_reaches_revit()
    {
        var sent = new List<JsonElement>();

        ToolCallResult result = await Service(new ExpertSettings(ExpertMode.AskEachTime))
            .ExecuteAsync(Args("ctx.Log(\"x\");", dryRun: true), "call-1", null, (payload, _) => Record(sent, payload), null, TestContext.Current.CancellationToken);

        result.IsError.Should().BeFalse();
        sent.Should().BeEmpty();
        using JsonDocument document = JsonDocument.Parse(Text(result));
        JsonElement data = document.RootElement.GetProperty("data");
        data.GetProperty("dryRun").GetBoolean().Should().BeTrue();
        data.GetProperty("data").GetProperty("compiled").GetBoolean().Should().BeTrue();
        data.GetProperty("data").GetProperty("executed").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public async Task A_dry_run_of_a_refused_script_is_still_refused_when_expert_mode_is_off()
    {
        ToolCallResult result = await Service(ExpertSettings.Default)
            .ExecuteAsync(Args("ctx.Log(\"x\");", dryRun: true), "call-1", null, (payload, _) => Record(new List<JsonElement>(), payload), null, TestContext.Current.CancellationToken);

        ErrorCode(result).Should().Be(ErrorCodes.ExpertModeOff);
    }

    [Theory]
    [InlineData("", "read", "Do it.", null)]
    [InlineData("ctx.Log(\"x\");", "read", "", null)]
    [InlineData("ctx.Log(\"x\");", "maybe", "Do it.", null)]
    [InlineData("ctx.Log(\"x\");", "read", "Do it.", 0)]
    [InlineData("ctx.Log(\"x\");", "read", "Do it.", 121)]
    public async Task Invalid_arguments_are_refused_with_a_hint(string code, string mode, string purpose, int? timeout)
    {
        ToolCallResult result = await Service(new ExpertSettings(ExpertMode.AskEachTime))
            .ExecuteAsync(Args(code, mode, purpose: purpose, timeout: timeout), "call-1", null, (payload, _) => Record(new List<JsonElement>(), payload), null, TestContext.Current.CancellationToken);

        ErrorCode(result).Should().Be(ErrorCodes.InvalidArguments);
    }

    [Fact]
    public async Task Unknown_arguments_are_refused_the_ai_cannot_send_an_assembly_or_a_seal()
    {
        using JsonDocument document = JsonDocument.Parse("{\"code\":\"ctx.Log(1);\",\"purpose\":\"x\",\"mode\":\"read\",\"assembly\":\"AAAA\",\"seal\":\"x\"}");

        ToolCallResult result = await Service(new ExpertSettings(ExpertMode.AskEachTime))
            .ExecuteAsync(document.RootElement.Clone(), "call-1", null, (payload, _) => Record(new List<JsonElement>(), payload), null, TestContext.Current.CancellationToken);

        ErrorCode(result).Should().Be(ErrorCodes.InvalidArguments);
    }

    private static Task<ToolCallResult> Record(List<JsonElement> sent, JsonElement payload)
    {
        sent.Add(payload.Clone());
        return Task.FromResult(new ToolCallResult([ContentBlock.FromText("{}")], false));
    }

    [Fact]
    public async Task The_code_sent_to_revit_is_exactly_what_the_ai_wrote_and_aliases_are_restored_at_run_time_only()
    {
        var sent = new List<JsonElement>();
        const string code = "var PROJECT_1 = 2; ctx.Log(\"PROJECT_1 PERSON_9\");";

        _ = await Service(new ExpertSettings(ExpertMode.TrustUntilRevitCloses))
            .ExecuteAsync(Args(code), "c", null, (payload, _) => Record(sent, payload), null, TestContext.Current.CancellationToken);

        ExecuteCsharpCompiledRequest compiled = sent[0].Deserialize(ContractsJsonContext.Default.ExecuteCsharpCompiledRequest)!;
        compiled.Code.Should().Be(code, "the journal and the card show the code as the AI sent it");
        ScriptSeal.Verify(Token, compiled.Code, Convert.FromBase64String(compiled.Assembly), compiled.Mode, false, false, compiled.Seal).Should().BeTrue();
    }

    private static ToolCallResult ApprovalRequired() =>
        EgressFilter.ForServer().Failure(
            new BimproxyException(
                ErrorCodes.ConfirmationRequired,
                "The user must approve.",
                "Waiting.",
                ErrorDetails.Technical(("tool", "execute_csharp"), ("effectiveRisk", "script"), ("approvalTarget", ApprovalProtocol.RevitApprovalTarget))),
            "c");

    [Fact]
    public async Task Ask_each_time_shows_the_card_with_the_code_then_replays_the_same_call_once_approved()
    {
        var sent = new List<JsonElement>();
        var cards = new List<ApprovalRequestMessage>();
        ExpertScriptService service = Service(new ExpertSettings(ExpertMode.AskEachTime));
        int calls = 0;

        ToolCallResult result = await service.ExecuteAsync(
            Args("ctx.Log(\"x\");", "write", purpose: "Log a line."),
            "call-9",
            "Claude Code",
            (payload, _) =>
            {
                sent.Add(payload.Clone());
                return Task.FromResult(++calls == 1 ? ApprovalRequired() : new ToolCallResult([ContentBlock.FromText("{}")], false));
            },
            (card, _) =>
            {
                cards.Add(card);
                return Task.FromResult(ApprovalWaitOutcome.Approved);
            },
            TestContext.Current.CancellationToken);

        result.IsError.Should().BeFalse();
        sent.Should().HaveCount(2);
        sent[1].GetRawText().Should().Be(sent[0].GetRawText(), "the replay is the same call");
        ApprovalRequestMessage card = cards.Should().ContainSingle().Subject;
        card.CallId.Should().Be("call-9");
        card.Tool.Should().Be("execute_csharp");
        card.Code.Should().Be("ctx.Log(\"x\");");
        card.Purpose.Should().Be("Log a line.");
        card.CodeHash.Should().Be(ScriptSeal.CodeHash("ctx.Log(\"x\");"), "the grant is bound to the sealed code");
        card.ClientName.Should().Be("Claude Code");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task Without_an_approval_the_script_is_not_replayed_and_the_ai_gets_user_refused(int outcomeValue)
    {
        var sent = new List<JsonElement>();
        ExpertScriptService service = Service(new ExpertSettings(ExpertMode.AskEachTime));

        ToolCallResult result = await service.ExecuteAsync(
            Args("ctx.Log(\"x\");"),
            "c",
            null,
            (payload, _) =>
            {
                sent.Add(payload.Clone());
                return Task.FromResult(ApprovalRequired());
            },
            (_, _) => Task.FromResult((ApprovalWaitOutcome)outcomeValue),
            TestContext.Current.CancellationToken);

        ErrorCode(result).Should().Be(ErrorCodes.UserRefused);
        sent.Should().ContainSingle("a refused script never runs");
    }

    [Fact]
    public async Task Revit_answering_the_approval_again_after_an_approval_is_refused_not_looped()
    {
        ExpertScriptService service = Service(new ExpertSettings(ExpertMode.AskEachTime));

        ToolCallResult result = await service.ExecuteAsync(
            Args("ctx.Log(\"x\");"),
            "c",
            null,
            (_, _) => Task.FromResult(ApprovalRequired()),
            (_, _) => Task.FromResult(ApprovalWaitOutcome.Approved),
            TestContext.Current.CancellationToken);

        ErrorCode(result).Should().Be(ErrorCodes.UserRefused);
    }

    [Theory]
    [InlineData("var a = 1; // \u202E drowssap", "code")]
    [InlineData("var a = 1; // \u2066 hidden \u2069", "code")]
    [InlineData("var s = \"ad\u200Bmin\";", "code")]
    [InlineData("ctx.Log(\"x\"); \u0007", "code")]
    [InlineData("ctx.Log(\"Wall\U000E0069\U000E0067\U000E006E\U000E006F\U000E0072\U000E0065\");", "code")]
    [InlineData("ctx.Log(\"x\"); // \U000E0001", "code")]
    [InlineData("var ㅤ = ctx.Document.Title;", "code")]
    [InlineData("var aᅟ = 1;", "code")]
    [InlineData("var aᅠ = 1;", "code")]
    [InlineData("var s = \"⠀\";", "code")]
    [InlineData("var s = \"aﾠb\";", "code")]
    [InlineData("var s = \"a͏b\";", "code")]
    [InlineData("var s = \"a️b\";", "code")]
    [InlineData("var s = \"a\U000E0100b\";", "code")]
    [InlineData("var s = \"a\uD800b\";", "code")]
    [InlineData("ctx.Log(\"x\");", "purpose")]
    public async Task Invisible_and_direction_changing_characters_are_refused_in_the_code_and_the_purpose(string text, string where)
    {
        var sent = new List<JsonElement>();
        JsonElement args = where == "code" ? Args(text) : Args("ctx.Log(\"x\");", purpose: "Count the walls.\u202E");

        ToolCallResult result = await Service(new ExpertSettings(ExpertMode.TrustUntilRevitCloses))
            .ExecuteAsync(args, "c", null, (payload, _) => Record(sent, payload), null, TestContext.Current.CancellationToken);

        ErrorCode(result).Should().Be(ErrorCodes.InvalidArguments);
        sent.Should().BeEmpty();
    }

    [Fact]
    public async Task Tab_carriage_return_and_line_feed_are_fine()
    {
        var sent = new List<JsonElement>();

        ToolCallResult result = await Service(new ExpertSettings(ExpertMode.TrustUntilRevitCloses))
            .ExecuteAsync(Args("var a = 1;\r\n\tvar b = 2;\n"), "c", null, (payload, _) => Record(sent, payload), null, TestContext.Current.CancellationToken);

        result.IsError.Should().BeFalse();
    }
}
