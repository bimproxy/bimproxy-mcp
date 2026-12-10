// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using System.Linq;
using BIMproxy.Revit.Dev;

namespace BIMproxy.Core.Tests.Privacy;

/// <summary>The pure rules of the leak inventory: no Revit.</summary>
public sealed class CanaryInventoryRulesTests
{
    private static readonly Dictionary<string, string> Declared = new()
    {
        ["data.items[].name"] = "Technical",
        ["data.items[].comment"] = "FreeText",
        ["data.items[].title"] = "Location",
    };

    private static CanaryFinding Finding(InventoryLevel level, CanaryKind kind, string path = "data.items[2].name") =>
        new(level, "tool", path, "ZQ00001QZ", kind);

    [Theory]
    [InlineData(CanaryKind.ProjectIdentity)]
    [InlineData(CanaryKind.Person)]
    [InlineData(CanaryKind.Address)]
    [InlineData(CanaryKind.FilePath)]
    [InlineData(CanaryKind.FreeText)]
    [InlineData(CanaryKind.Name)]
    public void Open_expects_everything(CanaryKind kind) =>
        CanaryInventoryRules.Classify(Finding(InventoryLevel.Open, kind), Declared).Verdict.Should().Be(FindingVerdict.Expected);

    [Theory]
    [InlineData(InventoryLevel.Protected, CanaryKind.ProjectIdentity)]
    [InlineData(InventoryLevel.Protected, CanaryKind.Person)]
    [InlineData(InventoryLevel.Protected, CanaryKind.Address)]
    [InlineData(InventoryLevel.Protected, CanaryKind.FilePath)]
    [InlineData(InventoryLevel.Strict, CanaryKind.ProjectIdentity)]
    [InlineData(InventoryLevel.Strict, CanaryKind.Person)]
    [InlineData(InventoryLevel.Strict, CanaryKind.Address)]
    [InlineData(InventoryLevel.Strict, CanaryKind.FilePath)]
    public void Identity_person_address_and_path_in_clear_are_a_leak_even_in_a_declared_field(InventoryLevel level, CanaryKind kind) =>
        CanaryInventoryRules.Classify(Finding(level, kind), Declared).Verdict.Should().Be(FindingVerdict.Leak);

    [Fact]
    public void Free_text_in_a_declared_field_is_allowed_at_protected_and_a_leak_at_strict()
    {
        CanaryFinding protectedFinding = Finding(InventoryLevel.Protected, CanaryKind.FreeText, "data.items[0].comment");
        CanaryInventoryRules.Classify(protectedFinding, Declared).Verdict.Should().Be(FindingVerdict.Allowed);
        CanaryInventoryRules.Classify(protectedFinding with { Level = InventoryLevel.Strict }, Declared).Verdict.Should().Be(FindingVerdict.Leak);
    }

    [Fact]
    public void A_name_in_a_field_declared_free_text_is_a_leak_at_strict()
    {
        CanaryFinding finding = Finding(InventoryLevel.Strict, CanaryKind.Name, "data.items[0].comment");
        CanaryInventoryRules.Classify(finding, Declared).Verdict.Should().Be(FindingVerdict.Leak);
    }

    [Theory]
    [InlineData("OST_Levels", CanaryKind.Name, FindingVerdict.Allowed)]
    [InlineData("OST_Views", CanaryKind.FreeText, FindingVerdict.Allowed)]
    [InlineData("OST_Rooms", CanaryKind.Name, FindingVerdict.Leak)]
    [InlineData("OST_Rooms", CanaryKind.FreeText, FindingVerdict.Leak)]
    [InlineData("OST_Areas", CanaryKind.Name, FindingVerdict.Leak)]
    [InlineData("OST_MEPSpaces", CanaryKind.Name, FindingVerdict.Leak)]
    [InlineData("none", CanaryKind.Name, FindingVerdict.Allowed)]
    [InlineData(null, CanaryKind.Name, FindingVerdict.Leak)]
    public void An_element_name_takes_the_class_of_its_element_at_strict(string? builtInCategory, CanaryKind kind, FindingVerdict expected)
    {
        var declared = new Dictionary<string, string> { ["data.elements[].name"] = "FreeText" };
        var finding = new CanaryFinding(InventoryLevel.Strict, "get_element", "data.elements[3].name", "ZQ00001QZ", kind);
        CanaryInventoryRules.ApplyElementNameClass(CanaryInventoryRules.Classify(finding, declared), builtInCategory).Verdict.Should().Be(expected);
    }

    [Fact]
    public void The_element_name_rule_leaves_other_paths_and_kinds_alone()
    {
        var declared = new Dictionary<string, string> { ["data.items[].comment"] = "FreeText", ["data.elements[].name"] = "FreeText" };
        ClassifiedFinding otherPath = CanaryInventoryRules.Classify(new CanaryFinding(InventoryLevel.Strict, "get_element", "data.items[0].comment", "ZQ00001QZ", CanaryKind.Name), declared);
        CanaryInventoryRules.ApplyElementNameClass(otherPath, "OST_Levels").Verdict.Should().Be(FindingVerdict.Leak);
        ClassifiedFinding person = CanaryInventoryRules.Classify(new CanaryFinding(InventoryLevel.Strict, "get_element", "data.elements[0].name", "ZQ00001QZ", CanaryKind.Person), declared);
        CanaryInventoryRules.ApplyElementNameClass(person, "OST_Levels").Verdict.Should().Be(FindingVerdict.Leak);
    }

    [Fact]
    public void A_name_in_a_declared_field_is_allowed_at_both_levels()
    {
        foreach (InventoryLevel level in new[] { InventoryLevel.Protected, InventoryLevel.Strict })
        {
            ClassifiedFinding result = CanaryInventoryRules.Classify(Finding(level, CanaryKind.Name), Declared);
            result.Verdict.Should().Be(FindingVerdict.Allowed);
            result.DeclaredClass.Should().Be("Technical");
        }
    }

    [Fact]
    public void A_path_that_is_not_declared_is_unclassified()
    {
        ClassifiedFinding result = CanaryInventoryRules.Classify(Finding(InventoryLevel.Protected, CanaryKind.Name, "data.items[0].other"), Declared);
        result.Verdict.Should().Be(FindingVerdict.Unclassified);
        result.DeclaredClass.Should().BeNull();
    }

    [Fact]
    public void A_value_inside_a_declared_object_takes_its_class()
    {
        var declared = new Dictionary<string, string> { ["data.values"] = "Technical" };
        CanaryInventoryRules.Classify(Finding(InventoryLevel.Protected, CanaryKind.Name, "data.values.a[1]"), declared).Verdict.Should().Be(FindingVerdict.Allowed);
    }

    [Fact]
    public void Indices_are_normalized()
    {
        CanaryInventoryRules.NormalizePath("data.items[12].children[3].name").Should().Be("data.items[].children[].name");
        CanaryInventoryRules.NormalizePath("data.name").Should().Be("data.name");
        CanaryInventoryRules.NormalizePath("data.levels.5877.name").Should().Be("data.levels.*.name");
        CanaryInventoryRules.NormalizePath("data.types.372.items[2].name").Should().Be("data.types.*.items[].name");
    }

    [Fact]
    public void Tokens_are_unique_nine_character_words()
    {
        var tokens = Enumerable.Range(0, 5000).Select(CanaryInventoryRules.Token).ToList();
        tokens.Distinct().Should().HaveCount(5000);
        tokens.Should().OnlyContain(t => t.Length == 9 && t.StartsWith("ZQ", System.StringComparison.Ordinal) && t.EndsWith("QZ", System.StringComparison.Ordinal));
    }

    [Fact]
    public void Find_decodes_escapes_keys_and_nested_values_and_ignores_unknown_tokens()
    {
        string a = CanaryInventoryRules.Token(1);
        string b = CanaryInventoryRules.Token(2);
        string c = CanaryInventoryRules.Token(3);
        var kinds = new Dictionary<string, CanaryKind> { [a] = CanaryKind.Name, [b] = CanaryKind.FreeText, [c] = CanaryKind.Person };

        // The first canary is split by a JSON escape (unicode escape of its first letter), the second is a dictionary key.
        string json = "{\"data\":{\"items\":[{\"name\":\"x \\u005a" + a[1..] + " y\"},{\"map\":{\"" + b + "\":1}}],\"unknown\":\"ZQ99999QZ\"}}";
        IReadOnlyList<CanaryFinding> findings = CanaryInventoryRules.Find(InventoryLevel.Protected, "t", json, kinds);

        findings.Should().HaveCount(2);
        findings.Should().Contain(f => f.Canary == a && f.Path == "data.items[0].name" && f.Kind == CanaryKind.Name);
        findings.Should().Contain(f => f.Canary == b && f.Path == "data.items[1].map.<key>" && f.Kind == CanaryKind.FreeText);
        findings.Should().NotContain(f => f.Canary == c);
    }

    [Fact]
    public void Find_is_case_insensitive_and_scans_text_that_is_not_json()
    {
        string a = CanaryInventoryRules.Token(7);
        var kinds = new Dictionary<string, CanaryKind> { [a] = CanaryKind.Name };
        CanaryInventoryRules.Find(InventoryLevel.Open, "t", "{\"v\":\"" + a.ToLowerInvariant() + "\"}", kinds).Should().ContainSingle();
        CanaryInventoryRules.Find(InventoryLevel.Open, "t", "not json " + a, kinds).Should().ContainSingle().Which.Path.Should().Be("$raw");
    }

    [Fact]
    public void The_open_control_needs_eighty_percent_and_lists_the_sources_never_seen()
    {
        PlantedCanary[] planted = [.. Enumerable.Range(0, 10).Select(i => new PlantedCanary(CanaryInventoryRules.Token(i), i, "src" + i, CanaryKind.Name))];

        IReadOnlyList<PlantedCanary> missing = CanaryInventoryRules.NeverSeen(planted, planted.Take(8).Select(p => p.Token.ToLowerInvariant()), out double share);
        share.Should().Be(0.8);
        CanaryInventoryRules.MinimumOpenCoverage.Should().Be(0.65, "the floor is a ratchet: it only goes up");
        CanaryInventoryRules.InstrumentSeesEnough(share).Should().BeTrue();
        missing.Select(m => m.Source).Should().Equal("src8", "src9");

        _ = CanaryInventoryRules.NeverSeen(planted, planted.Take(6).Select(p => p.Token), out double low);
        CanaryInventoryRules.InstrumentSeesEnough(low).Should().BeFalse();
        _ = CanaryInventoryRules.NeverSeen([], [], out double none);
        CanaryInventoryRules.InstrumentSeesEnough(none).Should().BeFalse();
    }

    [Fact]
    public void The_table_shows_clear_alias_and_masked_per_level_and_compares_with_the_committed_one()
    {
        var declaredByTool = new Dictionary<string, IReadOnlyDictionary<string, string>> { ["tool"] = Declared };
        CanaryFinding[] findings =
        [
            new(InventoryLevel.Open, "tool", "data.items[0].name", "A", CanaryKind.Name),
            new(InventoryLevel.Protected, "tool", "data.items[0].name", "A", CanaryKind.Name),
            new(InventoryLevel.Strict, "tool", "data.items[0].name", "A", CanaryKind.Name),
            new(InventoryLevel.Open, "tool", "data.items[0].comment", "B", CanaryKind.FreeText),
            new(InventoryLevel.Protected, "tool", "data.items[0].comment", "B", CanaryKind.FreeText),
            new(InventoryLevel.Open, "tool", "data.items[1].title", "C", CanaryKind.Person),
        ];

        IReadOnlyList<string> table = CanaryInventoryRules.RenderTable(findings, declaredByTool);
        table.Should().Contain("| `tool` | `data.items[].name` | Technical | in clear | in clear |");
        table.Should().Contain("| `tool` | `data.items[].comment` | FreeText | in clear | masked |");
        table.Should().Contain("| `tool` | `data.items[].title` | Location | alias | alias |");

        CanaryInventoryRules.CompareTables(table, table).Should().BeNull();
        CanaryInventoryRules.CompareTables(table, [.. table, "| `x` | `y` | z | a | b |"]).Should().Contain("not committed");
        CanaryInventoryRules.CompareTables(table, [.. table.Skip(1)]).Should().Contain("not measured");
    }

    [Fact]
    public void A_section_between_markers_is_extracted_and_replaced()
    {
        const string begin = "<!-- begin -->";
        const string end = "<!-- end -->";
        string document = "before\n" + begin + "\n\n| a | b |\n|---|---|\n\n" + end + "\nafter\n";

        CanaryInventoryRules.ExtractSection(document, begin, end).Should().Equal("| a | b |", "|---|---|");
        string updated = CanaryInventoryRules.ReplaceSection(document, begin, end, ["| c | d |"]);
        CanaryInventoryRules.ExtractSection(updated, begin, end).Should().Equal("| c | d |");
        updated.Should().StartWith("before\n").And.EndWith("after\n");
        CanaryInventoryRules.ExtractSection("no markers", begin, end).Should().BeNull();
    }
}

public sealed class PlantableParametersTests
{
    [Theory]
    [InlineData(true, false, null, true)]
    [InlineData(true, false, "ALL_MODEL_MARK", true)]
    [InlineData(true, false, "ALL_MODEL_DESCRIPTION", true)]
    [InlineData(false, false, null, false)]
    [InlineData(true, true, null, false)]
    [InlineData(true, false, "VIEW_SCALE_PARAM", false)]
    [InlineData(true, false, "PLAN_VIEW_SCALE_OVERRIDE", false)]
    [InlineData(true, false, "ELEM_FORMULA", false)]
    [InlineData(true, false, "FAMILY_UNIT_SYSTEM", false)]
    [InlineData(true, false, "view_scale_param", false)]
    public void Only_text_parameters_that_take_free_text_are_plantable(bool isString, bool readOnly, string? builtIn, bool expected)
    {
        bool plantable = PlantableParameters.IsPlantable(isString, readOnly, builtIn, out string? reason);

        plantable.Should().Be(expected);
        (reason is null).Should().Be(expected);
    }

    [Fact]
    public void A_shared_or_project_parameter_has_no_built_in_name_and_stays_plantable()
    {
        PlantableParameters.IsPlantable(true, false, null, out _).Should().BeTrue();
        PlantableParameters.IsPlantable(true, false, string.Empty, out _).Should().BeTrue();
    }
}
