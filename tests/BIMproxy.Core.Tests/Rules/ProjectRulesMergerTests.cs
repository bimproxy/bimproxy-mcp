// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Linq;
using BIMproxy.Core.Rules;

namespace BIMproxy.Core.Tests.Rules;

public sealed class ProjectRulesMergerTests
{
    private const string Firm = """
    { "version": 2,
      "naming": [ { "kind": "levels", "pattern": "^L\\d+$" } ],
      "requiredParameters": [ { "category": "OST_Doors", "parameters": ["Mark"] } ],
      "allowedTypes": [ { "category": "OST_Walls", "names": ["Firm wall"] }, { "category": "OST_Doors", "names": ["Firm door"] } ],
      "allowedViewTemplates": { "names": ["Firm template"] },
      "guidance": "Firm guidance." }
    """;

    private const string Project = """
    { "version": 2,
      "naming": [ { "kind": "sheets", "target": "number", "pattern": "^A-\\d{3}$" } ],
      "allowedTypes": [ { "category": "OST_Walls", "names": ["Project wall"] } ],
      "guidance": "Project guidance." }
    """;

    private static ProjectRules Parse(string json) => ProjectRulesParser.Parse(json).Rules!;

    [Fact]
    public void Nothing_to_merge_gives_null()
    {
        ProjectRulesMerger.Merge(null, null).Should().BeNull();
    }

    [Fact]
    public void Project_only_reports_the_project_as_source()
    {
        MergedProjectRules merged = ProjectRulesMerger.Merge(null, Parse(Project))!;

        merged.NamingSource.Should().Be("project");
        merged.RequiredParametersSource.Should().BeNull();
        merged.AllowedTypesSource.Should().Be("project");
        merged.AllowedViewTemplatesSource.Should().BeNull();
        merged.Rules.Guidance.Should().Be("Project guidance.");
    }

    [Fact]
    public void Firm_only_reports_the_firm_as_source()
    {
        MergedProjectRules merged = ProjectRulesMerger.Merge(Parse(Firm), null)!;

        merged.NamingSource.Should().Be("firm");
        merged.AllowedTypesSource.Should().Be("firm");
        merged.AllowedViewTemplatesSource.Should().Be("firm");
    }

    [Fact]
    public void Naming_and_required_parameters_are_concatenated_firm_first_and_guidance_too()
    {
        MergedProjectRules merged = ProjectRulesMerger.Merge(Parse(Firm), Parse(Project))!;

        merged.Rules.Naming.Select(n => n.Kind).Should().Equal("levels", "sheets");
        merged.NamingSource.Should().Be("both");
        merged.Rules.RequiredParameters.Should().ContainSingle();
        merged.RequiredParametersSource.Should().Be("firm");
        merged.Rules.Guidance.Should().Be("Firm guidance.\n\nProject guidance.");
    }

    [Fact]
    public void For_a_category_in_both_the_project_list_replaces_the_firm_list()
    {
        MergedProjectRules merged = ProjectRulesMerger.Merge(Parse(Firm), Parse(Project))!;

        merged.Rules.AllowedTypes.Should().HaveCount(2);
        PracticeCharter charter = PracticeCharter.From(merged.Rules)!;
        charter.IsTypeAllowed("OST_Walls", "Walls", "Project wall").Should().BeTrue();
        charter.IsTypeAllowed("OST_Walls", "Walls", "Firm wall").Should().BeFalse();
        charter.IsTypeAllowed("OST_Doors", "Doors", "Firm door").Should().BeTrue();
        merged.AllowedTypesSource.Should().Be("both");
    }

    [Fact]
    public void A_project_that_replaces_every_firm_category_is_the_only_source()
    {
        MergedProjectRules merged = ProjectRulesMerger.Merge(
            Parse("{\"version\":2,\"allowedTypes\":[{\"category\":\"OST_Walls\",\"names\":[\"F\"]}]}"),
            Parse("{\"version\":2,\"allowedTypes\":[{\"category\":\"ost_walls\",\"names\":[\"P\"]}]}"))!;

        merged.Rules.AllowedTypes.Should().ContainSingle();
        merged.AllowedTypesSource.Should().Be("project");
    }

    [Fact]
    public void The_project_view_templates_replace_the_firm_ones()
    {
        MergedProjectRules both = ProjectRulesMerger.Merge(Parse(Firm), Parse("{\"version\":2,\"allowedViewTemplates\":{\"names\":[\"P\"]}}"))!;
        both.Rules.AllowedViewTemplates!.Allows("P").Should().BeTrue();
        both.Rules.AllowedViewTemplates!.Allows("Firm template").Should().BeFalse();
        both.AllowedViewTemplatesSource.Should().Be("project");

        ProjectRulesMerger.Merge(Parse(Firm), Parse(Project))!.Rules.AllowedViewTemplates!.Allows("Firm template").Should().BeTrue();
    }

    [Fact]
    public void The_default_locator_finds_no_firm_file()
    {
        new NoFirmRulesLocator().FindFirmRulesFile().Should().BeNull();
    }
}
