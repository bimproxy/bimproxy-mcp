// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using BIMproxy.Core.Errors;
using BIMproxy.Core.Graphics;

namespace BIMproxy.Core.Tests;

/// <summary>Tests of <see cref="HexColor"/>: colours of graphic overrides.</summary>
public sealed class HexColorTests
{
    [Theory]
    [InlineData("#FF0000", 255, 0, 0)]
    [InlineData("00ff80", 0, 255, 128)]
    [InlineData("  #808080 ", 128, 128, 128)]
    public void Colours_are_parsed_with_or_without_the_hash(string text, int red, int green, int blue)
    {
        HexColor color = HexColor.Parse(text, "lineColor");

        color.Should().Be(new HexColor((byte)red, (byte)green, (byte)blue));
    }

    [Fact]
    public void A_colour_is_formatted_back_as_hex()
    {
        HexColor.Parse("#0a0B0c", "x").ToString().Should().Be("#0A0B0C");
    }

    [Theory]
    [InlineData("")]
    [InlineData("#FFF")]
    [InlineData("#GG0000")]
    [InlineData("red")]
    [InlineData("#FF00001")]
    public void Invalid_colours_are_refused_with_the_argument_name(string text)
    {
        BimproxyException error = FluentActions.Invoking(() => HexColor.Parse(text, "overrides.lineColor")).Should().Throw<BimproxyException>().Which;

        error.Code.Should().Be("invalid_arguments");
        error.Message.Should().Contain("overrides.lineColor");
    }
}
