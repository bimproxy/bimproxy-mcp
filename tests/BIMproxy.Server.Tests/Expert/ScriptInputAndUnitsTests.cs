// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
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
using BIMproxy.Server.Expert;
using BIMproxy.Server.Tools;

namespace BIMproxy.Server.Tests.Expert;

/// <summary>
/// <c>ctx.Input</c> and the unit helpers of the generated <c>ScriptContext</c> (ADR 0037 section 3): they compile, they run in the
/// test process without Revit, the aliases inside the input come back to their real value only when the script reads it, and the
/// input is sealed with the code.
/// </summary>
public sealed class ScriptInputAndUnitsTests
{
    private const string Token = "session-token-for-tests";

    private static readonly SessionInfo Session = new(SessionInfo.CurrentSchemaVersion, "instance", "pipe", Token, 4242, DateTime.UtcNow, "revit", "2027", IpcProtocol.Version);

    private static ScriptCompilation Compile(string code) => new ScriptCompiler(ScriptTestReferences.Get()).Compile(code, ScriptPolicy.Strict);

    [Fact]
    public void The_four_helpers_and_the_input_compile_into_the_script()
    {
        ScriptCompilation result = Compile("""
            double feet = ctx.Metres(3.0);
            double metres = ctx.ToMetres(feet);
            double radians = ctx.Degrees(90.0);
            double degrees = ctx.ToDegrees(radians);
            string name = ctx.Input.GetProperty("name").GetString();
            ctx.Return(new { feet, metres, radians, degrees, name });
            """);

        result.Succeeded.Should().BeTrue(string.Join("; ", result.Errors.Select(e => e.Message).Concat(result.Violations.Select(v => v.Message))));
        result.SupportsInput.Should().BeTrue();
    }

    [Fact]
    public void The_helpers_convert_between_the_si_units_of_the_ai_and_the_feet_and_radians_of_the_api()
    {
        object context = NewContext(Compile("ctx.Log(\"x\");"), inputJson: null, aliases: null);

        Call<double>(context, "Metres", 0.3048).Should().BeApproximately(1.0, 1e-12);
        Call<double>(context, "Metres", 1.0).Should().BeApproximately(3.280839895013123, 1e-12);
        Call<double>(context, "ToMetres", 10.0).Should().BeApproximately(3.048, 1e-12);
        Call<double>(context, "Degrees", 180.0).Should().BeApproximately(Math.PI, 1e-12);
        Call<double>(context, "ToDegrees", Math.PI / 2).Should().BeApproximately(90.0, 1e-12);
        Call<double>(context, "ToMetres", Call<double>(context, "Metres", 7.25)).Should().BeApproximately(7.25, 1e-12);
    }

    [Fact]
    public void An_alias_nested_in_the_input_gets_its_real_value_in_the_strings_only()
    {
        object context = NewContext(
            Compile("ctx.Log(\"x\");"),
            """{"owner":"PROJECT_1","list":["a PERSON_2 b",{"deep":["CLIENT_3"]}],"PROJECT_1":"key","n":12.50,"ok":true,"none":null,"unknown":"PERSON_999"}""",
            new Dictionary<string, string> { ["PROJECT_1"] = "Real Tower", ["PERSON_2"] = "Jo", ["CLIENT_3"] = "Acme" });

        JsonElement input = ReadInput(context);

        input.GetProperty("owner").GetString().Should().Be("Real Tower");
        input.GetProperty("list")[0].GetString().Should().Be("a Jo b");
        input.GetProperty("list")[1].GetProperty("deep")[0].GetString().Should().Be("Acme");
        input.GetProperty("PROJECT_1").GetString().Should().Be("key", "a property name is not a value");
        input.GetProperty("n").GetRawText().Should().Be("12.50", "numbers are kept as written");
        input.GetProperty("ok").GetBoolean().Should().BeTrue();
        input.GetProperty("none").ValueKind.Should().Be(JsonValueKind.Null);
        input.GetProperty("unknown").GetString().Should().Be("PERSON_999", "an alias the table does not know stays as it is");
    }

    [Fact]
    public void Without_input_the_script_reads_json_null()
    {
        object context = NewContext(Compile("ctx.Log(\"x\");"), inputJson: null, aliases: null);

        ReadInput(context).ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Fact]
    public void A_reference_set_without_system_text_json_still_compiles_scripts_without_input()
    {
        ScriptReferenceSet full = ScriptTestReferences.Get();
        ScriptReferenceSet withoutJson = ScriptReferenceSet.FromFiles(full.Files.Where(f => !f.EndsWith("System.Text.Json.dll", StringComparison.OrdinalIgnoreCase)));

        ScriptCompilation plain = new ScriptCompiler(withoutJson).Compile("ctx.Log(\"x\"); ctx.Return(ctx.Metres(1));", ScriptPolicy.Strict);
        ScriptCompilation withInput = new ScriptCompiler(withoutJson).Compile("ctx.Return(ctx.Input);", ScriptPolicy.Strict);

        plain.Succeeded.Should().BeTrue();
        plain.SupportsInput.Should().BeFalse();
        withInput.Succeeded.Should().BeFalse("the context has no Input where scripts cannot use System.Text.Json");
    }

    [Fact]
    public void The_tokens_of_the_strings_of_the_input_are_found_and_nothing_else()
    {
        IReadOnlyList<string> tokens = ScriptLiteralAliases.FindTokensInJson("""{"a":"PROJECT_1 and PERSON_2","PROJECT_9":["CLIENT_3",{"b":"x"}],"n":4}""");

        tokens.Should().BeEquivalentTo("PROJECT_1", "PERSON_2", "CLIENT_3");
    }

    [Fact]
    public async Task The_input_is_sent_as_sealed_text_with_its_alias_tokens()
    {
        var sent = new List<JsonElement>();
        const string Input = """{"owner":"PROJECT_1","items":["PERSON_2"]}""";

        ToolCallResult result = await Service().ExecuteAsync(Args("ctx.Log(\"PERSON_7\");", Input), "call-1", null, (payload, _) => Record(sent, payload), null, TestContext.Current.CancellationToken);

        result.IsError.Should().BeFalse();
        ExecuteCsharpCompiledRequest compiled = sent.Single().Deserialize(ContractsJsonContext.Default.ExecuteCsharpCompiledRequest)!;
        compiled.InputJson.Should().Be(Input);
        compiled.AliasTokens.Should().BeEquivalentTo("PROJECT_1", "PERSON_2", "PERSON_7");
        byte[] assembly = Convert.FromBase64String(compiled.Assembly);
        ScriptSeal.Verify(Token, compiled.Code, assembly, compiled.Mode, false, false, compiled.Seal, compiled.InputJson).Should().BeTrue();
        ScriptSeal.Verify(Token, compiled.Code, assembly, compiled.Mode, false, false, compiled.Seal, """{"owner":"PROJECT_2"}""").Should().BeFalse("other input");
        ScriptSeal.Verify(Token, compiled.Code, assembly, compiled.Mode, false, false, compiled.Seal, null).Should().BeFalse("input removed");
    }

    [Fact]
    public async Task A_call_without_input_sends_none_and_its_seal_does_not_cover_one()
    {
        var sent = new List<JsonElement>();

        _ = await Service().ExecuteAsync(Args("ctx.Log(\"x\");", null), "call-1", null, (payload, _) => Record(sent, payload), null, TestContext.Current.CancellationToken);

        ExecuteCsharpCompiledRequest compiled = sent.Single().Deserialize(ContractsJsonContext.Default.ExecuteCsharpCompiledRequest)!;
        compiled.InputJson.Should().BeNull();
        ScriptSeal.Verify(Token, compiled.Code, Convert.FromBase64String(compiled.Assembly), compiled.Mode, false, false, compiled.Seal, "{}").Should().BeFalse("an input added afterwards");
    }

    [Fact]
    public async Task An_input_over_256_kilobytes_is_refused_and_nothing_is_sent()
    {
        var sent = new List<JsonElement>();
        string input = "{\"a\":\"" + new string('x', ExecuteCsharpTool.MaxInputBytes) + "\"}";

        ToolCallResult result = await Service().ExecuteAsync(Args("ctx.Log(\"x\");", input), "call-1", null, (payload, _) => Record(sent, payload), null, TestContext.Current.CancellationToken);

        result.IsError.Should().BeTrue();
        using JsonDocument error = JsonDocument.Parse(result.Content[0].Text!);
        error.RootElement.GetProperty("error").GetProperty("code").GetString().Should().Be(ErrorCodes.InvalidArguments);
        sent.Should().BeEmpty();
    }

    [Fact]
    public async Task An_input_that_is_not_an_object_is_invalid_arguments()
    {
        var sent = new List<JsonElement>();

        ToolCallResult result = await Service().ExecuteAsync(Args("ctx.Log(\"x\");", "[1,2]"), "call-1", null, (payload, _) => Record(sent, payload), null, TestContext.Current.CancellationToken);

        result.IsError.Should().BeTrue();
        using JsonDocument error = JsonDocument.Parse(result.Content[0].Text!);
        error.RootElement.GetProperty("error").GetProperty("code").GetString().Should().Be(ErrorCodes.InvalidArguments);
        sent.Should().BeEmpty();
    }

    [Fact]
    public async Task A_dry_run_checks_the_input_and_sends_nothing()
    {
        var sent = new List<JsonElement>();

        ToolCallResult result = await Service().ExecuteAsync(Args("ctx.Log(\"x\");", """{"a":1}""", dryRun: true), "call-1", null, (payload, _) => Record(sent, payload), null, TestContext.Current.CancellationToken);

        result.IsError.Should().BeFalse();
        sent.Should().BeEmpty();
    }

    [Fact]
    public void The_approval_text_shows_the_input_as_sent_and_cuts_a_long_one_with_the_count()
    {
        ExpertScriptService.ApprovalText("code();", null).Should().Be("code();");
        ExpertScriptService.ApprovalText("code();", """{"a":"PROJECT_1"}""").Should().StartWith("code();").And.Contain("""{"a":"PROJECT_1"}""");

        string longInput = "{\"a\":\"" + new string('x', 3000) + "\"}";
        string shown = ExpertScriptService.ApprovalText("code();", longInput);

        shown.Should().Contain("…(" + (longInput.Length - ExpertScriptService.MaxInputShown) + " more chars)");
        shown.Length.Should().BeLessThan(ExpertScriptService.MaxInputShown + 200);
    }

    [Fact]
    public void An_approval_of_a_code_and_input_pair_is_not_valid_for_another_input()
    {
        string pair = ScriptSeal.ApprovalHash("code();", """{"a":1}""");

        pair.Should().NotBe(ScriptSeal.ApprovalHash("code();", """{"a":2}"""));
        pair.Should().NotBe(ScriptSeal.ApprovalHash("code();", null));
        pair.Should().NotBe(ScriptSeal.ApprovalHash("other();", """{"a":1}"""));
        ScriptSeal.ApprovalHash("code();", null).Should().Be(ScriptSeal.CodeHash("code();"));
    }

    [Fact]
    public async Task The_card_carries_the_input_and_a_hash_that_covers_it()
    {
        var cards = new List<ApprovalRequestMessage>();
        int calls = 0;
        const string Input = """{"owner":"PROJECT_1"}""";
        ToolCallResult needsApproval = EgressFilter.ForServer().Failure(
            new BimproxyException(
                ErrorCodes.ConfirmationRequired,
                "The user must approve.",
                "Waiting.",
                ErrorDetails.Technical(("tool", "execute_csharp"), ("approvalTarget", ApprovalProtocol.RevitApprovalTarget))),
            "c");

        _ = await Service().ExecuteAsync(
            Args("ctx.Log(\"x\");", Input),
            "call-1",
            null,
            (_, _) => Task.FromResult(++calls == 1 ? needsApproval : new ToolCallResult([ContentBlock.FromText("{}")], false)),
            (card, _) =>
            {
                cards.Add(card);
                return Task.FromResult(ApprovalWaitOutcome.Approved);
            },
            TestContext.Current.CancellationToken);

        ApprovalRequestMessage shown = cards.Should().ContainSingle().Subject;
        shown.Code.Should().Contain("ctx.Log").And.Contain(Input);
        shown.CodeHash.Should().Be(ScriptSeal.ApprovalHash("ctx.Log(\"x\");", Input));
    }

    private static ExpertScriptService Service() =>
        new(
            () => new ExpertSettings(ExpertMode.TrustUntilRevitCloses),
            _ => Task.FromResult(Session),
            (_, _) => new ScriptCompiler(ScriptTestReferences.Get()),
            EgressFilter.ForServer());

    private static JsonElement Args(string code, string? inputJson, bool dryRun = false)
    {
        var text = new StringBuilder("{\"code\":").Append(JsonSerializer.Serialize(code))
            .Append(",\"purpose\":\"Check the input.\",\"mode\":\"read\",\"dryRun\":").Append(dryRun ? "true" : "false");
        if (inputJson is not null)
        {
            _ = text.Append(",\"input\":").Append(inputJson);
        }

        using JsonDocument document = JsonDocument.Parse(text.Append('}').ToString());
        return document.RootElement.Clone();
    }

    private static Task<ToolCallResult> Record(List<JsonElement> sent, JsonElement payload)
    {
        sent.Add(payload.Clone());
        return Task.FromResult(new ToolCallResult([ContentBlock.FromText("{}")], false));
    }

    // The compiled ScriptContext is loaded in the test process; its constructor needs Revit, so it is skipped: only what the tests read is set.
    private static object NewContext(ScriptCompilation compiled, string? inputJson, Dictionary<string, string>? aliases)
    {
        compiled.Succeeded.Should().BeTrue(string.Join("; ", compiled.Errors.Select(e => e.Message)));
        Type type = Assembly.Load(compiled.Assembly!).GetType("ScriptContext", throwOnError: true)!;
        object context = RuntimeHelpers.GetUninitializedObject(type);
        type.GetField("_aliases", BindingFlags.NonPublic | BindingFlags.Static)!.SetValue(null, aliases);
        type.GetField(ScriptSourceBuilder.InputFieldName, BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(context, inputJson);
        return context;
    }

    private static JsonElement ReadInput(object context) =>
        (JsonElement)context.GetType().GetProperty("Input", BindingFlags.Public | BindingFlags.Instance)!.GetValue(context)!;

    private static T Call<T>(object context, string method, double value) =>
        (T)context.GetType().GetMethod(method, BindingFlags.Public | BindingFlags.Instance)!.Invoke(context, [value])!;
}
