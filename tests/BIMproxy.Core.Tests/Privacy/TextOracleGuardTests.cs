// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Privacy;
using BIMproxy.Core.Query;

namespace BIMproxy.Core.Tests.Privacy;

/// <summary>The shared rule against text oracles (ADR 0016): part or order comparisons on hidden text.</summary>
public sealed class TextOracleGuardTests
{
    private const string Secret = "Canary Tower";

    private static EgressFilter Egress(PrivacyLevel level)
    {
        var table = new AliasTable();
        _ = table.GetOrAdd(Secret, Aliases.Project);
        return new EgressFilter(level, table);
    }

    [Theory]
    [InlineData("eq", TextComparison.Equality)]
    [InlineData("ne", TextComparison.Equality)]
    [InlineData("equals", TextComparison.Equality)]
    [InlineData("not_equal", TextComparison.Equality)]
    [InlineData("hasValue", TextComparison.Equality)]
    [InlineData("contains", TextComparison.Substring)]
    [InlineData("notContains", TextComparison.Substring)]
    [InlineData("not_contains", TextComparison.Substring)]
    [InlineData("startsWith", TextComparison.Substring)]
    [InlineData("beginsWith", TextComparison.Substring)]
    [InlineData("begins_with", TextComparison.Substring)]
    [InlineData("NotBeginsWith", TextComparison.Substring)]
    [InlineData("endsWith", TextComparison.Substring)]
    [InlineData("NotEndsWith", TextComparison.Substring)]
    [InlineData("lt", TextComparison.Ordering)]
    [InlineData("le", TextComparison.Ordering)]
    [InlineData("gt", TextComparison.Ordering)]
    [InlineData("ge", TextComparison.Ordering)]
    [InlineData("lessThan", TextComparison.Ordering)]
    [InlineData("less_or_equal", TextComparison.Ordering)]
    [InlineData("greaterOrEqual", TextComparison.Ordering)]
    [InlineData("GreaterThanOrEqual", TextComparison.Ordering)]
    [InlineData("less", TextComparison.Ordering)]
    [InlineData("greater", TextComparison.Ordering)]
    public void Operators_are_classified(string op, TextComparison expected) =>
        TextOracleGuard.Classify(op).Should().Be(expected);

    [Theory]
    [InlineData(QueryOperator.Eq, TextComparison.Equality)]
    [InlineData(QueryOperator.Ne, TextComparison.Equality)]
    [InlineData(QueryOperator.In, TextComparison.Equality)]
    [InlineData(QueryOperator.HasValue, TextComparison.Equality)]
    [InlineData(QueryOperator.Contains, TextComparison.Substring)]
    [InlineData(QueryOperator.StartsWith, TextComparison.Substring)]
    [InlineData(QueryOperator.Lt, TextComparison.Ordering)]
    [InlineData(QueryOperator.Le, TextComparison.Ordering)]
    [InlineData(QueryOperator.Gt, TextComparison.Ordering)]
    [InlineData(QueryOperator.Ge, TextComparison.Ordering)]
    public void Query_operators_are_classified(QueryOperator op, TextComparison expected) =>
        TextOracleGuard.Classify(op).Should().Be(expected);

    [Theory]
    [InlineData(TextComparison.Equality, PrivacyLevel.Strict, true, false)]
    [InlineData(TextComparison.Equality, PrivacyLevel.Protected, true, false)]
    [InlineData(TextComparison.Equality, PrivacyLevel.Open, true, false)]
    [InlineData(TextComparison.Substring, PrivacyLevel.Strict, false, true)]
    [InlineData(TextComparison.Substring, PrivacyLevel.Strict, true, true)]
    [InlineData(TextComparison.Substring, PrivacyLevel.Protected, false, false)]
    [InlineData(TextComparison.Substring, PrivacyLevel.Protected, true, true)]
    [InlineData(TextComparison.Substring, PrivacyLevel.Open, true, false)]
    [InlineData(TextComparison.Ordering, PrivacyLevel.Strict, false, true)]
    [InlineData(TextComparison.Ordering, PrivacyLevel.Strict, true, true)]
    [InlineData(TextComparison.Ordering, PrivacyLevel.Protected, false, false)]
    [InlineData(TextComparison.Ordering, PrivacyLevel.Protected, true, true)]
    [InlineData(TextComparison.Ordering, PrivacyLevel.Open, true, false)]
    public void The_rule_depends_on_level_comparison_and_aliasing(TextComparison comparison, PrivacyLevel level, bool aliased, bool refused)
    {
        TextOracleGuard.Refuses(comparison, level, aliased).Should().Be(refused);

        Action act = () => TextOracleGuard.Ensure(comparison, level, aliased);
        if (refused)
        {
            BimproxyException ex = act.Should().Throw<BimproxyException>().Which;
            ex.Code.Should().Be(ErrorCodes.InvalidArguments);
            ex.Hint.Should().NotBeNullOrEmpty();
        }
        else
        {
            act.Should().NotThrow();
        }
    }

    [Theory]
    [InlineData(DataClass.ProjectIdentity, true)]
    [InlineData(DataClass.Person, true)]
    [InlineData(DataClass.Location, true)]
    [InlineData(DataClass.FilePath, true)]
    [InlineData(DataClass.FreeText, false)]
    [InlineData(DataClass.Technical, false)]
    public void Aliased_classes_are_the_directly_aliased_ones(DataClass dataClass, bool aliased) =>
        TextOracleGuard.IsAliasedClass(dataClass).Should().Be(aliased);

    [Fact]
    public void Known_values_are_found_in_texts_except_in_open()
    {
        TextOracleGuard.ContainsKnownValue(Egress(PrivacyLevel.Protected), "Lobby of the canary tower").Should().BeTrue();
        TextOracleGuard.ContainsKnownValue(Egress(PrivacyLevel.Strict), "Lobby of the Canary Tower").Should().BeTrue();
        TextOracleGuard.ContainsKnownValue(Egress(PrivacyLevel.Protected), "Lobby").Should().BeFalse();
        TextOracleGuard.ContainsKnownValue(Egress(PrivacyLevel.Protected), null).Should().BeFalse();
        TextOracleGuard.ContainsKnownValue(Egress(PrivacyLevel.Open), "Lobby of the Canary Tower").Should().BeFalse();
    }

    [Fact]
    public void The_refusal_never_names_a_value()
    {
        BimproxyException ex = TextOracleGuard.Refusal();

        ex.Message.Should().NotContain(Secret);
        ex.Hint.Should().NotContain(Secret);
    }

    // Rename by find: an alias is replaced whole or not at all.
    [Theory]
    [InlineData("Can")]
    [InlineData("ry To")]
    [InlineData("Tower ")]
    [InlineData("y Tower Plan")]
    public void A_find_inside_a_known_value_never_changes_it(string find)
    {
        foreach (PrivacyLevel level in new[] { PrivacyLevel.Protected, PrivacyLevel.Strict })
        {
            string renamed = TextOracleGuard.ReplaceInName(Egress(level), "Canary Tower Plan", find, "X", DataClass.Technical);

            renamed.Should().Be("Canary Tower Plan");
        }
    }

    [Theory]
    [InlineData("PROJECT_")]
    [InlineData("_1")]
    [InlineData("T_1 P")]
    public void A_find_covering_part_of_an_alias_is_refused(string find)
    {
        Action act = () => TextOracleGuard.ReplaceInName(Egress(PrivacyLevel.Protected), "Canary Tower Plan", find, "X", DataClass.Technical);

        BimproxyException ex = act.Should().Throw<BimproxyException>().Which;
        ex.Code.Should().Be(ErrorCodes.InvalidArguments);
        ex.Message.Should().NotContain(Secret);
        ex.Hint.Should().NotContain(Secret);
    }

    [Theory]
    [InlineData(Secret, "Lobby", "Lobby Plan")]
    [InlineData("Canary Tower ", "", "Plan")]
    [InlineData("Plan", "Sheet", "Canary Tower Sheet")]
    [InlineData(" Plan", "", "Canary Tower")]
    [InlineData("Missing", "X", "Canary Tower Plan")]
    public void A_find_covering_whole_values_or_plain_text_works(string find, string replace, string expected) =>
        TextOracleGuard.ReplaceInName(Egress(PrivacyLevel.Protected), "Canary Tower Plan", find, replace, DataClass.Technical)
            .Should().Be(expected);

    [Fact]
    public void The_real_spelling_of_a_known_value_is_kept()
    {
        string renamed = TextOracleGuard.ReplaceInName(Egress(PrivacyLevel.Protected), "CANARY TOWER Plan", "Plan", "Sheet", DataClass.Technical);

        renamed.Should().Be("CANARY TOWER Sheet");
    }

    [Fact]
    public void Open_replaces_the_real_text()
    {
        TextOracleGuard.ReplaceInName(Egress(PrivacyLevel.Open), "Canary Tower Plan", "ry To", "-", DataClass.Technical)
            .Should().Be("Cana-wer Plan");
    }

    [Fact]
    public void A_masked_free_text_name_cannot_be_edited_by_find_at_strict()
    {
        Action act = () => TextOracleGuard.ReplaceInName(Egress(PrivacyLevel.Strict), "Office 12", "Office", "Room", DataClass.FreeText);

        act.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.InvalidArguments);
        TextOracleGuard.ReplaceInName(Egress(PrivacyLevel.Protected), "Office 12", "Office", "Room", DataClass.FreeText).Should().Be("Room 12");
    }

    [Fact]
    public void The_visible_text_replaces_known_values_except_in_open()
    {
        TextOracleGuard.VisibleText(Egress(PrivacyLevel.Protected), "Lobby Canary Tower").Should().Be("Lobby PROJECT_1");
        TextOracleGuard.VisibleText(Egress(PrivacyLevel.Protected), "Lobby").Should().Be("Lobby");
        TextOracleGuard.VisibleText(Egress(PrivacyLevel.Open), "Lobby Canary Tower").Should().Be("Lobby Canary Tower");
    }

    // Name filters of read tools (nameContains, key prefix) compare the visible names.
    [Theory]
    [InlineData(PrivacyLevel.Protected)]
    [InlineData(PrivacyLevel.Strict)]
    public void Name_filters_match_the_name_the_ai_sees(PrivacyLevel level)
    {
        EgressFilter egress = Egress(level);
        const string material = "Canary Tower brick";

        TextOracleGuard.VisibleContains(egress, material, "nary To").Should().BeFalse();
        TextOracleGuard.VisibleContains(egress, material, "brick").Should().BeTrue();
        TextOracleGuard.VisibleContains(egress, material, "PROJECT_1 BR").Should().BeTrue();
        TextOracleGuard.VisibleContains(egress, material, Secret).Should().BeTrue();
        TextOracleGuard.VisibleContains(egress, material, null).Should().BeTrue();
        TextOracleGuard.VisibleContains(egress, null, "brick").Should().BeFalse();

        TextOracleGuard.VisibleStartsWith(egress, material, "Can").Should().BeFalse();
        TextOracleGuard.VisibleStartsWith(egress, material, "project_1").Should().BeTrue();
        TextOracleGuard.VisibleStartsWith(egress, "03.10", "03").Should().BeTrue();
        TextOracleGuard.VisibleStartsWith(egress, material, string.Empty).Should().BeTrue();
    }

    [Fact]
    public void Name_filters_match_the_real_name_in_open()
    {
        TextOracleGuard.VisibleContains(Egress(PrivacyLevel.Open), "Canary Tower brick", "nary To").Should().BeTrue();
        TextOracleGuard.VisibleStartsWith(Egress(PrivacyLevel.Open), "Canary Tower brick", "Can").Should().BeTrue();
    }
}
