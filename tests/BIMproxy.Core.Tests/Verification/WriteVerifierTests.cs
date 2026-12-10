// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Linq;
using System.Diagnostics;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Tools;
using BIMproxy.Core.Verification;

namespace BIMproxy.Core.Tests.Verification;

public sealed class WriteVerifierTests(ITestOutputHelper output)
{
    [Fact]
    public void Facts_with_nothing_to_examine_give_no_check() =>
        WriteVerifier.Evaluate(Fx.Facts(examined: 0)).Should().BeNull();

    [Fact]
    public void Neighbours_alone_give_no_check() =>
        WriteVerifier.Evaluate(Fx.Facts(neighbours: [Fx.Wall(1, 0, 0, 5, 0)], neighbourCandidates: [Fx.Candidate(1, 0, 0)], examined: 0)).Should().BeNull();

    [Fact]
    public void A_sample_alone_gives_an_ok_check_with_the_skipped_entry_unchanged()
    {
        WriteCheck? check = WriteVerifier.Evaluate(Fx.Facts(samples: [new SampleFact(WriteCheckSkipReasons.Sampled, null, 200, 1500)], examined: 200));

        check!.Ok.Should().BeTrue();
        check.Checked.Should().Be(200);
        check.Issues.Should().BeNull();
        check.Skipped.Should().Equal(new WriteCheckSkipped("sampled", null, 200, 1500));
    }

    [Fact]
    public void A_warning_is_reported_with_its_text_and_ids_and_a_single_warning_is_never_dropped()
    {
        WriteCheck? check = WriteVerifier.Evaluate(Fx.Facts(warnings: [Fx.Warning("Highlighted walls overlap", 9, 4)], examined: 2));

        check!.Ok.Should().BeFalse();
        WriteCheckIssue issue = check.Issues!.Single();
        issue.Code.Should().Be(WriteCheckCodes.RevitWarning);
        issue.Items[0].Ids.Should().Equal(9, 4);
        issue.Items[0].Detail!.Value.Value.Should().Be("Highlighted walls overlap");
        issue.Items[0].Measure.Should().BeNull();
    }

    [Fact]
    public void A_warning_without_elements_is_kept()
    {
        WriteCheck? check = WriteVerifier.Evaluate(Fx.Facts(warnings: [Fx.Warning("Something")], examined: 0));

        check!.Issues!.Single().Items[0].Ids.Should().BeEmpty();
    }

    [Fact]
    public void An_item_on_the_same_elements_as_a_warning_is_dropped_whatever_the_order_of_the_ids()
    {
        var facts = Fx.Facts(
            touched: [Fx.Wall(1, 0, 0, 5, 0)],
            neighbours: [Fx.Wall(2, 3, 0, 8, 0)],
            warnings: [Fx.Warning("Highlighted walls overlap", 2, 1)]);

        WriteCheck? check = WriteVerifier.Evaluate(facts);

        check!.Issues!.Select(i => i.Code).Should().Equal(WriteCheckCodes.RevitWarning);
    }

    [Fact]
    public void An_item_on_other_elements_than_the_warning_is_kept()
    {
        var facts = Fx.Facts(
            touched: [Fx.Wall(1, 0, 0, 5, 0)],
            neighbours: [Fx.Wall(2, 3, 0, 8, 0)],
            warnings: [Fx.Warning("Highlighted walls overlap", 1, 3)]);

        WriteVerifier.Evaluate(facts)!.Issues!.Select(i => i.Code).Should().Equal(WriteCheckCodes.RevitWarning, WriteCheckCodes.Overlap);
    }

    [Fact]
    public void Identical_walls_give_the_duplicate_and_not_a_second_item_for_the_overlap()
    {
        var wall = Fx.Wall(1, 0, 0, 5, 0, 17.3);
        var twin = Fx.Wall(2, 0, 0, 5, 0, 17.3);
        var facts = Fx.Facts(
            touched: [wall],
            neighbours: [twin],
            touchedCandidates: [Fx.CurveCandidate(1, wall.StartX, wall.StartY, wall.EndX, wall.EndY)],
            neighbourCandidates: [Fx.CurveCandidate(2, twin.StartX, twin.StartY, twin.EndX, twin.EndY)]);

        WriteVerifier.Evaluate(facts)!.Issues!.Select(i => i.Code).Should().Equal(WriteCheckCodes.Duplicate);
    }

    [Fact]
    public void The_report_holds_at_most_twenty_items_in_the_order_of_the_codes_and_the_counts_are_the_totals()
    {
        var facts = Fx.Facts(
            warnings: [Fx.Warning("w1", 1), Fx.Warning("w2", 2)],
            rooms: Enumerable.Range(100, 30).Select(i => new RoomFact(i, false, 0)).ToList(),
            hosted: Enumerable.Range(200, 5).Select(i => new HostedFact(i, false)).ToList(),
            examined: 37);

        WriteCheck check = WriteVerifier.Evaluate(facts)!;

        check.Ok.Should().BeFalse();
        check.Issues!.Select(i => i.Code).Should().Equal(WriteCheckCodes.RevitWarning, WriteCheckCodes.RoomNotPlaced, WriteCheckCodes.HostMissing);
        check.Issues!.Sum(i => i.Items.Count).Should().Be(WriteCheck.MaxItems);
        check.Issues![0].Count.Should().Be(2);
        check.Issues![1].Count.Should().Be(30);
        check.Issues![1].Items.Should().HaveCount(18);
        check.Issues![2].Count.Should().Be(5);
        check.Issues![2].Items.Should().BeEmpty();
        check.Checked.Should().Be(37);
    }

    [Fact]
    public void Ids_are_cut_to_five_with_the_touched_element_first()
    {
        WriteCheck check = WriteVerifier.Evaluate(Fx.Facts(warnings: [Fx.Warning("many", 9, 8, 7, 6, 5, 4, 3)]))!;

        check.Issues![0].Items[0].Ids.Should().Equal(9, 8, 7, 6, 5);
    }

    [Fact]
    public void Items_follow_the_smallest_id_and_do_not_depend_on_the_order_of_the_facts()
    {
        WallFact[] walls = [Fx.Wall(5, 0, 0, 5, 0), Fx.Wall(1, 0, 10, 5, 10), Fx.Wall(3, 0, 20, 5, 20)];
        WallFact[] twins = [Fx.Wall(15, 3, 0, 8, 0), Fx.Wall(11, 3, 10, 8, 10), Fx.Wall(13, 3, 20, 8, 20)];
        string Describe(WriteCheck? c) => string.Join("|", c!.Issues!.SelectMany(i => i.Items.Select(it => i.Code + ":" + string.Join(",", it.Ids))));

        string a = Describe(WriteVerifier.Evaluate(Fx.Walls(walls, twins)));
        string b = Describe(WriteVerifier.Evaluate(Fx.Walls(walls.Reverse().ToArray(), twins.Reverse().ToArray())));

        a.Should().Be(b);
        a.Should().StartWith("overlap:1,11");
    }

    [Fact]
    public void A_rule_that_throws_is_skipped_with_probe_failed_and_the_others_still_run()
    {
        VerificationRule[] rules =
        [
            new(WriteCheckCodes.Duplicate, (_, _) => throw new InvalidOperationException("boom"), false),
            new(WriteCheckCodes.NoLevel, (f, _) => f.TouchedLevelBased.Where(e => !e.HasLevel).Select(e => new Finding([e.Id])).ToList(), false),
        ];

        WriteCheck check = WriteVerifier.Evaluate(Fx.Facts(levelBased: [new LevelBasedFact(3, false)]), new VerificationOptions(), rules)!;

        check.Skipped.Should().Equal(new WriteCheckSkipped(WriteCheckSkipReasons.ProbeFailed, WriteCheckCodes.Duplicate));
        check.Issues!.Select(i => i.Code).Should().Equal(WriteCheckCodes.NoLevel);
    }

    [Fact]
    public void Odd_facts_never_throw()
    {
        var nan = new WallFact(1, 1, 1, double.NaN, 0, 5, double.PositiveInfinity, 0, 3, 0.2, true, false, false);
        var facts = Fx.Facts(
            touched: [nan, Fx.Wall(2, 1, 1, 1, 1), Fx.Wall(3, 0, 0, 5, 0, thickness: 0), Fx.Wall(3, 0, 0, 5, 0)],
            neighbours: [nan, Fx.Wall(4, 5.2, -1, 5.2, 1, thickness: 0)],
            grids: [new GridFact(1, 0, 0), new GridFact(2, double.NaN, 1)],
            touchedCandidates: [Fx.Candidate(1, 0, 0), Fx.Candidate(1, 0, 0)],
            warnings: [Fx.Warning("w", 0, -1, 5, 5)]);

        Action act = () => WriteVerifier.Evaluate(facts);

        act.Should().NotThrow();
    }

    [Fact]
    public void A_spent_wall_budget_stops_the_pair_rules_and_says_so()
    {
        WallFact[] walls = Enumerable.Range(1, 10).Select(i => Fx.Wall(i, 0, i * 0.5, 4, i * 0.5)).ToArray();

        WriteCheck check = WriteVerifier.Evaluate(Fx.Walls(walls, [Fx.Wall(99, 0, 7, 4, 7)]), new VerificationOptions(MaxWallComparisons: 3))!;

        check.Skipped.Should().Equal(
            new WriteCheckSkipped(WriteCheckSkipReasons.TimeBudget, WriteCheckCodes.Overlap),
            new WriteCheckSkipped(WriteCheckSkipReasons.TimeBudget, WriteCheckCodes.WallEndNearMiss));
    }

    [Fact]
    public void A_spent_duplicate_budget_says_so_and_keeps_what_was_found()
    {
        var facts = Fx.Facts(
            touchedCandidates: [Fx.Candidate(1, 0, 0), Fx.Candidate(2, 0.0011, 0), Fx.Candidate(3, 0.0022, 0), Fx.Candidate(4, 0.0033, 0)]);

        WriteCheck check = WriteVerifier.Evaluate(facts, new VerificationOptions(MaxDuplicateComparisons: 1))!;

        check.Skipped.Should().Equal(new WriteCheckSkipped(WriteCheckSkipReasons.TimeBudget, WriteCheckCodes.Duplicate));
    }

    [Fact]
    public void Every_code_has_a_fix_of_at_most_120_characters_that_names_only_real_tools()
    {
        string[] tools = ToolCatalog.All.Select(t => t.Name).ToArray();
        foreach (string code in WriteCheckCodes.All)
        {
            string fix = VerificationFixes.For(code);
            fix.Length.Should().BeInRange(10, VerificationFixes.MaxLength, code);
            foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(fix, @"\b[a-z]+(?:_[a-z0-9]+)+\b"))
            {
                tools.Should().Contain(m.Value, "the fix of " + code + " must not name a tool that does not exist");
            }
        }
    }

    [Fact]
    public void Each_issue_carries_the_constant_fix_of_its_code()
    {
        WriteCheck check = WriteVerifier.Evaluate(Fx.Facts(hosted: [new HostedFact(1, false)]))!;

        check.Issues![0].Fix.Should().Be(VerificationFixes.For(WriteCheckCodes.HostMissing));
    }

    [Fact]
    public void Two_hundred_touched_walls_among_two_thousand_neighbours_are_checked_fast()
    {
        var rng = new Random(42);
        WallFact Make(long id, bool touched)
        {
            double x = rng.NextDouble() * 200;
            double y = rng.NextDouble() * 200;
            (double ex, double ey) = Fx.Rotate(rng.NextDouble() * 6 + 1, 0, rng.NextDouble() * 360);
            return Fx.Wall(id, x, y, x + ex, y + ey);
        }

        WallFact[] touched = Enumerable.Range(1, 200).Select(i => Make(i, true)).ToArray();
        WallFact[] neighbours = Enumerable.Range(1001, 2000).Select(i => Make(i, false)).ToArray();
        GridFact[] grids = Enumerable.Range(0, 20).Select(i => Fx.Grid(5000 + i, i % 2 == 0 ? 0 : 90)).ToArray();
        var facts = Fx.Facts(
            touched,
            neighbours,
            grids,
            touchedCandidates: touched.Select(w => Fx.CurveCandidate(w.Id, w.StartX, w.StartY, w.EndX, w.EndY)).ToArray(),
            neighbourCandidates: neighbours.Select(w => Fx.CurveCandidate(w.Id, w.StartX, w.StartY, w.EndX, w.EndY)).ToArray(),
            examined: 200);
        WriteVerifier.Evaluate(facts);

        var sw = Stopwatch.StartNew();
        const int Runs = 5;
        for (int i = 0; i < Runs; i++)
        {
            WriteVerifier.Evaluate(facts);
        }

        double ms = sw.Elapsed.TotalMilliseconds / Runs;
        output.WriteLine("Evaluate: 200 touched walls, 2000 neighbours, 20 grids: " + ms.ToString("F1", System.Globalization.CultureInfo.InvariantCulture) + " ms per run");
        ms.Should().BeLessThan(250, "the aim is well under 50 ms; this limit only guards against a regression on a slow machine");
    }
}
