// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.IO;
using BIMproxy.Core.Rules;

namespace BIMproxy.Core.Tests.Rules;

public sealed class ProjectRulesParserTests
{
    [Fact]
    public void Valid_file_with_comments_is_read()
    {
        const string json = """
        {
          // conventions of the office
          "version": 1,
          "naming": [
            { "kind": "views", "viewType": "FloorPlan", "pattern": "^Niveau .+$", "example": "Niveau 01" },
            { "kind": "sheets", "target": "number", "pattern": "^A-\\d{3}$", "example": "A-101" },
          ],
          "requiredParameters": [ { "category": "OST_Doors", "parameters": ["ALL_MODEL_MARK"] } ],
          "guidance": "Prefer French names."
        }
        """;

        ProjectRulesParseResult result = ProjectRulesParser.Parse(json);

        result.IsValid.Should().BeTrue(string.Join("; ", result.Errors));
        result.Rules!.Naming.Should().HaveCount(2);
        result.Rules.Naming[0].Matches("Niveau 01").Should().BeTrue();
        result.Rules.Naming[0].Matches("B L01").Should().BeFalse();
        result.Rules.Naming[1].Target.Should().Be("number");
        result.Rules.RequiredParameters[0].Parameters.Should().Equal("ALL_MODEL_MARK");
        result.Rules.Guidance.Should().Be("Prefer French names.");
    }

    [Theory]
    [InlineData("not json", "Invalid JSON")]
    [InlineData("[]", "$: the file must contain a JSON object.")]
    [InlineData("{\"version\": 3}", "$.version")]
    [InlineData("{\"version\": 1, \"extra\": true}", "$.extra: unknown property.")]
    [InlineData("{\"version\": 1, \"naming\": [{\"kind\": \"walls\", \"pattern\": \"x\"}]}", "$.naming[0].kind")]
    [InlineData("{\"version\": 1, \"naming\": [{\"kind\": \"levels\", \"target\": \"number\", \"pattern\": \"x\"}]}", "$.naming[0].target")]
    [InlineData("{\"version\": 1, \"naming\": [{\"kind\": \"views\", \"pattern\": \"(\"}]}", "$.naming[0].pattern: invalid regular expression")]
    [InlineData("{\"version\": 1, \"requiredParameters\": [{\"category\": \"OST_Doors\", \"parameters\": []}]}", "$.requiredParameters[0]")]
    public void Invalid_files_return_errors_with_the_json_path(string json, string expected)
    {
        ProjectRulesParseResult result = ProjectRulesParser.Parse(json);

        result.IsValid.Should().BeFalse();
        result.Errors.Should().Contain(e => e.Contains(expected));
    }

    [Fact]
    public void Published_example_is_valid()
    {
        string path = Path.Combine(RepositoryRoot(), "docs", "reference", "schemas", "bimproxy.rules.example.json");

        ProjectRulesParseResult result = ProjectRulesParser.Parse(File.ReadAllText(path));

        result.IsValid.Should().BeTrue(string.Join("; ", result.Errors));
    }

    private static string RepositoryRoot()
    {
        DirectoryInfo? directory = new(System.AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "BIMproxy.slnx")))
        {
            directory = directory.Parent;
        }

        return directory!.FullName;
    }
}
