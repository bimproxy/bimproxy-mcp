// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using BIMproxy.Core.Expert;
using BIMproxy.Server.Expert;

namespace BIMproxy.Server.Tests.Expert;

/// <summary>Literals with aliases are wrapped in a run-time call and nothing else of the code changes: the server never sees a real value (ADR 0027 §2).</summary>
public sealed class ScriptLiteralAliasesTests
{
    private static string Rewrite(string code) => ScriptLiteralAliases.Rewrite(code, out _);

    [Fact]
    public void A_regular_literal_is_wrapped_as_written()
    {
        Rewrite("var a = \"Client PROJECT_1\"; var b = \"x\";").Should().Be("var a = ScriptContext.Restore(\"Client PROJECT_1\"); var b = \"x\";");
    }

    [Fact]
    public void Verbatim_and_raw_literals_are_wrapped_as_written()
    {
        Rewrite("var a = @\"C:\\PERSON_3\"; var b = \"\"\"PROJECT_1\"\"\";").Should().Be("var a = ScriptContext.Restore(@\"C:\\PERSON_3\"); var b = ScriptContext.Restore(\"\"\"PROJECT_1\"\"\");");
    }

    [Fact]
    public void An_interpolated_string_wraps_its_text_parts_only()
    {
        Rewrite("var s = $\"PROJECT_1 {PROJECT_1} and {{PERSON_3}}\";")
            .Should().Be("var s = $\"{ScriptContext.Restore(\"PROJECT_1 \")}{PROJECT_1}{ScriptContext.Restore(\" and {PERSON_3}\")}\";");
    }

    [Fact]
    public void Identifiers_comments_and_literals_without_alias_are_never_touched()
    {
        const string code = "// PROJECT_1 in a comment\nvar PROJECT_1 = 3;\nvar x = PROJECT_1 + 1; /* PERSON_3 */\nvar s = \"nothing\"; var t = \"XPROJECT_1 PROJECT_1x\";";

        Rewrite(code).Should().Be(code);
    }

    [Theory]
    [InlineData("const string A = \"PROJECT_1\";")]
    [InlineData("[System.Obsolete(\"PROJECT_1\")] class C { public void Execute(ScriptContext ctx) { } }")]
    [InlineData("class C { const string A = \"PROJECT_1\"; public void Execute(ScriptContext ctx) { } }")]
    [InlineData("class C { public void Execute(ScriptContext ctx) { switch (\"a\") { case \"PROJECT_1\": break; } } }")]
    [InlineData("class C { public void M(string p = \"PROJECT_1\") { } public void Execute(ScriptContext ctx) { } }")]
    public void A_constant_position_is_left_unchanged_and_reported(string code)
    {
        string result = ScriptLiteralAliases.Rewrite(code, out bool skipped);

        result.Should().Be(code);
        skipped.Should().BeTrue();
    }

    [Fact]
    public void A_wrapped_literal_next_to_a_constant_is_still_wrapped()
    {
        string result = ScriptLiteralAliases.Rewrite("class C { const string A = \"PROJECT_1\"; public void Execute(ScriptContext ctx) { ctx.Log(\"PROJECT_1\"); } }", out bool skipped);

        skipped.Should().BeTrue();
        result.Should().Contain("const string A = \"PROJECT_1\"").And.Contain("ctx.Log(ScriptContext.Restore(\"PROJECT_1\"))");
    }

    [Fact]
    public void The_rewritten_code_compiles_and_the_constant_warning_is_a_note_of_the_result()
    {
        var compiler = new ScriptCompiler(ScriptTestReferences.Get());

        ScriptCompilation wrapped = compiler.Compile("ctx.Log(\"Client PROJECT_1\"); ctx.Log($\"{1} PERSON_3\");", ScriptPolicy.Strict);
        ScriptCompilation constant = compiler.Compile("class C { const string A = \"PROJECT_1\"; public void Execute(ScriptContext ctx) { ctx.Log(A); } }", ScriptPolicy.Strict);

        wrapped.Succeeded.Should().BeTrue(string.Join("; ", System.Linq.Enumerable.Select(wrapped.Errors, e => e.Message)));
        wrapped.Notes.Should().BeEmpty();
        constant.Succeeded.Should().BeTrue();
        constant.Notes.Should().Equal(ScriptNotes.AliasesInConstants);
    }
}
