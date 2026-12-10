// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using BIMproxy.Core.Writes;

namespace BIMproxy.Core.Tests.Writes;

public sealed class PendingChangesTests
{
    private const string Doc = "doc-1";
    private const string Gen = "g1";

    private static PendingEntry Entry(string callId, bool record = true, bool deletions = false, params string[] ids) =>
        new(callId, "create_wall", record, deletions, ids);

    [Fact]
    public void Entries_keep_the_order_of_the_writes()
    {
        var set = new PendingChanges();
        set.Add(Doc, Gen, Entry("a", ids: "e1"));
        set.Add(Doc, Gen, Entry("b", ids: "e2"));
        set.Add(Doc, Gen, Entry("c", ids: "e1"));

        set.GetEntries(Doc).Select(e => e.CallId).Should().Equal("a", "b", "c");
        PendingChangesState state = set.GetState(Doc);
        state.ActionCount.Should().Be(3);
        state.ElementCount.Should().Be(2);
        state.UniqueIds.Should().Equal("e1", "e2");
        state.CanUndoAll.Should().BeTrue();
        state.BlockedReason.Should().Be(PendingBlockedReason.None);
    }

    [Fact]
    public void An_empty_set_has_zero_actions_and_cannot_be_undone()
    {
        PendingChangesState state = new PendingChanges().GetState(Doc);
        state.ActionCount.Should().Be(0);
        state.IsEmpty.Should().BeTrue();
        state.CanUndoAll.Should().BeFalse();
    }

    [Fact]
    public void Keep_empties_the_set_and_raises_changed_once()
    {
        var set = new PendingChanges();
        set.Add(Doc, Gen, Entry("a"));
        var raised = new List<string>();
        set.Changed += (_, id) => raised.Add(id);

        set.Keep(Doc);

        set.GetState(Doc).ActionCount.Should().Be(0);
        raised.Should().Equal(Doc);
        set.Keep(Doc);
        raised.Should().HaveCount(1, "keeping an empty set changes nothing");
    }

    [Fact]
    public void Remove_takes_one_entry_out_and_Drop_forgets_the_document()
    {
        var set = new PendingChanges();
        set.Add(Doc, Gen, Entry("a"));
        set.Add(Doc, Gen, Entry("b"));
        set.Add("doc-2", Gen, Entry("c"));

        set.Remove("a");
        set.GetEntries(Doc).Select(e => e.CallId).Should().Equal("b");
        set.Remove("unknown");
        set.Drop(Doc);
        set.GetState(Doc).ActionCount.Should().Be(0);
        set.GetState("doc-2").ActionCount.Should().Be(1);
    }

    [Fact]
    public void A_document_opened_again_starts_empty()
    {
        var set = new PendingChanges();
        set.Add(Doc, "g1", Entry("a"));
        set.Add(Doc, "g2", Entry("b"));

        set.GetEntries(Doc).Select(e => e.CallId).Should().Equal("b");
    }

    [Fact]
    public void Changed_is_raised_once_per_change()
    {
        var set = new PendingChanges();
        int count = 0;
        set.Changed += (_, _) => count++;

        set.Add(Doc, Gen, Entry("a"));
        set.Add(Doc, Gen, Entry("b"));
        set.Remove("a");
        set.Drop(Doc);

        count.Should().Be(4);
    }

    [Fact]
    public void Changed_is_raised_outside_the_lock()
    {
        var set = new PendingChanges();
        PendingChangesState? seen = null;
        set.Changed += (_, id) => seen = set.GetState(id);

        set.Add(Doc, Gen, Entry("a"));

        seen.Should().NotBeNull();
        seen!.ActionCount.Should().Be(1);
    }

    [Fact]
    public void A_deletion_blocks_undo_all_and_names_the_call()
    {
        var set = new PendingChanges();
        set.Add(Doc, Gen, Entry("a"));
        set.Add(Doc, Gen, Entry("b", deletions: true));

        PendingChangesState state = set.GetState(Doc);
        state.CanUndoAll.Should().BeFalse();
        state.BlockedReason.Should().Be(PendingBlockedReason.ContainsDeletions);
        state.BlockingCallId.Should().Be("b");
    }

    [Fact]
    public void A_missing_undo_record_blocks_undo_all()
    {
        var set = new PendingChanges();
        set.Add(Doc, Gen, Entry("a", record: false));

        PendingChangesState state = set.GetState(Doc);
        state.CanUndoAll.Should().BeFalse();
        state.BlockedReason.Should().Be(PendingBlockedReason.NotUndoable);
        state.BlockingCallId.Should().Be("a");
    }

    [Fact]
    public void The_highlight_list_is_capped()
    {
        var set = new PendingChanges();
        set.Add(Doc, Gen, Entry("a", ids: Enumerable.Range(0, 500).Select(i => "e" + i).ToArray()));

        PendingChangesState state = set.GetState(Doc);
        state.ElementCount.Should().Be(500);
        state.UniqueIds.Should().HaveCount(PendingChanges.MaxHighlightedElements);
    }

    [Fact]
    public async Task Concurrent_adds_and_reads_do_not_lose_entries()
    {
        var set = new PendingChanges();
        Task[] writers = Enumerable.Range(0, 8)
            .Select(w => Task.Run(() =>
            {
                for (int i = 0; i < 100; i++)
                {
                    set.Add(Doc, Gen, Entry("w" + w + "-" + i, ids: "e" + i));
                    _ = set.GetState(Doc);
                }
            }))
            .ToArray();
        await Task.WhenAll(writers);

        set.GetState(Doc).ActionCount.Should().Be(800);
        set.GetState(Doc).ElementCount.Should().Be(100);
    }

    [Fact]
    public void Add_rejects_missing_arguments()
    {
        var set = new PendingChanges();
        Action noDoc = () => set.Add("", Gen, Entry("a"));
        Action noEntry = () => set.Add(Doc, Gen, null!);
        noDoc.Should().Throw<ArgumentException>();
        noEntry.Should().Throw<ArgumentNullException>();
    }
}

public sealed class UndoEntryRulesTests
{
    private static readonly HashSet<string> None = new(StringComparer.Ordinal);

    private static bool Ignorable(string[] names, ISet<string> later, params string[] undone) =>
        UndoEntryRules.IsIgnorableEntry(names, later, id => undone.Contains(id));

    [Fact]
    public void A_later_entry_of_the_same_set_is_ignored()
    {
        Ignorable(["BIMproxy: create_wall #b"], new HashSet<string> { "b", "c" }).Should().BeTrue();
    }

    [Fact]
    public void An_entry_outside_the_set_is_not_ignored()
    {
        Ignorable(["BIMproxy: create_wall #x"], new HashSet<string> { "b" }).Should().BeFalse();
    }

    [Fact]
    public void A_change_of_the_user_is_not_ignored()
    {
        Ignorable(["Move"], new HashSet<string> { "b" }).Should().BeFalse();
        Ignorable([], new HashSet<string> { "b" }).Should().BeFalse("an entry without a name cannot be attributed");
        Ignorable(["BIMproxy: create_wall #b", "Move"], new HashSet<string> { "b" }).Should().BeFalse("one foreign transaction makes the entry a user change");
    }

    [Fact]
    public void Both_undo_group_names_are_recognized()
    {
        UndoEntryRules.IsUndoGroupName("BIMproxy: undo #abc").Should().BeTrue();
        UndoEntryRules.IsUndoGroupName("BIMproxy: undo pending #abc").Should().BeTrue();
        UndoEntryRules.IsUndoGroupName("BIMproxy: create_wall #abc").Should().BeFalse();
        Ignorable(["BIMproxy: undo #abc"], None).Should().BeTrue();
        Ignorable(["BIMproxy: undo pending #abc"], None).Should().BeTrue();
    }

    [Fact]
    public void An_action_that_was_undone_is_ignored()
    {
        Ignorable(["BIMproxy: set_parameters #u"], None, "u").Should().BeTrue();
        Ignorable(["BIMproxy: set_parameters #v"], None, "u").Should().BeFalse();
    }
}
