// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using BIMproxy.Server.Docs;
using BIMproxy.Server.Tools;

namespace BIMproxy.Server.Tests;

/// <summary>Checks of docs/reference/data-by-tool.md (generated) and of the hand-written limits and practice guide pages.</summary>
public sealed class DataDocsTests
{
    private static readonly string[] Pages = ["fr/limits.md", "limits.md", "fr/practice-guide.md", "practice-guide.md"];

    [Fact]
    public void Every_tool_of_the_catalog_appears_exactly_once_in_the_data_page()
    {
        var catalog = new McpToolCatalog();
        string generated = DataDocsGenerator.Generate(catalog);

        foreach (BIMproxy.Contracts.Tools.ToolDescriptor descriptor in catalog.Descriptors)
        {
            string row = "| [`" + descriptor.Name + "`](tools/" + descriptor.Toolset + ".md#" + descriptor.Name + ") |";
            CountOf(generated, row).Should().Be(1, descriptor.Name + " must have exactly one row");
        }

        generated.Split('\n').Count(line => line.StartsWith("| [`", StringComparison.Ordinal)).Should().Be(catalog.Descriptors.Count);
    }

    [Fact]
    public void Relay_tools_say_that_they_relay_the_data_of_the_tool_they_run()
    {
        var catalog = new McpToolCatalog();
        string[] lines = DataDocsGenerator.Generate(catalog).Split((char)10);

        foreach (string name in DataDocsGenerator.RelayTools)
        {
            catalog.TryGet(name, out _).Should().BeTrue(name + " must exist in the catalog");
            string row = lines.Single(l => l.StartsWith("| [`" + name + "`](", StringComparison.Ordinal));
            row.Should().EndWith("| " + DataDocsGenerator.RelayText + " |");
            row.Should().NotContain("ids and numbers only");
        }
    }

    [Fact]
    public void Committed_data_page_matches_the_code()
    {
        string committed = File.ReadAllText(Path.Combine(FindRoot(), "docs", "reference", "data-by-tool.md")).Replace("\r\n", "\n", StringComparison.Ordinal);

        string generated = DataDocsGenerator.Generate(new McpToolCatalog());

        committed.Should().Be(generated, "run scripts/generate-docs.ps1 and commit docs/reference/data-by-tool.md");
    }

    [Fact]
    public void Rules_file_excerpts_in_the_guides_are_fragments_of_the_published_example()
    {
        string root = FindRoot();
        string example = StripWhitespace(File.ReadAllText(Path.Combine(root, "docs", "reference", "schemas", "bimproxy.rules.example.json")));

        foreach (string page in new[] { "fr/practice-guide.md", "practice-guide.md" })
        {
            string text = File.ReadAllText(Path.Combine(root, "docs", page));
            MatchCollection blocks = Regex.Matches(text, "```json\r?\n(.*?)```", RegexOptions.Singleline);
            blocks.Count.Should().BeGreaterThan(0, page + " shows at least one excerpt");
            foreach (Match block in blocks)
            {
                example.Should().Contain(StripWhitespace(block.Groups[1].Value), page + " must copy its excerpts from docs/reference/schemas/bimproxy.rules.example.json");
            }
        }
    }

    [Theory]
    [InlineData("fr/limits.md", "limits.md")]
    [InlineData("fr/practice-guide.md", "practice-guide.md")]
    public void A_french_page_and_its_english_twin_have_the_same_sections_and_items(string french, string english)
    {
        string root = FindRoot();

        List<int> frenchShape = Shape(File.ReadAllText(Path.Combine(root, "docs", french)));
        List<int> englishShape = Shape(File.ReadAllText(Path.Combine(root, "docs", english)));

        englishShape.Should().Equal(frenchShape, "each section of " + english + " has the same number of top-level items as in " + french);
    }

    [Fact]
    public void The_new_pages_carry_no_lot_markers_never_say_anonymous_and_keep_their_links()
    {
        string root = FindRoot();
        foreach (string page in Pages)
        {
            string text = File.ReadAllText(Path.Combine(root, "docs", page));
            Regex.IsMatch(text, @"<!-- P-\d+:").Should().BeFalse(page + " must not carry planning markers");
            Regex.IsMatch(Regex.Replace(text, "<!--.*?-->", string.Empty, RegexOptions.Singleline), "anonym", RegexOptions.IgnoreCase).Should().BeFalse(page + " must say what the filter does, not that data is anonymous");
        }

        foreach (string page in Pages.Concat(["reference/data-by-tool.md", "data-transparency.md"]))
        {
            string pagePath = Path.Combine(root, "docs", page);
            string directory = Path.GetDirectoryName(pagePath)!;
            string text = File.ReadAllText(pagePath);
            foreach (Match link in Regex.Matches(text, @"\]\(([^)#\s]+)(#[^)]*)?\)"))
            {
                string target = link.Groups[1].Value;
                if (target.StartsWith("http", StringComparison.Ordinal))
                {
                    continue;
                }

                string full = Path.GetFullPath(Path.Combine(directory, target));
                (File.Exists(full) || Directory.Exists(full)).Should().BeTrue(page + " links to " + target + ", which does not exist");
            }
        }
    }

    /// <summary>The number of top-level list items (bullets and numbered) in each H2 section, in order.</summary>
    private static List<int> Shape(string markdown)
    {
        var shape = new List<int>();
        foreach (string line in markdown.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            if (line.StartsWith("## ", StringComparison.Ordinal))
            {
                shape.Add(0);
            }
            else if (shape.Count > 0 && (line.StartsWith("- ", StringComparison.Ordinal) || Regex.IsMatch(line, @"^\d+\. ")))
            {
                shape[^1]++;
            }
        }

        return shape;
    }

    private static string StripWhitespace(string text) => Regex.Replace(text, @"\s+", string.Empty);

    private static int CountOf(string text, string value)
    {
        int count = 0;
        int index = 0;
        while ((index = text.IndexOf(value, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += value.Length;
        }

        return count;
    }

    private static string FindRoot()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "BIMproxy.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }
}
