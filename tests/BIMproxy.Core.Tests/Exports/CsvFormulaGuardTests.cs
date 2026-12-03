// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using BIMproxy.Core.Exports;

namespace BIMproxy.Core.Tests.Exports;

public sealed class CsvFormulaGuardTests
{
    [Theory]
    [InlineData("'=SUM(A1)", "=SUM(A1)")]
    [InlineData("'+1", "+1")]
    [InlineData("'-x", "-x")]
    [InlineData("'@home", "@home")]
    [InlineData("'\tx", "\tx")]
    [InlineData("'\rx", "\rx")]
    [InlineData("''=x", "'=x")]
    [InlineData("'abc", "'abc")]
    [InlineData("plain", "plain")]
    [InlineData("=x", "=x")]
    [InlineData("'", "'")]
    [InlineData("", "")]
    public void The_guard_apostrophe_is_removed_only_before_a_formula_character(string cell, string expected)
    {
        CsvWriter.RemoveFormulaGuard(cell).Should().Be(expected);
    }

    [Theory]
    [InlineData("=1+1")]
    [InlineData("+33 1")]
    [InlineData("-5")]
    [InlineData("@x")]
    [InlineData("\tx")]
    [InlineData("\rx")]
    [InlineData("'=x")]
    [InlineData("''+y")]
    [InlineData("'@")]
    [InlineData("'plain")]
    [InlineData("plain")]
    [InlineData("")]
    public void A_text_survives_the_guard_and_its_removal_exactly(string value)
    {
        CsvWriter.RemoveFormulaGuard(CsvWriter.AddFormulaGuard(value)).Should().Be(value);
    }

    [Fact]
    public void The_csv_writer_guards_a_text_that_starts_with_an_apostrophe_and_a_formula_character()
    {
        new CsvWriter().Escape("'=x", neutralizeFormulas: true).Should().Be("''=x");
        new CsvWriter().Escape("'abc", neutralizeFormulas: true).Should().Be("'abc");
    }
}
