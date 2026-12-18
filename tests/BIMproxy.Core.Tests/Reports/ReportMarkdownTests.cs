// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using System.Linq;
using BIMproxy.Core.Reports;

namespace BIMproxy.Core.Tests.Reports;

public sealed class ReportMarkdownTests
{
    private static string Plain(ReportDocument document) => ReportDisplay.PlainText(document);

    [Fact]
    public void Headings_paragraphs_and_soft_line_breaks()
    {
        ReportDocument document = ReportMarkdown.Parse("# Title\n\nFirst line\nsecond line\n\n### Third ###\n#nospace");

        document.Blocks.Should().HaveCount(4);
        document.Blocks[0].Should().BeOfType<ReportHeading>().Which.Level.Should().Be(1);
        Plain(new ReportDocument([document.Blocks[1]])).Should().Be("First line second line");
        ((ReportHeading)document.Blocks[2]).Level.Should().Be(3);
        Plain(new ReportDocument([document.Blocks[2]])).Should().Be("Third");
        Plain(new ReportDocument([document.Blocks[3]])).Should().Be("#nospace", "a hash without a space is text");
    }

    [Fact]
    public void Bold_italic_and_code_are_runs_and_underscores_stay_text()
    {
        var paragraph = (ReportParagraph)ReportMarkdown.Parse("a **b** *c* `d*e` wall_1 PROJECT_1 ***f***").Blocks.Single();

        paragraph.Inlines.Should().Contain(r => r.Text == "b" && r.Bold && !r.Italic);
        paragraph.Inlines.Should().Contain(r => r.Text == "c" && r.Italic && !r.Bold);
        paragraph.Inlines.Should().Contain(r => r.Text == "d*e" && r.Code);
        paragraph.Inlines.Should().Contain(r => r.Text == "f" && r.Bold && r.Italic);
        string.Concat(paragraph.Inlines.Where(r => !r.Bold && !r.Italic && !r.Code).Select(r => r.Text)).Should().Contain("wall_1 PROJECT_1");
    }

    [Fact]
    public void An_unclosed_marker_and_a_spaced_star_are_plain_text()
    {
        Plain(ReportMarkdown.Parse("2 * 3 and **open")).Should().Be("2 * 3 and **open");
    }

    [Fact]
    public void Lists_nest_by_indentation_and_numbers_make_an_ordered_list()
    {
        ReportDocument document = ReportMarkdown.Parse("- one\n  - one a\n  - one b\n    - deep\n- two\n\n1. first\n2. second");

        var bullets = (ReportList)document.Blocks[0];
        bullets.Ordered.Should().BeFalse();
        bullets.Items.Should().HaveCount(2);
        bullets.Items[0].Children!.Items.Should().HaveCount(2);
        bullets.Items[0].Children!.Items[1].Children!.Items.Single().Inlines.Single().Text.Should().Be("deep");
        ((ReportList)document.Blocks[1]).Ordered.Should().BeTrue();
        ((ReportList)document.Blocks[1]).Items.Should().HaveCount(2);
    }

    [Fact]
    public void A_list_item_continues_on_the_next_line()
    {
        var list = (ReportList)ReportMarkdown.Parse("- long item\n  goes on\n- next").Blocks.Single();

        list.Items[0].Inlines.Single().Text.Should().Be("long item goes on");
    }

    [Fact]
    public void A_pipe_table_has_a_header_and_rows_of_the_same_width()
    {
        var table = (ReportTable)ReportMarkdown.Parse("| Item | Count |\n|---|:-:|\n| Walls | 4 |\n| Doors |\n| Rooms | 1 | extra |").Blocks.Single();

        table.Header.Should().HaveCount(2);
        table.Rows.Should().HaveCount(3);
        table.Rows.Should().OnlyContain(row => row.Count == 2);
        table.Rows[0][0].Single().Text.Should().Be("Walls");
        table.Rows[1][1].Should().BeEmpty();
    }

    [Fact]
    public void Pipes_without_a_separator_line_are_a_paragraph()
    {
        ReportMarkdown.Parse("a | b\nc | d").Blocks.Should().ContainSingle().Which.Should().BeOfType<ReportParagraph>();
    }

    [Fact]
    public void An_element_link_names_its_elements_once_each()
    {
        ReportDocument document = ReportMarkdown.Parse("See [the walls](element:10, 11,10) and **[door](element:12)**.\n\n- [room](element:13)\n\n| a |\n|---|\n| [x](element:14) |");

        ReportMarkdown.ElementIds(document).Should().Equal(10, 11, 12, 13, 14);
        var paragraph = (ReportParagraph)document.Blocks[0];
        paragraph.Inlines.Single(r => r.Text == "the walls").ElementIds.Should().Equal(10, 11);
        paragraph.Inlines.Single(r => r.Text == "door").Bold.Should().BeTrue();
    }

    [Theory]
    [InlineData("[x](element:)")]
    [InlineData("[x](element:abc)")]
    [InlineData("[x](element:0)")]
    [InlineData("[x](element:-5)")]
    [InlineData("[x](element:1,,2)")]
    [InlineData("[x](element:99999999999999999999)")]
    [InlineData("[](element:5)")]
    [InlineData("[x](element:5")]
    [InlineData("[x]element:5")]
    [InlineData("[x](https://example.com)")]
    [InlineData("![x](element:5)")]
    public void A_broken_link_is_shown_as_it_was_written_and_names_nothing(string text)
    {
        ReportDocument document = ReportMarkdown.Parse(text);

        ReportMarkdown.ElementIds(document).Should().BeEmpty();
        Plain(document).Should().Be(text);
    }

    [Fact]
    public void Html_and_urls_are_text_never_links()
    {
        ReportDocument document = ReportMarkdown.Parse("<script>alert(1)</script> <b>x</b> http://example.com [a](javascript:alert(1)) <img src=x>");

        Plain(document).Should().Be("<script>alert(1)</script> <b>x</b> http://example.com [a](javascript:alert(1)) <img src=x>");
        document.Blocks.Should().ContainSingle().Which.Should().BeOfType<ReportParagraph>()
            .Which.Inlines.Should().OnlyContain(r => r.ElementIds == null && !r.Code);
    }

    [Fact]
    public void A_backslash_escapes_a_marker()
    {
        Plain(ReportMarkdown.Parse(@"\*not italic\* and \[x\](element:5)")).Should().Be("*not italic* and [x](element:5)");
    }

    [Fact]
    public void Empty_input_gives_an_empty_document()
    {
        ReportMarkdown.Parse(null).Blocks.Should().BeEmpty();
        ReportMarkdown.Parse("  \n\n ").Blocks.Should().BeEmpty();
    }

    [Fact]
    public void Sixteen_kilobytes_of_hostile_text_parse_fast()
    {
        string hostile = string.Concat(Enumerable.Repeat("[**`*|- 1. # \\", 1200))[..16384];
        string wide = "- " + string.Concat(Enumerable.Repeat("[a](element:1) ", 1200))[..16000];
        string deep = string.Concat(Enumerable.Range(0, 400).Select(i => new string(' ', i % 60) + "- x\n"));

        var watch = Stopwatch.StartNew();
        _ = ReportMarkdown.Parse(hostile);
        _ = ReportMarkdown.Parse(wide);
        _ = ReportMarkdown.Parse(deep);

        watch.Elapsed.TotalSeconds.Should().BeLessThan(2);
    }
}
