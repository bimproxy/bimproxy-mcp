// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Text.Json;
using BIMproxy.Contracts.Responses;
using BIMproxy.Core.Expert;

namespace BIMproxy.Core.Tests.Expert;

/// <summary>What the audit journal keeps of a script call (ADR 0027 §2).</summary>
public sealed class ScriptJournalTests
{
    [Fact]
    public void The_journal_keeps_the_code_the_purpose_and_the_mode_but_not_the_binary_nor_the_seal()
    {
        const string arguments = """
            {"code":"ctx.Log(\"é\");","purpose":"Log one line.","mode":"read","timeoutSeconds":30,"assembly":"AAAAAAAAAAAAAAAAAAAAAAAA","seal":"abc123","allowFilesAndNetwork":true,"idempotencyKey":"k1"}
            """;

        string kept = ScriptJournal.RedactArguments("execute_csharp", arguments);

        using JsonDocument document = JsonDocument.Parse(kept);
        JsonElement root = document.RootElement;
        root.GetProperty("code").GetString().Should().Be("ctx.Log(\"é\");");
        root.GetProperty("purpose").GetString().Should().Be("Log one line.");
        root.GetProperty("mode").GetString().Should().Be("read");
        root.GetProperty("timeoutSeconds").GetInt32().Should().Be(30);
        root.GetProperty("idempotencyKey").GetString().Should().Be("k1");
        root.TryGetProperty("seal", out _).Should().BeFalse();
        root.GetProperty("assembly").GetString().Should().Be("(compiled assembly: 18 bytes)");
        kept.Should().Contain("é", "text is not escaped away");
    }

    [Theory]
    [InlineData("list_levels", "{\"limit\":5,\"assembly\":\"keep\"}")]
    [InlineData("execute_csharp", "[1,2]")]
    [InlineData("execute_csharp", "not json")]
    public void Other_tools_and_unreadable_arguments_are_kept_as_they_were_received(string tool, string arguments)
    {
        ScriptJournal.RedactArguments(tool, arguments).Should().Be(arguments);
    }

    [Fact]
    public void A_refusal_by_the_user_has_its_own_approval_label()
    {
        ScriptJournal.ApprovalLabelFor(ErrorCodes.UserRefused).Should().Be("refused-user");
        ScriptJournal.ApprovalLabelFor(ErrorCodes.ScriptFailed).Should().BeNull();
        ScriptJournal.ApprovalLabelFor(null).Should().BeNull();
    }
}
