// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Linq;
using BIMproxy.Contracts.Responses;
using BIMproxy.Core.Rules;
using BIMproxy.Core.Verification;

namespace BIMproxy.Core.Tests.Verification;

public sealed class CharterRuleTests
{
    private static PracticeCharter Charter(string json = "{\"version\":2,\"allowedTypes\":[{\"category\":\"OST_Walls\",\"names\":[\"Generic - 200mm\"],\"pattern\":\"^PRJ - .+$\"}]}") =>
        PracticeCharter.From(ProjectRulesParser.Parse(json).Rules)!;

    private static TypedElementFact Wall(long id, string type) => new(id, "OST_Walls", "Walls", type);

    private static WriteCheck? Check(PracticeCharter? charter, params TypedElementFact[] types) =>
        WriteVerifier.Evaluate(Fx.Facts(examined: types.Length) with { TouchedTypes = types, Charter = charter });

    [Fact]
    public void A_type_outside_the_charter_is_reported_with_the_element_ids_and_no_name()
    {
        WriteCheck? check = Check(Charter(), Wall(7, "Basic Wall"), Wall(3, "Basic Wall"));

        WriteCheckIssue issue = Fx.Issue(check, WriteCheckCodes.OffCharter)!;
        issue.Count.Should().Be(1);
        issue.Items.Should().ContainSingle().Which.Ids.Should().Equal(3, 7);
        issue.Fix.Should().Be("Use a type allowed by the practice charter (get_project_rules).");
        check!.Ok.Should().BeFalse();
        System.Text.Json.JsonSerializer.Serialize(check.Issues!.Select(i => i.Items)).Should().NotContain("Basic Wall");
    }

    [Fact]
    public void Allowed_by_name_or_by_pattern_gives_no_issue()
    {
        WriteCheck? check = Check(Charter(), Wall(1, "generic - 200MM"), Wall(2, "PRJ - Brick"));

        Fx.Issue(check, WriteCheckCodes.OffCharter).Should().BeNull();
        check!.Ok.Should().BeTrue();
    }

    [Fact]
    public void Two_off_charter_types_give_two_items()
    {
        WriteCheck? check = Check(Charter(), Wall(1, "A"), Wall(2, "B"), Wall(3, "A"));

        Fx.Issue(check, WriteCheckCodes.OffCharter)!.Count.Should().Be(2);
    }

    [Fact]
    public void A_category_with_no_entry_is_not_restricted()
    {
        Fx.Issue(Check(Charter(), new TypedElementFact(1, "OST_Doors", "Doors", "Whatever")), WriteCheckCodes.OffCharter).Should().BeNull();
    }

    [Fact]
    public void Without_a_charter_the_rule_does_nothing()
    {
        Fx.Issue(Check(null, Wall(1, "Basic Wall")), WriteCheckCodes.OffCharter).Should().BeNull();
        PracticeCharter.From(ProjectRulesParser.Parse("{\"version\":2}").Rules).Should().BeNull();
    }

    [Fact]
    public void Facts_without_types_give_the_same_report_as_before()
    {
        WriteVerifier.Evaluate(Fx.Facts(examined: 0)).Should().BeNull();
    }
}
