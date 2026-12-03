// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using BIMproxy.Contracts.Privacy;
using BIMproxy.Core.Privacy;

namespace BIMproxy.Core.Tests;

/// <summary>The length bound of a Revit message never keeps part of a word (a cut name would escape the egress filter).</summary>
public sealed class BoundedTextTests
{
    [Theory]
    [InlineData("short text", 50, "short text")]
    [InlineData("one two three", 7, "one two")]
    [InlineData("one two three", 8, "one two")]
    [InlineData("one two three", 9, "one two")]
    [InlineData("one two three", 13, "one two three")]
    [InlineData("averyveryverylongword", 5, "")]
    [InlineData("a averyveryverylongword", 10, "a")]
    [InlineData("", 5, "")]
    public void The_text_is_cut_at_a_word_boundary_and_the_partial_last_word_is_dropped(string text, int max, string expected)
    {
        BoundedText.CutAtWordBoundary(text, max).Should().Be(expected);
    }

    [Fact]
    public void A_name_cut_in_the_middle_never_survives_so_the_egress_filter_does_not_miss_half_a_name()
    {
        var table = new AliasTable();
        _ = table.GetOrAdd("Tour Canari", Aliases.Project);
        string text = "Cannot open the model of Tour Canari now";
        string cutInTheMiddle = text.Substring(0, "Cannot open the model of Tour Cana".Length);

        // What a plain Substring left behind: half the name, which no filter can recognize.
        new EgressFilter(PrivacyLevel.Protected, table).FilterFreeText(cutInTheMiddle).Should().Contain("Cana");

        string bounded = BoundedText.CutAtWordBoundary(text, "Cannot open the model of Tour Cana".Length);

        bounded.Should().Be("Cannot open the model of Tour");
        bounded.Should().NotContain("Cana");
    }

    [Fact]
    public void A_limit_below_one_is_refused()
    {
        System.Action act = () => BoundedText.CutAtWordBoundary("x", 0);

        act.Should().Throw<System.ArgumentOutOfRangeException>();
    }
}
