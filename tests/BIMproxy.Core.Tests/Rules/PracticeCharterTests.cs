// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Linq;
using BIMproxy.Core.Rules;

namespace BIMproxy.Core.Tests.Rules;

public sealed class PracticeCharterTests
{
    private static ProjectRules Rules(string json)
    {
        ProjectRulesParseResult result = ProjectRulesParser.Parse(json);
        result.IsValid.Should().BeTrue(string.Join("; ", result.Errors));
        return result.Rules!;
    }

    private const string Walls = """
    { "version": 2, "allowedTypes": [ { "category": "OST_Walls", "names": ["Generic - 200mm"], "pattern": "^PRJ - .+$" } ] }
    """;

    [Fact]
    public void Version_1_example_is_read_unchanged()
    {
        ProjectRulesParseResult result = ProjectRulesParser.Parse(RulesV1Example.Text);

        result.IsValid.Should().BeTrue(string.Join("; ", result.Errors));
        result.Rules!.Naming.Should().HaveCount(3);
        result.Rules.RequiredParameters.Should().ContainSingle();
        result.Rules.Guidance.Should().Be("Sheet names in French. Number doors per level.");
        result.Rules.AllowedTypes.Should().BeEmpty();
        result.Rules.AllowedViewTemplates.Should().BeNull();
        PracticeCharter.From(result.Rules).Should().BeNull();
    }

    [Fact]
    public void Version_2_reads_the_two_lists()
    {
        ProjectRules rules = Rules("""
        { "version": 2,
          "allowedTypes": [ { "category": "OST_Walls", "names": ["A", "b"], "pattern": "^PRJ.*$" }, { "category": "Doors", "names": ["D1"] } ],
          "allowedViewTemplates": { "pattern": "^TPL.*" } }
        """);

        rules.AllowedTypes.Should().HaveCount(2);
        rules.AllowedTypes[0].Allowed.Names.Should().Equal("A", "b");
        rules.AllowedTypes[0].Allowed.Pattern.Should().Be("^PRJ.*$");
        rules.AllowedViewTemplates!.Allows("TPL - plan").Should().BeTrue();
    }

    [Theory]
    [InlineData("{\"version\": 1, \"allowedTypes\": []}", "$.allowedTypes: needs \"version\": 2.")]
    [InlineData("{\"version\": 1, \"allowedViewTemplates\": {\"names\": [\"a\"]}}", "$.allowedViewTemplates: needs")]
    [InlineData("{\"version\": 3}", "$.version: must be 1 or 2.")]
    [InlineData("{\"version\": 2, \"allowedTypes\": {}}", "$.allowedTypes: must be an array.")]
    [InlineData("{\"version\": 2, \"allowedTypes\": [{\"names\": [\"a\"]}]}", "$.allowedTypes[0].category")]
    [InlineData("{\"version\": 2, \"allowedTypes\": [{\"category\": \"OST_Walls\"}]}", "$.allowedTypes[0]: needs 'names' or 'pattern'.")]
    [InlineData("{\"version\": 2, \"allowedTypes\": [{\"category\": \"OST_Walls\", \"names\": [\"\"]}]}", "$.allowedTypes[0].names")]
    [InlineData("{\"version\": 2, \"allowedTypes\": [{\"category\": \"OST_Walls\", \"names\": [1]}]}", "$.allowedTypes[0].names")]
    [InlineData("{\"version\": 2, \"allowedTypes\": [{\"category\": \"OST_Walls\", \"pattern\": \"(\"}]}", "$.allowedTypes[0].pattern: invalid regular expression")]
    [InlineData("{\"version\": 2, \"allowedTypes\": [{\"category\": \"OST_Walls\", \"names\": [\"a\"], \"x\": 1}]}", "$.allowedTypes[0].x: unknown property.")]
    [InlineData("{\"version\": 2, \"allowedViewTemplates\": []}", "$.allowedViewTemplates: must be an object.")]
    [InlineData("{\"version\": 2, \"allowedViewTemplates\": {\"pattern\": 5}}", "$.allowedViewTemplates.pattern")]
    public void Invalid_charters_give_a_precise_error(string json, string expected)
    {
        ProjectRulesParseResult result = ProjectRulesParser.Parse(json);

        result.IsValid.Should().BeFalse();
        result.Errors.Should().Contain(e => e.Contains(expected));
    }

    [Fact]
    public void Limits_are_enforced()
    {
        string entries = string.Join(",", Enumerable.Range(0, 51).Select(i => "{\"category\":\"C" + i + "\",\"names\":[\"a\"]}"));
        ProjectRulesParser.Parse("{\"version\":2,\"allowedTypes\":[" + entries + "]}").Errors.Should().Contain(e => e.Contains("at most 50 entries"));

        string names = string.Join(",", Enumerable.Range(0, 201).Select(i => "\"n" + i + "\""));
        ProjectRulesParser.Parse("{\"version\":2,\"allowedTypes\":[{\"category\":\"OST_Walls\",\"names\":[" + names + "]}]}").Errors.Should().Contain(e => e.Contains("at most 200"));

        string fifty = string.Join(",", Enumerable.Range(0, 50).Select(i => "{\"category\":\"C" + i + "\",\"names\":[\"a\"]}"));
        ProjectRulesParser.Parse("{\"version\":2,\"allowedTypes\":[" + fifty + "]}").IsValid.Should().BeTrue();
    }

    [Fact]
    public void Name_matching_ignores_case_and_the_pattern_matches_the_whole_name()
    {
        PracticeCharter charter = PracticeCharter.From(Rules(Walls))!;

        charter.IsTypeAllowed("OST_Walls", "Walls", "generic - 200MM").Should().BeTrue();
        charter.IsTypeAllowed("OST_Walls", "Walls", "PRJ - Brick").Should().BeTrue();
        charter.IsTypeAllowed("OST_Walls", "Walls", "My PRJ - Brick").Should().BeFalse("the pattern must match the whole name");
        charter.IsTypeAllowed("OST_Walls", "Walls", "Basic Wall").Should().BeFalse();
    }

    [Fact]
    public void A_category_with_no_entry_is_not_restricted_and_categories_match_by_id_or_name()
    {
        PracticeCharter charter = PracticeCharter.From(Rules(Walls))!;

        charter.IsTypeAllowed("OST_Doors", "Doors", "Anything").Should().BeTrue();
        charter.Restricts("OST_Doors", "Doors").Should().BeFalse();
        charter.Restricts("OST_Walls", "Walls").Should().BeTrue();
        PracticeCharter.From(Rules("{\"version\":2,\"allowedTypes\":[{\"category\":\"walls\",\"names\":[\"A\"]}]}"))!.IsTypeAllowed("OST_Walls", "Walls", "B").Should().BeFalse();
    }

    [Fact]
    public void A_slow_pattern_times_out_and_counts_as_not_allowed()
    {
        PracticeCharter charter = PracticeCharter.From(Rules("{\"version\":2,\"allowedTypes\":[{\"category\":\"OST_Walls\",\"pattern\":\"^(a+)+$\"}]}"))!;

        charter.IsTypeAllowed("OST_Walls", "Walls", new string('a', 40) + "!").Should().BeFalse();
    }

    [Fact]
    public void No_charter_means_no_restriction()
    {
        PracticeCharter.From(null).Should().BeNull();
        PracticeCharter.From(Rules("{\"version\":2}")).Should().BeNull();
    }
}
