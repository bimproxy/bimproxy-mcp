// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using BIMproxy.Core.Expert;

namespace BIMproxy.Core.Tests.Expert;

/// <summary>Which Revit dialogs are answered, with which button, and by whom (ADR 0027 §3).</summary>
public sealed class DialogAnswerPolicyTests
{
    private static ExpertSettings With(DialogAnswerMode mode, params DialogRule[] rules) =>
        new(ExpertMode.Off, false, false, mode, rules);

    [Fact]
    public void Never_answers_nothing_even_with_rules_and_ai_answers()
    {
        ExpertSettings settings = With(DialogAnswerMode.Never, new DialogRule("Dialog_Revit_Missing", "ok"));

        DialogAnswerPolicy.Decide(settings, [new DialogRule("Dialog_Revit_Missing", "yes")], "Dialog_Revit_Missing", "text").Should().BeNull();
    }

    [Fact]
    public void With_my_rules_the_first_matching_rule_wins()
    {
        ExpertSettings settings = With(DialogAnswerMode.WithMyRules, new DialogRule("Dialog_*", "ok"), new DialogRule("Dialog_Revit_Missing", "no"));

        DialogAnswer? answer = DialogAnswerPolicy.Decide(settings, null, "Dialog_Revit_Missing", "Missing links");

        answer.Should().NotBeNull();
        answer!.Button.Should().Be("ok");
        answer.ResultCode.Should().Be(1);
        answer.Source.Should().Be(DialogAnswerPolicy.UserRuleSource);
    }

    [Fact]
    public void A_dialog_that_matches_no_rule_is_left_to_the_safe_default()
    {
        ExpertSettings settings = With(DialogAnswerMode.WithMyRules, new DialogRule("Dialog_Revit_Missing", "ok"));

        DialogAnswerPolicy.Decide(settings, null, "Dialog_Revit_Other", "something else").Should().BeNull();
    }

    [Fact]
    public void The_ai_answers_count_only_when_the_user_chose_as_the_ai_decides()
    {
        DialogRule[] ai = [new DialogRule("Dialog_Revit_Missing", "yes")];

        DialogAnswerPolicy.Decide(With(DialogAnswerMode.WithMyRules), ai, "Dialog_Revit_Missing", null).Should().BeNull();
        DialogAnswerPolicy.Decide(With(DialogAnswerMode.Never), ai, "Dialog_Revit_Missing", null).Should().BeNull();

        DialogAnswer? answer = DialogAnswerPolicy.Decide(With(DialogAnswerMode.AsTheAiDecides), ai, "Dialog_Revit_Missing", null);
        answer.Should().NotBeNull();
        answer!.Source.Should().Be(DialogAnswerPolicy.AiAnswerSource);
        answer.ResultCode.Should().Be(6);
    }

    [Fact]
    public void As_the_ai_decides_the_users_rules_still_apply_after_the_ai_answers()
    {
        ExpertSettings settings = With(DialogAnswerMode.AsTheAiDecides, new DialogRule("Dialog_Revit_Rule", "cancel"));

        DialogAnswer? fromRule = DialogAnswerPolicy.Decide(settings, [new DialogRule("Dialog_Revit_Other", "ok")], "Dialog_Revit_Rule", null);

        fromRule!.Source.Should().Be(DialogAnswerPolicy.UserRuleSource);
        fromRule.ResultCode.Should().Be(2);
    }

    [Theory]
    [InlineData("Dialog_Revit_Missing", "Dialog_Revit_Missing", null, true)]
    [InlineData("dialog_revit_missing", "Dialog_Revit_Missing", null, true)]
    [InlineData("Dialog_Revit_*", "Dialog_Revit_Missing", null, true)]
    [InlineData("Dialog_Revit", "Dialog_Revit_Missing", null, false)]
    [InlineData("save changes", "", "Do you want to SAVE CHANGES to the project?", true)]
    [InlineData("save*project", "", "Do you want to save changes to the project?", true)]
    [InlineData("nothing like it", "Dialog_X", "Some text", false)]
    [InlineData("", "Dialog_X", "Some text", false)]
    [InlineData("   ", "Dialog_X", "Some text", false)]
    public void Patterns_match_the_id_as_a_whole_or_the_text_as_a_part(string pattern, string id, string? text, bool expected)
    {
        DialogAnswerPolicy.Matches(pattern, id, text).Should().Be(expected);
    }

    [Fact]
    public void Special_characters_of_a_pattern_are_taken_literally()
    {
        DialogAnswerPolicy.Matches("(.*)", "Dialog_X", "plain text").Should().BeFalse();
        DialogAnswerPolicy.Matches("a.b", "", "a.b").Should().BeTrue();
        DialogAnswerPolicy.Matches("a.b", "", "axb").Should().BeFalse();
    }

    [Theory]
    [InlineData("ok", 1)]
    [InlineData("CANCEL", 2)]
    [InlineData("abort", 3)]
    [InlineData("retry", 4)]
    [InlineData("ignore", 5)]
    [InlineData("yes", 6)]
    [InlineData("no", 7)]
    [InlineData("close", 8)]
    [InlineData("command_link_1", 1001)]
    [InlineData("command_link_4", 1004)]
    public void Every_button_has_the_result_code_revit_expects(string button, int code)
    {
        DialogButtons.TryGetResultCode(button, out int result).Should().BeTrue();
        result.Should().Be(code);
    }

    [Fact]
    public void An_unknown_button_has_no_code()
    {
        DialogButtons.TryGetResultCode("explode", out _).Should().BeFalse();
        DialogButtons.TryGetResultCode(null, out _).Should().BeFalse();
    }

    [Fact]
    public void Registered_answers_are_valid_for_the_next_call_only()
    {
        var registry = new DialogAnswerRegistry();
        registry.Register([new DialogRule("Dialog_X", "ok")]);

        registry.TakeForCall().Should().ContainSingle();
        registry.TakeForCall().Should().BeEmpty("a second call never sees them");
    }

    [Fact]
    public void Registered_answers_expire()
    {
        DateTimeOffset now = DateTimeOffset.Parse("2026-12-02T10:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
        var registry = new DialogAnswerRegistry(() => now);
        registry.Register([new DialogRule("Dialog_X", "ok")]);
        now += DialogAnswerRegistry.Lifetime + TimeSpan.FromSeconds(1);

        registry.TakeForCall().Should().BeEmpty();
    }

    [Fact]
    public void A_new_registration_replaces_the_old_one()
    {
        var registry = new DialogAnswerRegistry();
        registry.Register([new DialogRule("first", "ok")]);
        registry.Register([new DialogRule("second", "no")]);

        registry.TakeForCall().Should().ContainSingle().Which.Pattern.Should().Be("second");
    }

    // The AI's part patterns see the message with aliases (ADR 0016): a piece of a hidden value matches nothing.
    [Fact]
    public void The_ai_answers_match_the_message_as_the_ai_sees_it_and_the_users_rules_the_real_one()
    {
        const string real = "Canary Tower.rvt is missing";
        const string shown = "FILE_1 is missing";
        DialogRule[] ai = [new DialogRule("nary To", "yes")];

        DialogAnswerPolicy.Decide(With(DialogAnswerMode.AsTheAiDecides), ai, string.Empty, real, shown).Should().BeNull();
        DialogAnswerPolicy.Decide(With(DialogAnswerMode.AsTheAiDecides), [new DialogRule("FILE_1 is*", "yes")], string.Empty, real, shown)
            .Should().NotBeNull();
        DialogAnswerPolicy.Decide(With(DialogAnswerMode.WithMyRules, new DialogRule("nary To", "ok")), null, string.Empty, real, shown)
            .Should().NotBeNull();
    }
}
