// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using BIMproxy.Core.Exports;

namespace BIMproxy.Core.Tests.Exports;

/// <summary>The guard applied to a CSV that Revit wrote (schedule export), where the cells are not ours to quote.</summary>
public sealed class ForeignCsvGuardTests
{
    [Fact]
    public void A_cell_that_a_spreadsheet_runs_as_a_formula_gets_an_apostrophe()
    {
        string csv = "Mark,Comments\r\n\"=HYPERLINK(\"\"http://x\"\")\",@SUM(A1)\r\nA-1,ok\r\n";

        string guarded = CsvFormulaGuard.Neutralize(csv, ',');

        guarded.Should().Be("Mark,Comments\r\n\"'=HYPERLINK(\"\"http://x\"\")\",'@SUM(A1)\r\nA-1,ok\r\n");
    }

    [Fact]
    public void A_quoted_cell_is_guarded_inside_its_quotes()
    {
        string guarded = CsvFormulaGuard.Neutralize("\"=cmd|' /c calc'!A0\",b\n", ',');

        guarded.Should().Be("\"'=cmd|' /c calc'!A0\",b\n");
    }

    [Theory]
    [InlineData("-12.5")]
    [InlineData("+3")]
    [InlineData("-4 m")]
    [InlineData("12")]
    [InlineData("1,5")]
    [InlineData("plain text")]
    [InlineData("")]
    public void Numbers_and_plain_text_are_left_alone(string cell)
    {
        string csv = "a\t" + cell + "\tb\r\n";

        CsvFormulaGuard.Neutralize(csv, '\t').Should().Be(csv);
    }

    [Theory]
    [InlineData("-1+cmd|x")]
    [InlineData("+cmd")]
    [InlineData("-x")]
    [InlineData("=1+1")]
    [InlineData("@x")]
    public void A_signed_cell_that_is_not_a_plain_number_is_guarded(string cell)
    {
        CsvFormulaGuard.Neutralize("a," + cell + "\n", ',').Should().Be("a,'" + cell + "\n");
    }

    [Fact]
    public void Line_breaks_inside_quotes_and_between_rows_are_kept()
    {
        string csv = "a,\"line1\r\n=line2\"\r\nb,c";

        string guarded = CsvFormulaGuard.Neutralize(csv, ',');

        guarded.Should().Be(csv, "the cell starts with line1: the formula character is inside the text, not at its start");
    }

    [Fact]
    public void Empty_text_and_a_lone_delimiter_do_not_loop()
    {
        CsvFormulaGuard.Neutralize(string.Empty, ',').Should().BeEmpty();
        CsvFormulaGuard.Neutralize(",", ',').Should().Be(",");
        CsvFormulaGuard.Neutralize("\r\n", ',').Should().Be("\r\n");
    }
}
