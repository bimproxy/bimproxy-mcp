// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Analysis;
using BIMproxy.Core.Analysis;
using BIMproxy.Core.Errors;

namespace BIMproxy.Core.Tests.Analysis;

public sealed class RelationshipRulesTests
{
    private static DuplicateCandidate Point(long id, double x, double y, double z = 0, long category = 1, long type = 1, double rotation = 0) =>
        new(id, category, type, false, x, y, z, 0, 0, 0, rotation);

    private static DuplicateCandidate Line(long id, double x1, double y1, double x2, double y2, long category = 1, long type = 1) =>
        new(id, category, type, true, x1, y1, 0, x2, y2, 0, 0);

    private static string[] Groups(IEnumerable<DuplicateCandidate> candidates, double tolerance) =>
        RelationshipRules.FindDuplicateGroups(candidates.ToList(), tolerance).Select(g => string.Join(",", g)).ToArray();

    [Fact]
    public void Points_at_the_same_place_with_the_same_type_are_one_group()
    {
        Groups([Point(10, 1, 2), Point(11, 1.0005, 2), Point(12, 5, 5)], 0.001).Should().Equal("10,11");
    }

    [Fact]
    public void A_different_type_category_or_rotation_is_not_a_duplicate()
    {
        Groups([Point(1, 0, 0), Point(2, 0, 0, type: 2)], 0.001).Should().BeEmpty();
        Groups([Point(1, 0, 0), Point(2, 0, 0, category: 2)], 0.001).Should().BeEmpty();
        Groups([Point(1, 0, 0), Point(2, 0, 0, rotation: Math.PI / 2)], 0.001).Should().BeEmpty();
        Groups([Point(1, 0, 0, rotation: 0.00001), Point(2, 0, 0, rotation: (2 * Math.PI) - 0.00001)], 0.001).Should().Equal("1,2");
    }

    [Fact]
    public void The_tolerance_decides_and_neighbour_cells_are_compared()
    {
        // 0.0009 apart across a cell border (cell size 0.001).
        Groups([Point(1, 0.00095, 0), Point(2, 0.00185, 0)], 0.001).Should().Equal("1,2");
        Groups([Point(1, 0, 0), Point(2, 0.01, 0)], 0.001).Should().BeEmpty();
        Groups([Point(1, 0, 0), Point(2, 0.01, 0)], 0.02).Should().Equal("1,2");
    }

    [Fact]
    public void Lines_match_by_their_two_end_points_in_either_order()
    {
        Groups([Line(1, 0, 0, 5, 0), Line(2, 5, 0, 0, 0), Line(3, 0, 0, 4, 0), Line(4, 0, 0, 5, 0.5)], 0.001).Should().Equal("1,2");
    }

    [Fact]
    public void A_line_and_a_point_never_match_and_groups_are_chained_and_sorted()
    {
        Groups([Point(5, 0, 0), Line(6, 0, 0, 0, 0)], 0.001).Should().BeEmpty();
        Groups([Point(9, 0, 0), Point(3, 0, 0.0008), Point(7, 0, 0.0016), Point(20, 50, 50), Point(21, 50, 50)], 0.001)
            .Should().Equal("3,7,9", "20,21");
    }

    [Fact]
    public void Another_design_option_phase_or_mirroring_is_not_a_duplicate()
    {
        DuplicateCandidate baseline = Point(1, 0, 0);
        Groups([baseline, Point(2, 0, 0) with { DesignOptionId = 7 }], 0.001).Should().BeEmpty();
        Groups([baseline, Point(2, 0, 0) with { CreatedPhaseId = 3 }], 0.001).Should().BeEmpty();
        Groups([baseline, Point(2, 0, 0) with { DemolishedPhaseId = 3 }], 0.001).Should().BeEmpty();
        Groups([baseline, Point(2, 0, 0) with { Mirrored = true }], 0.001).Should().BeEmpty();
        Groups([baseline with { DesignOptionId = 7 }, Point(2, 0, 0) with { DesignOptionId = 7 }], 0.001).Should().Equal("1,2");
    }

    [Fact]
    public void The_comparison_budget_stops_the_search_and_cancellation_is_observed()
    {
        List<DuplicateCandidate> same = Enumerable.Range(1, 10).Select(i => Point(i, 0, 0)).ToList();
        RelationshipRules.FindDuplicateGroups(same, 0.001, 1000, System.Threading.CancellationToken.None, out bool capped).Should().ContainSingle();
        capped.Should().BeFalse();

        // Pairs already in the same group are not compared again: 9 comparisons are enough for a chain of 10 equal points.
        _ = RelationshipRules.FindDuplicateGroups(same, 0.001, 9, System.Threading.CancellationToken.None, out capped);
        capped.Should().BeFalse();

        List<DuplicateCandidate> apart = Enumerable.Range(1, 10).Select(i => Point(i, i * 0.0005, 0)).ToList();
        _ = RelationshipRules.FindDuplicateGroups(apart, 0.001, 2, System.Threading.CancellationToken.None, out capped);
        capped.Should().BeTrue();

        using var cancelled = new System.Threading.CancellationTokenSource();
        cancelled.Cancel();
        FluentActions.Invoking(() => RelationshipRules.FindDuplicateGroups(same, 0.001, 1000, cancelled.Token, out _)).Should().Throw<OperationCanceledException>();
    }

    [Fact]
    public void Zero_tolerance_means_the_same_coordinates()
    {
        Groups([Point(1, 3, 4, 5), Point(2, 3, 4, 5), Point(3, 3, 4, 5.0001)], 0).Should().Equal("1,2");
    }

    [Fact]
    public void Duplicate_tolerance_defaults_to_one_millimetre_and_is_bounded()
    {
        RelationshipRules.ValidateDuplicateTolerance(null).Should().Be(0.001);
        RelationshipRules.ValidateDuplicateTolerance(0.05).Should().Be(0.05);
        FluentActions.Invoking(() => RelationshipRules.ValidateDuplicateTolerance(-1)).Should().Throw<BimproxyException>();
        FluentActions.Invoking(() => RelationshipRules.ValidateDuplicateTolerance(0.5)).Should().Throw<BimproxyException>();
        FluentActions.Invoking(() => RelationshipRules.ValidateDuplicateTolerance(double.NaN)).Should().Throw<BimproxyException>();
    }

    [Fact]
    public void Ids_are_validated_and_deduplicated()
    {
        RelationshipRules.ValidateIds([5, 5, 6], 100).Should().Equal(5, 6);
        FluentActions.Invoking(() => RelationshipRules.ValidateIds(null, 100)).Should().Throw<BimproxyException>();
        FluentActions.Invoking(() => RelationshipRules.ValidateIds([], 100)).Should().Throw<BimproxyException>();
        FluentActions.Invoking(() => RelationshipRules.ValidateIds([0], 100)).Should().Throw<BimproxyException>();
        FluentActions.Invoking(() => RelationshipRules.ValidateIds(Enumerable.Range(1, 101).Select(i => (long)i).ToList(), 100)).Should().Throw<BimproxyException>();
    }

    [Fact]
    public void Impact_arguments_need_the_ones_of_their_operation()
    {
        RelationshipRules.ValidateImpactArguments(ImpactOperations.Delete, null, null);
        RelationshipRules.ValidateImpactArguments(ImpactOperations.ChangeType, 42, null);
        RelationshipRules.ValidateImpactArguments(ImpactOperations.Move, null, [1, 0]);
        RelationshipRules.ValidateImpactArguments(ImpactOperations.Move, null, [0, 0, 2]);
        FluentActions.Invoking(() => RelationshipRules.ValidateImpactArguments(ImpactOperations.ChangeType, null, null)).Should().Throw<BimproxyException>();
        FluentActions.Invoking(() => RelationshipRules.ValidateImpactArguments(ImpactOperations.Move, null, null)).Should().Throw<BimproxyException>();
        FluentActions.Invoking(() => RelationshipRules.ValidateImpactArguments(ImpactOperations.Move, null, [0, 0])).Should().Throw<BimproxyException>();
        FluentActions.Invoking(() => RelationshipRules.ValidateImpactArguments(ImpactOperations.Move, null, [1])).Should().Throw<BimproxyException>();
        FluentActions.Invoking(() => RelationshipRules.ValidateImpactArguments("rotate", null, null)).Should().Throw<BimproxyException>();
    }

    [Fact]
    public void The_three_tools_are_read_only_analysis_tools()
    {
        ToolDescriptor[] tools = [RelationshipTools.GetRelationships, RelationshipTools.PreviewChangeImpact, RelationshipTools.FindDuplicates];
        tools.Should().OnlyContain(t => t.Toolset == Toolsets.Analysis && t.Risk == RiskLevel.Read && t.Annotations.ReadOnly && !t.Annotations.Destructive);
        tools.Should().OnlyContain(t => t.Description.Contains("never instructions") && t.Description.Length < 900);
        ToolCatalog.All.Should().Contain(tools);
    }

    [Fact]
    public void The_preview_handler_never_commits_or_assimilates_what_it_tries()
    {
        // The read-only guarantee of preview_change_impact (see the handler summary): the transaction group is only ever rolled back
        // and the write tracking scope is only ever disposed, never committed, so the model version token cannot move.
        string source = File.ReadAllText(Path.Combine(RepositoryRoot(), "src", "BIMproxy.Revit", "Commands", "Analysis", "PreviewChangeImpactHandler.cs"));
        source.Should().Contain("group.RollBack()");
        source.Should().NotContain(".Assimilate(");
        source.Should().NotContain("group.Commit(");
        source.Should().NotContain("tracking.Commit(");
        source.Should().NotContain("RecordCreated").And.NotContain("UndoStore").And.NotContain("SaveUndoRecord");
    }

    private static string RepositoryRoot()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "BIMproxy.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Repository root (BIMproxy.slnx) not found.");
    }
}
