// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Text.Json;
using BIMproxy.Core.Expert;

namespace BIMproxy.Core.Tests.Expert;

/// <summary>The seals and journal of script modules (ADR 0037 section 4): what the server proves to the add-in, and what is kept.</summary>
public sealed class ScriptModuleSealTests
{
    private static readonly byte[] Assembly = [1, 2, 3, 4];

    [Fact]
    public void A_module_name_is_part_of_the_seal_of_a_run()
    {
        string seal = ScriptSeal.Compute("token", "code", Assembly, "read", false, false, null, "number-doors");

        ScriptSeal.Verify("token", "code", Assembly, "read", false, false, seal, null, "number-doors").Should().BeTrue();
        ScriptSeal.Verify("token", "code", Assembly, "read", false, false, seal, null, "other-module").Should().BeFalse();
        ScriptSeal.Verify("token", "code", Assembly, "read", false, false, seal, null, null).Should().BeFalse("a new script cannot pass for a module");
    }

    [Fact]
    public void A_script_without_a_module_is_sealed_as_before()
    {
        string withoutName = ScriptSeal.Compute("token", "code", Assembly, "read", false, false, "{}");

        ScriptSeal.Verify("token", "code", Assembly, "read", false, false, withoutName, "{}", null).Should().BeTrue();
        ScriptSeal.Verify("token", "code", Assembly, "read", false, false, withoutName, "{}", "x").Should().BeFalse("a module name cannot be added to a sealed script");
    }

    [Fact]
    public void The_seal_of_a_save_covers_name_purpose_mode_code_and_permissions()
    {
        string seal = ScriptSeal.ComputeModule("token", "number-doors", "Numbers doors.", "write", "code", false, false);

        ScriptSeal.VerifyModule("token", "number-doors", "Numbers doors.", "write", "code", false, false, seal).Should().BeTrue();
        ScriptSeal.VerifyModule("token", "number-doors", "Numbers doors.", "write", "code", false, false, seal.ToUpperInvariant()).Should().BeTrue();
        ScriptSeal.VerifyModule("other", "number-doors", "Numbers doors.", "write", "code", false, false, seal).Should().BeFalse("another session");
        ScriptSeal.VerifyModule("token", "number-door", "Numbers doors.", "write", "code", false, false, seal).Should().BeFalse("another name");
        ScriptSeal.VerifyModule("token", "number-doors", "Other.", "write", "code", false, false, seal).Should().BeFalse("another purpose");
        ScriptSeal.VerifyModule("token", "number-doors", "Numbers doors.", "read", "code", false, false, seal).Should().BeFalse("another mode");
        ScriptSeal.VerifyModule("token", "number-doors", "Numbers doors.", "write", "code2", false, false, seal).Should().BeFalse("other code");
        ScriptSeal.VerifyModule("token", "number-doors", "Numbers doors.", "write", "code", true, false, seal).Should().BeFalse("other permission");
        ScriptSeal.VerifyModule("token", "number-doors", "Numbers doors.", "write", "code", false, true, seal).Should().BeFalse("other permission");
        ScriptSeal.VerifyModule("token", "number-doors", "Numbers doors.", "write", "code", false, false, null).Should().BeFalse();
        ScriptSeal.VerifyModule("token", "number-doors", "Numbers doors.", "write", "code", false, false, "").Should().BeFalse();
    }

    [Fact]
    public void A_save_seal_is_never_a_script_seal()
    {
        string save = ScriptSeal.ComputeModule("token", "number-doors", "p", "read", "code", false, false);

        ScriptSeal.Verify("token", "code", Assembly, "read", false, false, save).Should().BeFalse();
    }

    [Fact]
    public void The_approval_of_a_save_cannot_be_used_to_run_the_same_code_and_the_reverse()
    {
        string save = ScriptSeal.ModuleSaveApprovalHash("code", "number-doors", "read");

        save.Should().NotBe(ScriptSeal.ApprovalHash("code", null));
        save.Should().NotBe(ScriptSeal.ModuleSaveApprovalHash("code", "number-doors", "write"));
        save.Should().NotBe(ScriptSeal.ModuleSaveApprovalHash("code", "other-name", "read"));
        save.Should().NotBe(ScriptSeal.ModuleSaveApprovalHash("code2", "number-doors", "read"));
    }

    [Fact]
    public void The_journal_of_a_save_keeps_the_code_and_the_name_but_not_the_seal()
    {
        const string arguments = """{"operation":"save","name":"number-doors","purpose":"p","mode":"write","code":"ctx.Log(1);","seal":"abc","allowPrograms":false}""";

        string kept = ScriptJournal.RedactArguments("manage_script_modules", arguments);

        using JsonDocument document = JsonDocument.Parse(kept);
        document.RootElement.GetProperty("name").GetString().Should().Be("number-doors");
        document.RootElement.GetProperty("code").GetString().Should().Be("ctx.Log(1);");
        document.RootElement.TryGetProperty("seal", out _).Should().BeFalse();
    }

    [Fact]
    public void The_journal_of_a_module_run_keeps_the_module_name_and_hash_with_the_call()
    {
        const string arguments = """{"code":"c","purpose":"p","mode":"read","module":"number-doors","moduleSha256":"abc123","assembly":"AAAA","seal":"s"}""";

        string kept = ScriptJournal.RedactArguments("execute_csharp", arguments);

        using JsonDocument document = JsonDocument.Parse(kept);
        document.RootElement.GetProperty("module").GetString().Should().Be("number-doors");
        document.RootElement.GetProperty("moduleSha256").GetString().Should().Be("abc123");
        document.RootElement.TryGetProperty("seal", out _).Should().BeFalse();
    }
}
