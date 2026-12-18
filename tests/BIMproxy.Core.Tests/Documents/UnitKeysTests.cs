// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using BIMproxy.Core.Documents;

namespace BIMproxy.Core.Tests.Documents;

/// <summary>Tests of <see cref="UnitKeys"/>.</summary>
public sealed class UnitKeysTests
{
    [Theory]
    [InlineData("autodesk.unit.unit:millimeters-1.0.1", "millimeters")]
    [InlineData("autodesk.spec.aec:length-2.0.0", "length")]
    [InlineData("autodesk.unit.symbol:mm-1.0.1", "mm")]
    [InlineData("autodesk.unit.unit:feetFractionalInches-1.0.1", "feetFractionalInches")]
    [InlineData("length", "length")]
    [InlineData("", "none")]
    [InlineData(null, "none")]
    public void The_key_is_the_name_without_namespace_and_version(string? typeId, string expected)
    {
        UnitKeys.KeyOf(typeId).Should().Be(expected);
    }

    [Fact]
    public void A_key_matches_ignoring_case_and_spaces()
    {
        UnitKeys.Matches(" Millimeters ", "autodesk.unit.unit:millimeters-1.0.1").Should().BeTrue();
        UnitKeys.Matches("meters", "autodesk.unit.unit:millimeters-1.0.1").Should().BeFalse();
        UnitKeys.Matches(null, "autodesk.unit.unit:millimeters-1.0.1").Should().BeFalse();
        UnitKeys.Matches("none", null).Should().BeTrue();
    }
}

/// <summary>Tests of <see cref="UnitFormatState"/>.</summary>
public sealed class UnitFormatStateTests
{
    [Fact]
    public void A_state_survives_encoding()
    {
        var state = new UnitFormatState("autodesk.unit.unit:millimeters-1.0.1", "autodesk.unit.symbol:mm-1.0.1", 0.01, true, false, true, false, true);
        UnitFormatState.Decode(state.Encode()).Should().Be(state);
    }

    [Fact]
    public void A_state_without_symbol_survives_encoding()
    {
        var state = new UnitFormatState("autodesk.unit.unit:degrees-1.0.1", string.Empty, 1, false, false, false, false, false);
        UnitFormatState.Decode(state.Encode()).Should().Be(state);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("a;b;c")]
    [InlineData(";;1;0;0;0;0;0")]
    [InlineData("u;s;x;0;0;0;0;0")]
    public void Text_that_is_not_a_state_gives_nothing(string? text)
    {
        UnitFormatState.Decode(text).Should().BeNull();
    }
}
