// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using System.Linq;
using BIMproxy.Contracts.Tools.Analysis;
using BIMproxy.Contracts.Tools;
using BIMproxy.Core.Analysis;
using BIMproxy.Core.Errors;

namespace BIMproxy.Core.Tests.Analysis;

public sealed class AnalysisRulesTests
{
    private static AnalysisBox Box(long id, double x0, double x1) => new(id, x0, 0, 0, x1, 1, 1);

    [Fact]
    public void Touching_boxes_do_not_overlap_but_overlapping_boxes_do()
    {
        Box(1, 0, 1).Overlaps(Box(2, 1, 2)).Should().BeFalse();
        Box(1, 0, 1).Overlaps(Box(2, 0.5, 2)).Should().BeTrue();
    }

    [Fact]
    public void Pairs_inside_one_set_are_listed_once_with_the_smaller_id_first()
    {
        AnalysisBox[] boxes = [Box(3, 0, 2), Box(1, 1, 3), Box(2, 10, 11)];

        IReadOnlyList<IdPair> pairs = AnalysisRules.FindCandidatePairs(boxes, null, 100, out bool truncated);

        truncated.Should().BeFalse();
        pairs.Should().Equal(new IdPair(1, 3));
    }

    [Fact]
    public void Pairs_between_two_sets_are_deduplicated_when_an_element_is_in_both()
    {
        AnalysisBox[] a = [Box(1, 0, 2), Box(2, 1, 3)];
        AnalysisBox[] b = [Box(1, 0, 2), Box(2, 1, 3)];

        IReadOnlyList<IdPair> pairs = AnalysisRules.FindCandidatePairs(a, b, 100, out _);

        pairs.Should().Equal(new IdPair(1, 2));
    }

    [Fact]
    public void Sets_of_two_documents_keep_equal_ids_and_both_orders_as_different_pairs()
    {
        // Host element 1 overlaps link element 1 and 2; host element 2 overlaps link element 1.
        AnalysisBox[] host = [Box(1, 0, 2), Box(2, 1.5, 3)];
        AnalysisBox[] link = [Box(1, 1, 2.5), Box(2, 0, 1.2)];

        IReadOnlyList<IdPair> pairs = AnalysisRules.FindCandidatePairs(host, link, 100, out bool truncated, separateDocuments: true);

        truncated.Should().BeFalse();
        pairs.Should().Equal(new IdPair(1, 1), new IdPair(1, 2), new IdPair(2, 1));
    }

    [Fact]
    public void Pairs_are_capped_and_flagged()
    {
        AnalysisBox[] boxes = Enumerable.Range(1, 10).Select(i => Box(i, 0, 1)).ToArray();

        IReadOnlyList<IdPair> pairs = AnalysisRules.FindCandidatePairs(boxes, null, 5, out bool truncated);

        pairs.Should().HaveCount(5);
        truncated.Should().BeTrue();
    }

    [Theory]
    [InlineData(1, false, 100000)]
    [InlineData(2, true, 100000)]
    [InlineData(3, false, 40)]
    [InlineData(4, true, 25)]
    public void The_sweep_gives_exactly_the_pairs_and_order_of_a_full_comparison(int seed, bool twoSets, int maxPairs)
    {
        var random = new System.Random(seed);
        AnalysisBox RandomBox(long id)
        {
            double x = random.NextDouble() * 50;
            double y = random.NextDouble() * 50;
            double z = random.NextDouble() * 5;

            // A few very long boxes (walls) among many small ones.
            double length = random.Next(0, 15) == 0 ? 30 : random.NextDouble() * 3;
            return new AnalysisBox(id, x, y, z, x + length, y + random.NextDouble() * 3, z + random.NextDouble() * 3);
        }

        AnalysisBox[] first = Enumerable.Range(1, 120).Select(i => RandomBox(i * 3)).ToArray();
        AnalysisBox[]? second = twoSets ? Enumerable.Range(1, 90).Select(i => RandomBox(i * 2)).ToArray() : null;

        IReadOnlyList<IdPair> actual = AnalysisRules.FindCandidatePairs(first, second, maxPairs, out bool actualTruncated);
        (List<IdPair> expected, bool expectedTruncated) = FullComparison(first, second, maxPairs);

        actual.Should().Equal(expected);
        actualTruncated.Should().Be(expectedTruncated);
    }

    private static (List<IdPair> Pairs, bool Truncated) FullComparison(AnalysisBox[] first, AnalysisBox[]? second, int maxPairs)
    {
        var result = new List<IdPair>();
        var seen = new HashSet<IdPair>();
        AnalysisBox[] left = first.OrderBy(b => b.Id).ToArray();
        AnalysisBox[] right = second is null ? left : second.OrderBy(b => b.Id).ToArray();
        for (int i = 0; i < left.Length; i++)
        {
            for (int j = second is null ? i + 1 : 0; j < right.Length; j++)
            {
                if (left[i].Id == right[j].Id || !left[i].Overlaps(right[j]))
                {
                    continue;
                }

                if (!seen.Add(new IdPair(System.Math.Min(left[i].Id, right[j].Id), System.Math.Max(left[i].Id, right[j].Id))))
                {
                    continue;
                }

                if (result.Count >= maxPairs)
                {
                    return (result, true);
                }

                result.Add(new IdPair(left[i].Id, right[j].Id));
            }
        }

        return (result, false);
    }

    [Fact]
    public void A_sphere_test_uses_the_closest_point_of_the_box()
    {
        AnalysisBox box = Box(1, 0, 1);

        box.IntersectsSphere(2, 0.5, 0.5, 1.01).Should().BeTrue();
        box.IntersectsSphere(2, 0.5, 0.5, 0.99).Should().BeFalse();
        box.IntersectsSphere(0.5, 0.5, 0.5, 0.1).Should().BeTrue();
    }

    [Fact]
    public void Top_counts_are_sorted_by_count_then_name_and_capped()
    {
        (long? Id, string Name)[] keys = [(1, "b"), (2, "a"), (1, "b"), (3, "c"), (2, "a"), (4, "d")];

        IReadOnlyList<CountRow> rows = AnalysisRules.TopCounts(keys, 3);

        rows.Select(r => (r.Name, r.Count)).Should().Equal(("a", 2), ("b", 2), ("c", 1));
    }

    [Fact]
    public void Top_counts_of_a_counter_are_sorted_like_the_key_version()
    {
        var counts = new Dictionary<(long? Id, string Name), int> { [(1, "b")] = 2, [(2, "a")] = 2, [(3, "c")] = 1, [(4, "d")] = 1 };

        IReadOnlyList<CountRow> rows = AnalysisRules.TopCounts(counts, 3);

        rows.Select(r => (r.Name, r.Count)).Should().Equal(("a", 2), ("b", 2), ("c", 1));
    }

    [Fact]
    public void Arguments_are_validated()
    {
        AnalysisRules.ValidateTop(null).Should().Be(15);
        AnalysisRules.ValidateTolerance(null).Should().Be(0.01);
        AnalysisRules.ValidatePoint([1, 2, 3], "p").Should().Be((1, 2, 3));

        FluentActions.Invoking(() => AnalysisRules.ValidateTop(0)).Should().Throw<BimproxyException>();
        FluentActions.Invoking(() => AnalysisRules.ValidateTop(501)).Should().Throw<BimproxyException>();
        FluentActions.Invoking(() => AnalysisRules.ValidateTolerance(-1)).Should().Throw<BimproxyException>();
        FluentActions.Invoking(() => AnalysisRules.ValidateTolerance(2)).Should().Throw<BimproxyException>();
        FluentActions.Invoking(() => AnalysisRules.ValidatePoint([1, 2], "p")).Should().Throw<BimproxyException>();
        FluentActions.Invoking(() => AnalysisRules.ValidatePoint([1, 2, double.NaN], "p")).Should().Throw<BimproxyException>();
    }

    [Fact]
    public void Families_are_ordered_by_the_requested_sort()
    {
        (string Name, int Types, int Instances, int Unused)[] rows = [("b", 5, 10, 0), ("a", 9, 10, 2), ("c", 1, 50, 1)];

        string Order(string? sort) => string.Join(
            ",",
            AnalysisRules.OrderFamilies(rows, sort, r => r.Name, r => r.Types, r => r.Instances, r => r.Unused).Select(r => r.Name));

        Order(null).Should().Be("c,a,b");
        Order(FamilySorts.Types).Should().Be("a,b,c");
        Order(FamilySorts.Unused).Should().Be("a,c,b");
        Order(FamilySorts.Name).Should().Be("a,b,c");
        FluentActions.Invoking(() => Order("nope")).Should().Throw<BimproxyException>();
    }

    [Fact]
    public void The_analysis_toolset_exposes_the_nine_read_tools_and_is_optional()
    {
        ToolCatalog.All.Where(t => t.Toolset == Toolsets.Analysis).Select(t => t.Name).Should().BeEquivalentTo(
            "find_clashes", "find_elements_in_volume", "measure", "model_statistics", "audit_families", "get_changes_since",
            "get_relationships", "preview_change_impact", "find_duplicates");
        ToolCatalog.All.Where(t => t.Toolset == Toolsets.Analysis).Should().OnlyContain(t => t.Risk == RiskLevel.Read && t.Description.Length < 900);
        Toolsets.OptionalNames.Should().Contain(Toolsets.Analysis);
    }
}
