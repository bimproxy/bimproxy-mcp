// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using BIMproxy.Core.Documents;

namespace BIMproxy.Core.Tests;

public sealed class ChangeLogTests
{
    [Fact]
    public void Empty_log_reports_zero_changes_for_counter_zero_and_rejects_other_counters()
    {
        var log = new ChangeLog();

        log.MaxElementEntries.Should().Be(ChangeLog.DefaultMaxElementEntries);
        log.CurrentCounter.Should().Be(0);
        log.LowestAvailableCounter.Should().Be(0);
        log.StoredElementEntries.Should().Be(0);

        log.TryGetChangesSince(0, out MergedChanges changes).Should().BeTrue();
        changes.FromCounter.Should().Be(0);
        changes.ToCounter.Should().Be(0);
        changes.Added.Should().BeEmpty();
        changes.Modified.Should().BeEmpty();
        changes.Deleted.Should().BeEmpty();
        changes.TransactionNames.Should().BeEmpty();

        log.TryGetChangesSince(1, out _).Should().BeFalse();
        log.TryGetChangesSince(-1, out _).Should().BeFalse();
    }

    [Fact]
    public void Merging_rules_combine_added_modified_and_deleted_across_transactions()
    {
        var log = new ChangeLog();

        // Counter 1: add 10, 20, 30; modify 40, 50; delete 60.
        log.Record([30, 10, 20], [50, 40], [60], ["Create elements"]).Should().Be(1);

        // Counter 2:
        // - 10 (added) -> modified => stays added
        // - 20 (added) -> deleted => omitted
        // - 40 (modified) -> deleted => deleted
        // - 60 (deleted) -> re-added (undo) => modified
        // - 70 added
        log.Record([60, 70], [10], [20, 40], ["", "Edit and delete"]).Should().Be(2);

        // Counter 3:
        // - 20 (was added then deleted, now absent) -> re-added (undo) => added
        // - 80 deleted directly
        log.Record([20], [], [80], ["Undo and delete"]).Should().Be(3);

        log.TryGetChangesSince(0, out MergedChanges merged).Should().BeTrue();
        merged.FromCounter.Should().Be(0);
        merged.ToCounter.Should().Be(3);
        merged.Added.Should().Equal(10, 20, 30, 70);
        merged.Modified.Should().Equal(50, 60);
        merged.Deleted.Should().Equal(40, 80);
        merged.TransactionNames.Should().Equal("Create elements", "Edit and delete", "Undo and delete");
    }

    [Fact]
    public void Added_then_deleted_in_same_or_later_transaction_is_not_reported()
    {
        var log = new ChangeLog();

        log.Record([100], [], [], ["Add temp"]).Should().Be(1);
        log.Record([], [100], [], ["Edit temp"]).Should().Be(2);
        log.Record([], [], [100], ["Delete temp"]).Should().Be(3);
        log.Record([200], [], [200], ["Same tx add+delete"]).Should().Be(4);

        log.TryGetChangesSince(0, out MergedChanges merged).Should().BeTrue();
        merged.Added.Should().BeEmpty();
        merged.Modified.Should().BeEmpty();
        merged.Deleted.Should().BeEmpty();
        merged.TransactionNames.Should().Equal("Add temp", "Edit temp", "Delete temp", "Same tx add+delete");
    }

    [Fact]
    public void Changes_since_intermediate_or_current_counter_only_include_newer_entries()
    {
        var log = new ChangeLog();

        log.Record([1], [], [], ["Tx1"]).Should().Be(1);
        log.Record([2], [1], [], ["Tx2"]).Should().Be(2);
        log.Record([], [], [2], ["Tx3"]).Should().Be(3);

        log.TryGetChangesSince(1, out MergedChanges since1).Should().BeTrue();
        since1.FromCounter.Should().Be(1);
        since1.ToCounter.Should().Be(3);
        since1.Added.Should().BeEmpty();
        since1.Modified.Should().Equal(1);
        since1.Deleted.Should().BeEmpty();
        since1.TransactionNames.Should().Equal("Tx2", "Tx3");

        log.TryGetChangesSince(3, out MergedChanges since3).Should().BeTrue();
        since3.FromCounter.Should().Be(3);
        since3.ToCounter.Should().Be(3);
        since3.Added.Should().BeEmpty();
        since3.Modified.Should().BeEmpty();
        since3.Deleted.Should().BeEmpty();
        since3.TransactionNames.Should().BeEmpty();

        log.TryGetChangesSince(4, out _).Should().BeFalse();
    }

    [Fact]
    public void Bounded_memory_evicts_oldest_counters_and_updates_lowest_available_counter()
    {
        var log = new ChangeLog(maxElementEntries: 10);

        // Counter 1: 4 entries (total 4 <= 10)
        log.Record([1, 2, 3, 4], [], [], ["Tx1"]).Should().Be(1);
        // Counter 2: 4 entries (total 8 <= 10)
        log.Record([5, 6], [7, 8], [], ["Tx2"]).Should().Be(2);

        log.StoredElementEntries.Should().Be(8);
        log.LowestAvailableCounter.Should().Be(0);
        log.TryGetChangesSince(0, out _).Should().BeTrue();

        // Counter 3: 4 entries (total 12 > 10) -> evicts Counter 1 (total 8 <= 10), lowest available becomes 1.
        log.Record([], [9, 10], [11, 12], ["Tx3"]).Should().Be(3);

        log.StoredElementEntries.Should().Be(8);
        log.LowestAvailableCounter.Should().Be(1);
        log.TryGetChangesSince(0, out _).Should().BeFalse();
        log.TryGetChangesSince(1, out MergedChanges since1).Should().BeTrue();
        since1.Added.Should().Equal(5, 6);
        since1.Modified.Should().Equal(7, 8, 9, 10);
        since1.Deleted.Should().Equal(11, 12);
        since1.TransactionNames.Should().Equal("Tx2", "Tx3");
    }

    [Fact]
    public void Single_transaction_exceeding_bound_evicts_everything_and_advances_lowest_available()
    {
        var log = new ChangeLog(maxElementEntries: 5);

        log.Record([1, 2], [], [], ["Small"]).Should().Be(1);
        log.Record([10, 11, 12, 13, 14, 15], [], [], ["Huge"]).Should().Be(2);

        log.StoredElementEntries.Should().Be(0);
        log.CurrentCounter.Should().Be(2);
        log.LowestAvailableCounter.Should().Be(2);
        log.TryGetChangesSince(0, out _).Should().BeFalse();
        log.TryGetChangesSince(1, out _).Should().BeFalse();
        log.TryGetChangesSince(2, out MergedChanges empty).Should().BeTrue();
        empty.Added.Should().BeEmpty();

        // Subsequent small transactions remain queryable from counter 2.
        log.Record([20], [], [], ["After huge"]).Should().Be(3);
        log.TryGetChangesSince(2, out MergedChanges since2).Should().BeTrue();
        since2.Added.Should().Equal(20);
        since2.TransactionNames.Should().Equal("After huge");
    }

    [Fact]
    public void Clear_resets_counters_and_entries()
    {
        var log = new ChangeLog(maxElementEntries: 10);
        log.Record([1, 2], [3], [4], ["Tx"]).Should().Be(1);

        log.Clear();

        log.CurrentCounter.Should().Be(0);
        log.LowestAvailableCounter.Should().Be(0);
        log.StoredElementEntries.Should().Be(0);
        log.TryGetChangesSince(0, out MergedChanges empty).Should().BeTrue();
        empty.Added.Should().BeEmpty();
        empty.TransactionNames.Should().BeEmpty();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public void Non_positive_bound_is_rejected(int maxEntries)
    {
        Action act = () => _ = new ChangeLog(maxEntries);

        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public async Task Concurrent_writes_and_reads_preserve_bounds_and_invariants()
    {
        var log = new ChangeLog(maxElementEntries: 500);
        const int writerCount = 4;
        const int writesPerWriter = 250;

        Task[] writers = Enumerable.Range(0, writerCount)
            .Select(w => Task.Run(() =>
            {
                for (int i = 0; i < writesPerWriter; i++)
                {
                    long baseId = ((long)w * 1000) + (i % 50);
                    log.Record([baseId], [baseId + 1], [baseId + 2], ["Tx"]);
                }
            }))
            .ToArray();

        Task[] readers = Enumerable.Range(0, 4)
            .Select(_ => Task.Run(() =>
            {
                for (int i = 0; i < 300; i++)
                {
                    long lowest = log.LowestAvailableCounter;
                    log.StoredElementEntries.Should().BeLessThanOrEqualTo(log.MaxElementEntries);
                    if (log.TryGetChangesSince(lowest, out MergedChanges changes))
                    {
                        changes.ToCounter.Should().BeGreaterThanOrEqualTo(changes.FromCounter);
                        changes.Added.Should().BeInAscendingOrder();
                        changes.Modified.Should().BeInAscendingOrder();
                        changes.Deleted.Should().BeInAscendingOrder();

                        var all = new HashSet<long>(changes.Added);
                        all.Overlaps(changes.Modified).Should().BeFalse();
                        all.UnionWith(changes.Modified);
                        all.Overlaps(changes.Deleted).Should().BeFalse();
                    }
                }
            }))
            .ToArray();

        await Task.WhenAll(writers.Concat(readers));

        log.CurrentCounter.Should().Be(writerCount * writesPerWriter);
        log.StoredElementEntries.Should().BeLessThanOrEqualTo(log.MaxElementEntries);
        log.LowestAvailableCounter.Should().BeGreaterThan(0);
    }
}
