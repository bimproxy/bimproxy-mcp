// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using BIMproxy.Revit.UI.ViewModels;

namespace BIMproxy.Core.Tests.Presentation;

/// <summary>Rules of the number fields of the safety limits: the arrow keys step by 1, the page keys by 10.</summary>
public sealed class NumberStepTests
{
    [Fact]
    public void The_arrow_keys_step_by_one_and_the_page_keys_by_ten()
    {
        NumberStep.Small.Should().Be(1);
        NumberStep.Large.Should().Be(10);
    }

    [Theory]
    [InlineData("50", 1, "51")]
    [InlineData("50", -1, "49")]
    [InlineData("50", 10, "60")]
    [InlineData("50", -10, "40")]
    [InlineData(" 7 ", 1, "8")]
    public void A_whole_number_is_stepped(string text, int delta, string expected)
    {
        NumberStep.Apply(text, delta).Should().Be(expected);
    }

    [Theory]
    [InlineData("0", -1)]
    [InlineData("3", -10)]
    [InlineData("-4", 1)]
    public void A_step_never_goes_below_zero(string text, int delta)
    {
        NumberStep.Apply(text, delta).Should().Be("0", "a limit is never negative");
    }

    [Fact]
    public void A_step_never_overflows()
    {
        NumberStep.Apply(int.MaxValue.ToString(System.Globalization.CultureInfo.InvariantCulture), 10)
            .Should().Be(int.MaxValue.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("abc")]
    [InlineData("1.5")]
    [InlineData("12 000")]
    public void A_text_that_is_not_a_whole_number_is_left_as_typed(string? text)
    {
        NumberStep.Apply(text, 1).Should().BeNull("the page then shows its own validation message");
    }
}
