// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Linq;
using BIMproxy.Core.Expert;
using BIMproxy.Revit.UI.ViewModels;

namespace BIMproxy.Core.Tests.Presentation;

/// <summary>The answer of a dialog rule is picked in a list of the known buttons.</summary>
public sealed class RuleAnswersTests
{
    [Fact]
    public void The_list_shows_every_known_button_once_in_the_stored_order()
    {
        RuleAnswerOption[] options = RuleAnswers.Options(key => "<" + key + ">").ToArray();

        options.Select(option => option.Name).Should().Equal(DialogButtons.Names);
        options.Should().HaveCount(12);
        options[0].Label.Should().Be("<Settings_ExpertButton_ok>");
        options.Select(option => option.Label).Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public void Every_answer_of_the_list_is_a_button_the_add_in_can_press()
    {
        foreach (RuleAnswerOption option in RuleAnswers.Options(key => key))
        {
            DialogButtons.TryGetResultCode(option.Name, out _).Should().BeTrue(option.Name);
        }
    }

    [Fact]
    public void A_new_rule_answers_with_the_first_button()
    {
        RuleAnswers.Default.Should().Be("ok");
    }

    [Theory]
    [InlineData("ok", "cancel", "cancel")]
    [InlineData("ok", "command_link_4", "command_link_4")]
    [InlineData("yes", "yes", "yes")]
    [InlineData("no", " Retry ", "retry")]
    public void Picking_a_known_answer_selects_it(string current, string chosen, string expected)
    {
        RuleAnswers.Select(current, chosen).Should().Be(expected);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("explode")]
    [InlineData("command_link_5")]
    public void Picking_nothing_or_an_unknown_answer_keeps_the_current_one(string? chosen)
    {
        RuleAnswers.Select("ignore", chosen).Should().Be("ignore");
    }

    [Theory]
    [InlineData("OK", "ok")]
    [InlineData(" close ", "close")]
    [InlineData("Command_Link_2", "command_link_2")]
    public void A_stored_answer_is_read_whatever_its_case(string stored, string expected)
    {
        RuleAnswers.Normalize(stored).Should().Be(expected);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("press anything")]
    public void A_stored_answer_that_is_not_a_button_becomes_the_default_one(string? stored)
    {
        RuleAnswers.Normalize(stored).Should().Be(RuleAnswers.Default);
    }

    [Fact]
    public void Every_answer_can_be_reached_from_any_other_in_one_choice()
    {
        // The former button went through the twelve answers one click at a time.
        foreach (string from in DialogButtons.Names)
        {
            foreach (string to in DialogButtons.Names)
            {
                RuleAnswers.Select(from, to).Should().Be(to);
            }
        }
    }
}
