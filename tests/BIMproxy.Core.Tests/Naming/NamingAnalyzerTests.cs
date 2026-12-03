// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using System.Linq;
using BIMproxy.Core.Naming;

namespace BIMproxy.Core.Tests.Naming;

public sealed class NamingAnalyzerTests
{
    private static NamingAnalysis Run(params string[] names) =>
        NamingAnalyzer.Analyze(names.Select((name, index) => new NameCandidate(index + 1, name, "scope")).ToList());

    private static NameOutlier Outlier(NamingAnalysis analysis, string name) => analysis.Outliers.Single(o => o.Name == name);

    [Fact]
    public void Fewer_than_four_names_give_no_pattern()
    {
        NamingAnalysis analysis = Run("Level 1", "Level 2", "Level 3");
        analysis.Status.Should().Be(NamingStatuses.TooFewNames);
        analysis.Outliers.Should().BeEmpty();
    }

    [Fact]
    public void Free_names_have_no_dominant_pattern()
    {
        NamingAnalysis analysis = Run("Roof", "Ground Floor", "A-101", "x_2", "Basement 1");
        analysis.Status.Should().Be(NamingStatuses.NoDominantPattern);
        analysis.Pattern.Should().BeNull();
    }

    [Fact]
    public void A_clean_group_has_a_pattern_and_no_outlier()
    {
        NamingAnalysis analysis = Run("Level 1", "Level 2", "Level 3", "Level 10");
        analysis.Status.Should().Be(NamingStatuses.Pattern);
        analysis.Pattern.Should().Be("Level {0}");
        analysis.Outliers.Should().BeEmpty();
        analysis.ConformingCount.Should().Be(4);
    }

    [Fact]
    public void Another_case_is_an_outlier_with_the_dominant_case_as_proposal()
    {
        NamingAnalysis analysis = Run("Level 1", "Level 2", "Level 3", "LEVEL 4", "level 5");
        Outlier(analysis, "LEVEL 4").Reasons.Should().Contain(NamingReasons.Case);
        Outlier(analysis, "LEVEL 4").Proposal.Should().Be("Level 4");
        Outlier(analysis, "level 5").Proposal.Should().Be("Level 5");
    }

    [Fact]
    public void Another_separator_is_replaced_by_the_dominant_one()
    {
        NamingAnalysis analysis = Run("A-101", "A-102", "A-103", "A-104", "A_105", "A 106");
        analysis.Pattern.Should().Be("A-{0}");
        Outlier(analysis, "A_105").Reasons.Should().Contain(NamingReasons.Separator);
        Outlier(analysis, "A_105").Proposal.Should().Be("A-105");
        Outlier(analysis, "A 106").Proposal.Should().Be("A-106");
    }

    [Fact]
    public void Number_padding_follows_the_dominant_padding()
    {
        NamingAnalysis padded = Run("Plan 001", "Plan 002", "Plan 003", "Plan 4", "Plan 010");
        padded.Pattern.Should().Be("Plan {000}");
        Outlier(padded, "Plan 4").Reasons.Should().Equal(NamingReasons.Numbering);
        Outlier(padded, "Plan 4").Proposal.Should().Be("Plan 004");

        NamingAnalysis plain = Run("Plan 1", "Plan 2", "Plan 3", "Plan 04");
        Outlier(plain, "Plan 04").Proposal.Should().Be("Plan 4");
    }

    [Fact]
    public void A_close_leading_word_is_proposed_a_far_one_is_not()
    {
        NamingAnalysis analysis = Run("Level 1", "Level 2", "Level 3", "Level 4", "Level 5", "Level 6", "Level 7", "Level 8", "Level 9", "Lvl 10", "Roof 11");
        Outlier(analysis, "Lvl 10").Reasons.Should().Contain(NamingReasons.Prefix);
        Outlier(analysis, "Lvl 10").Proposal.Should().Be("Level 10");
        Outlier(analysis, "Roof 11").Proposal.Should().BeNull();
    }

    [Fact]
    public void White_space_is_reported_and_cleaned()
    {
        NamingAnalysis analysis = Run("Level 1", "Level 2", "Level 3", " Level  4 ");
        NameOutlier outlier = analysis.Outliers.Single();
        outlier.Reasons.Should().Equal(NamingReasons.Whitespace);
        outlier.Proposal.Should().Be("Level 4");
    }

    [Fact]
    public void A_different_structure_has_no_proposal()
    {
        NamingAnalysis analysis = Run("Level 1", "Level 2", "Level 3", "Level 4", "Ground Floor");
        Outlier(analysis, "Ground Floor").Reasons.Should().Equal(NamingReasons.Structure);
        Outlier(analysis, "Ground Floor").Proposal.Should().BeNull();
    }

    [Fact]
    public void A_proposal_equal_to_another_name_is_dropped()
    {
        var names = new List<NameCandidate>
        {
            new(1, "Level 1", "s"),
            new(2, "Level 2", "s"),
            new(3, "Level 3", "s"),
            new(4, "Level 4", "s"),
            new(5, "LEVEL 1", "s"),
        };
        NameOutlier outlier = NamingAnalyzer.Analyze(names).Outliers.Single();
        outlier.Proposal.Should().BeNull();
        outlier.Reasons.Should().Contain(NamingReasons.NameTaken);
    }

    [Fact]
    public void Two_proposals_to_the_same_name_are_both_dropped()
    {
        NamingAnalysis analysis = Run("Level 1", "Level 2", "Level 3", "Level 4", "LEVEL 9", "level 9");
        analysis.Outliers.Should().OnlyContain(o => o.Proposal == null && o.Reasons.Contains(NamingReasons.NameTaken));
    }

    [Fact]
    public void Type_sizes_with_different_numbers_follow_one_pattern()
    {
        NamingAnalysis analysis = Run("900 x 2100mm", "1000 x 2100mm", "800 x 2000mm", "1200 x 2400mm");
        analysis.Outliers.Should().BeEmpty();
    }

    [Fact]
    public void The_scope_decides_which_names_conflict()
    {
        var names = new List<NameCandidate>
        {
            new(1, "Door 1", "a"),
            new(2, "Door 2", "a"),
            new(3, "Door 3", "a"),
            new(4, "Door 4", "a"),
            new(5, "DOOR 1", "b"),
        };
        NamingAnalyzer.Analyze(names).Outliers.Single().Proposal.Should().Be("Door 1");
    }

    [Fact]
    public void The_result_is_stable_whatever_the_input_order()
    {
        string[] names = ["Level 1", "LEVEL 2", "Level 3", "Level 4", "Level_5"];
        NamingAnalysis a = Run(names);
        NamingAnalysis b = NamingAnalyzer.Analyze(names.Select((n, i) => new NameCandidate(i + 1, n, "scope")).Reverse().ToList());
        b.Outliers.Select(o => (o.Id, o.Proposal)).Should().Equal(a.Outliers.Select(o => (o.Id, o.Proposal)));
    }
}
