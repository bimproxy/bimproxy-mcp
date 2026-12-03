// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using BIMproxy.Core.Idempotency;

namespace BIMproxy.Core.Tests.Idempotency;

/// <summary>Purge on Put and size caps of the in-memory idempotency store (audit item 12).</summary>
public sealed class InMemoryIdempotencyStoreTests
{
    private static readonly DateTimeOffset BaseTime = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Put_purges_the_records_that_expired_without_anyone_reading_them()
    {
        var store = new InMemoryIdempotencyStore();
        store.Put(Record("old", BaseTime, TimeSpan.FromHours(24), "x"));
        store.Put(Record("older", BaseTime, TimeSpan.FromHours(1), "x"));
        store.Count.Should().Be(2);

        store.Put(Record("new", BaseTime + TimeSpan.FromHours(2), TimeSpan.FromHours(24), "x"));

        store.Count.Should().Be(2, "the record that expired after one hour is gone");
        store.TryGet("older", BaseTime).Should().BeNull();
        store.TryGet("old", BaseTime + TimeSpan.FromHours(2)).Should().NotBeNull();
    }

    [Fact]
    public void The_number_of_entries_is_capped_and_the_oldest_are_evicted_first()
    {
        var store = new InMemoryIdempotencyStore(maxEntries: 3, maxTotalChars: 1_000_000);
        for (int i = 0; i < 6; i++)
        {
            store.Put(Record("k" + i, BaseTime + TimeSpan.FromSeconds(i), TimeSpan.FromHours(24), "r"));
        }

        store.Count.Should().Be(3);
        store.TryGet("k0", BaseTime).Should().BeNull();
        store.TryGet("k2", BaseTime).Should().BeNull();
        store.TryGet("k3", BaseTime).Should().NotBeNull();
        store.TryGet("k5", BaseTime).Should().NotBeNull();
    }

    [Fact]
    public void The_total_size_of_the_results_is_capped_and_the_newest_record_is_always_kept()
    {
        var store = new InMemoryIdempotencyStore(maxEntries: 100, maxTotalChars: 100);
        store.Put(Record("a", BaseTime, TimeSpan.FromHours(24), new string('a', 60)));
        store.Put(Record("b", BaseTime + TimeSpan.FromSeconds(1), TimeSpan.FromHours(24), new string('b', 60)));
        store.Count.Should().Be(1);
        store.TryGet("b", BaseTime).Should().NotBeNull();

        store.Put(Record("huge", BaseTime + TimeSpan.FromSeconds(2), TimeSpan.FromHours(24), new string('c', 500)));
        store.Count.Should().Be(1, "a single record larger than the cap is kept alone so the replay of the last write still works");
        store.TryGet("huge", BaseTime).Should().NotBeNull();
    }

    [Fact]
    public void Replacing_a_key_does_not_leak_its_size()
    {
        var store = new InMemoryIdempotencyStore(maxEntries: 100, maxTotalChars: 100);
        for (int i = 0; i < 20; i++)
        {
            store.Put(Record("same", BaseTime + TimeSpan.FromSeconds(i), TimeSpan.FromHours(24), new string('x', 80)));
        }

        store.Count.Should().Be(1);
        store.Put(Record("other", BaseTime + TimeSpan.FromSeconds(30), TimeSpan.FromHours(24), new string('y', 15)));
        store.Count.Should().Be(2, "the replaced records no longer count against the size cap");
    }

    private static IdempotencyRecord Record(string key, DateTimeOffset createdAt, TimeSpan lifetime, string resultJson) =>
        new(key, "tool", "hash", resultJson, createdAt, createdAt + lifetime);
}
