// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using BIMproxy.Core.Expert;

namespace BIMproxy.Core.Tests.Expert;

/// <summary>The seal that proves the add-in runs exactly the code the server compiled and checked (ADR 0027 §2).</summary>
public sealed class ScriptSealTests
{
    private static readonly byte[] Assembly = [1, 2, 3, 4, 5, 6, 7, 8];

    [Fact]
    public void A_seal_verifies_for_the_same_content()
    {
        string seal = ScriptSeal.Compute("token", "ctx.Log(1);", Assembly, "read", false, false);

        ScriptSeal.Verify("token", "ctx.Log(1);", Assembly, "read", false, false, seal).Should().BeTrue();
        ScriptSeal.Verify("token", "ctx.Log(1);", Assembly, "read", false, false, seal.ToUpperInvariant()).Should().BeTrue("hexadecimal is case-insensitive");
    }

    [Theory]
    [InlineData("other-token", "ctx.Log(1);", "read", false, false)]
    [InlineData("token", "ctx.Log(2);", "read", false, false)]
    [InlineData("token", "ctx.Log(1);", "write", false, false)]
    [InlineData("token", "ctx.Log(1);", "read", true, false)]
    [InlineData("token", "ctx.Log(1);", "read", false, true)]
    public void Any_change_breaks_the_seal(string token, string code, string mode, bool files, bool programs)
    {
        string seal = ScriptSeal.Compute("token", "ctx.Log(1);", Assembly, "read", false, false);

        ScriptSeal.Verify(token, code, Assembly, mode, files, programs, seal).Should().BeFalse();
    }

    [Fact]
    public void A_different_assembly_breaks_the_seal()
    {
        string seal = ScriptSeal.Compute("token", "code", Assembly, "read", false, false);

        ScriptSeal.Verify("token", "code", [1, 2, 3, 4, 5, 6, 7, 9], "read", false, false, seal).Should().BeFalse();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("deadbeef")]
    [InlineData("zzzz")]
    public void A_missing_or_malformed_seal_never_verifies(string? seal)
    {
        ScriptSeal.Verify("token", "code", Assembly, "read", false, false, seal).Should().BeFalse();
    }

    [Fact]
    public void Without_a_token_nothing_verifies_and_nothing_is_sealed()
    {
        ScriptSeal.Verify(string.Empty, "code", Assembly, "read", false, false, "abc").Should().BeFalse();
        Action seal = () => ScriptSeal.Compute(string.Empty, "code", Assembly, "read", false, false);
        seal.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void The_input_is_sealed_with_the_code()
    {
        string seal = ScriptSeal.Compute("token", "code", Assembly, "read", false, false, "{\"a\":1}");

        ScriptSeal.Verify("token", "code", Assembly, "read", false, false, seal, "{\"a\":1}").Should().BeTrue();
        ScriptSeal.Verify("token", "code", Assembly, "read", false, false, seal, "{\"a\":2}").Should().BeFalse("other input");
        ScriptSeal.Verify("token", "code", Assembly, "read", false, false, seal, null).Should().BeFalse("input removed");
        ScriptSeal.Verify("token", "code", Assembly, "read", false, false, seal).Should().BeFalse("input removed");
    }

    [Fact]
    public void No_input_and_an_empty_text_are_not_the_same_seal()
    {
        string none = ScriptSeal.Compute("token", "code", Assembly, "read", false, false);
        string empty = ScriptSeal.Compute("token", "code", Assembly, "read", false, false, string.Empty);

        none.Should().NotBe(empty);
        ScriptSeal.Verify("token", "code", Assembly, "read", false, false, none, string.Empty).Should().BeFalse();
    }
}
