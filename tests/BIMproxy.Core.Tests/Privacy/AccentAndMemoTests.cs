// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Linq;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools.Levels;
using BIMproxy.Core.Privacy;

namespace BIMproxy.Core.Tests.Privacy;

/// <summary>Accent folding of the privacy filter (the server must not run without it) and the per-response memo.</summary>
public sealed class AccentAndMemoTests
{
    [Fact]
    public void The_privacy_self_check_passes_when_the_platform_folds_accents()
    {
        PrivacySelfCheck.Run().Should().BeTrue();
    }

    [Theory]
    [InlineData("Contact: maitre GARNIER, ZURICH office")]
    [InlineData("Contact: Maître Garnier, Zürich office")]
    [InlineData("Contact: MAÎTRE GARNIER, ZÜRICH office")]
    public void Accented_sensitive_values_are_replaced_whatever_the_accents_and_case(string text)
    {
        var aliases = new AliasTable();
        _ = aliases.GetOrAdd("Maître Garnier", Aliases.Person);
        _ = aliases.GetOrAdd("Zürich", Aliases.Location);
        var egress = new EgressFilter(PrivacyLevel.Protected, aliases);

        string filtered = egress.FilterTechnicalText(text);

        filtered.Should().NotContainEquivalentOf("garnier").And.NotContainEquivalentOf("zurich").And.NotContainEquivalentOf("zürich");
        filtered.Should().Contain("PERSON_").And.Contain("LOCATION_");
    }

    [Fact]
    public void A_repeated_text_in_one_response_is_rendered_identically_and_other_responses_are_unaffected()
    {
        var aliases = new AliasTable();
        _ = aliases.GetOrAdd("Jean Dupont", Aliases.Person);
        var egress = new EgressFilter(PrivacyLevel.Protected, aliases);

        string json = Render(egress, Enumerable.Repeat("Level of Jean Dupont", 50).ToArray());

        json.Should().NotContain("Dupont");
        json.Split("Level of PERSON_1").Length.Should().Be(51, "every occurrence is rendered the same way");

        // The memo lives with one response: a value learnt later is replaced in the next one.
        _ = aliases.GetOrAdd("Anna Muller", Aliases.Person);
        Render(egress, ["Level of Anna Muller"]).Should().NotContain("Muller").And.Contain("PERSON_2");
    }

    private static string Render(EgressFilter egress, string[] names)
    {
        var levels = names.Select((name, i) => new LevelInfo(new ElementRef(i + 1, "u" + i), new ModelText(name, false, DataClass.Technical), 0, true)).ToList();
        var response = new ToolResponse<Page<LevelInfo>>(new Page<LevelInfo>(levels, levels.Count, null), null, null, UnitsInfo.MetresProject, ListLevelsTool.Descriptor.UntrustedFields, []);
        return egress.Success(response, ContractsJsonContext.Default.ToolResponsePageLevelInfo).Content[0].Text!;
    }
}
