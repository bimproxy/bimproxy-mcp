// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using BIMproxy.Core.Presentation;
using BIMproxy.Core.Writes;

namespace BIMproxy.Core.Tests.Presentation;

public sealed class PendingPillTests
{
    private readonly DateTimeOffset _now = new(2026, 12, 8, 9, 0, 0, TimeSpan.Zero);

    private static PendingSnapshot Set(string documentId, int count, bool canUndoAll = true) =>
        new(documentId, count, Enumerable.Range(0, count).Select(i => "uid-" + i).ToArray(), canUndoAll);

    [Fact]
    public void The_pill_follows_the_changes_of_the_active_document_only()
    {
        var source = new FakePendingSource();
        var queue = new OverlayScheduler(() => _now);
        var coordinator = new PendingPillCoordinator(source, queue);
        coordinator.SetActiveDocument("doc-a");

        source.Sets["doc-b"] = Set("doc-b", 7);
        coordinator.OnChanged("doc-b").Should().BeFalse("doc-b is not the active document");
        queue.Current.Should().BeNull();

        source.Sets["doc-a"] = Set("doc-a", 3);
        coordinator.OnChanged("doc-a").Should().BeTrue();
        queue.Current!.ElementCount.Should().Be(3);

        coordinator.SetActiveDocument("doc-b").Should().BeTrue();
        queue.Current!.ElementCount.Should().Be(7, "the user activated another document");

        coordinator.SetActiveDocument(null);
        queue.Current.Should().BeNull();
    }

    [Fact]
    public void Keep_empties_the_set_and_the_pill_goes_away()
    {
        var source = new FakePendingSource();
        source.Sets["doc-a"] = Set("doc-a", 3);
        var queue = new OverlayScheduler(() => _now);
        var coordinator = new PendingPillCoordinator(source, queue);
        coordinator.SetActiveDocument("doc-a");
        queue.Current.Should().NotBeNull();

        coordinator.Keep();

        source.Kept.Should().Equal("doc-a");
        queue.Current.Should().BeNull();
    }

    [Fact]
    public async Task Undo_all_is_working_without_buttons_while_it_runs_then_gone_on_success()
    {
        var source = new FakePendingSource();
        source.Sets["doc-a"] = Set("doc-a", 3);
        var queue = new OverlayScheduler(() => _now);
        var coordinator = new PendingPillCoordinator(source, queue);
        coordinator.SetActiveDocument("doc-a");
        var gate = new TaskCompletionSource<UndoUiOutcome>();
        source.UndoResult = gate.Task;

        Task running = coordinator.UndoAllAsync(CancellationToken.None);

        queue.Current!.IsUndoingAll.Should().BeTrue();
        await coordinator.UndoAllAsync(CancellationToken.None);
        source.UndoCalls.Should().Be(1, "a second click is impossible while it runs");

        source.Sets.Remove("doc-a");
        gate.SetResult(new UndoUiOutcome(true));
        await running;

        queue.Current.Should().BeNull();
    }

    [Fact]
    public async Task A_refused_undo_all_shows_the_refusal_and_keep_and_nothing_was_removed()
    {
        var source = new FakePendingSource();
        source.Sets["doc-a"] = Set("doc-a", 3);
        source.UndoResult = Task.FromResult(new UndoUiOutcome(false, "undo_conflict", "element changed"));
        var queue = new OverlayScheduler(() => _now);
        var coordinator = new PendingPillCoordinator(source, queue);
        coordinator.SetActiveDocument("doc-a");

        await coordinator.UndoAllAsync(CancellationToken.None);

        queue.Current!.Reason.Should().Be(OverlayAttentionReason.UndoRefused);
        source.Sets.Should().ContainKey("doc-a");
    }

    [Fact]
    public async Task An_undo_all_that_throws_is_a_refusal_not_a_crash()
    {
        var source = new FakePendingSource();
        source.Sets["doc-a"] = Set("doc-a", 3);
        source.UndoResult = Task.FromException<UndoUiOutcome>(new InvalidOperationException("boom"));
        var queue = new OverlayScheduler(() => _now);
        var coordinator = new PendingPillCoordinator(source, queue);
        coordinator.SetActiveDocument("doc-a");

        await coordinator.UndoAllAsync(CancellationToken.None);

        queue.Current!.Reason.Should().Be(OverlayAttentionReason.UndoRefused);
    }

    [Fact]
    public void A_blocked_set_never_shows_undo_all_and_a_pending_one_shows_both_buttons()
    {
        var pending = new OverlayPill(OverlayPillKind.Pending, string.Empty, string.Empty, null, null, null, false) { ElementCount = 4 };
        PillText text = PendingPillText.Describe(pending, liveViewEnabled: false, workshared: false);

        text.ShowUndoAll.Should().BeTrue();
        text.ShowKeep.Should().BeTrue();
        text.ShowDetails.Should().BeFalse();
        text.CountTipKey.Should().BeNull("not workshared and the live view is off: plain text");

        PendingPillText.Describe(pending, liveViewEnabled: true, workshared: false).CountTipKey.Should().Be("Overlay_Pending_Show_Tip");
        PendingPillText.Describe(pending, liveViewEnabled: false, workshared: true).CountTipKey.Should().Be("Overlay_Pending_Shared_Tip");
    }

    [Theory]
    [InlineData(1, "Overlay_Pending_One")]
    [InlineData(2, "Overlay_Pending_Many")]
    [InlineData(200, "Overlay_Pending_Many")]
    public void The_count_is_singular_for_one_element_and_plural_otherwise(int count, string key)
    {
        PendingPillText.CountKey(count).Should().Be(key);
    }

    [Fact]
    public void A_failure_keeps_its_details_link_and_no_other_button()
    {
        var failed = new OverlayPill(OverlayPillKind.Attention, "c1", "create_wall", "revit_failure", null, null, false) { Reason = OverlayAttentionReason.Failed };
        PillText text = PendingPillText.Describe(failed, liveViewEnabled: true, workshared: false);

        text.LabelKey.Should().Be("Overlay_Failed");
        text.ShowDetails.Should().BeTrue();
        text.ShowKeep.Should().BeFalse();
        text.ShowUndoAll.Should().BeFalse();
    }

    [Fact]
    public void Every_new_key_exists_in_both_languages_with_the_agreed_texts()
    {
        Dictionary<string, string> english = Load("Strings.resx");
        Dictionary<string, string> french = Load("Strings.fr.resx");

        foreach (string key in PendingPillText.NewKeys)
        {
            english.Should().ContainKey(key);
            french.Should().ContainKey(key);
            english[key].Should().NotBeNullOrWhiteSpace();
            french[key].Should().NotBeNullOrWhiteSpace();
        }

        english["Overlay_Pending_One"].Should().Be("1 AI change");
        french["Overlay_Pending_One"].Should().Be("1 modif.");
        english["Overlay_Pending_Many"].Should().Be("{0} AI changes");
        french["Overlay_Pending_Many"].Should().Be("{0} modif.");
        english["Overlay_Keep"].Should().Be("Keep");
        french["Overlay_Keep"].Should().Be("Garder");
        english["Overlay_UndoAll"].Should().Be("Undo all");
        french["Overlay_UndoAll"].Should().Be("Tout annuler");
        english["Overlay_UndoingAll"].Should().Be("Undoing…");
        french["Overlay_UndoingAll"].Should().Be("Annulation…");
        english["Overlay_Blocked"].Should().Be("Undo with Ctrl+Z");
        french["Overlay_Blocked"].Should().Be("Annuler avec Ctrl+Z");
        english["Overlay_UndoRefused"].Should().Be("Changed since — nothing undone");
        french["Overlay_UndoRefused"].Should().Be("Modifié depuis, rien annulé");
    }

    [Fact]
    public void The_pill_texts_are_short_plain_and_without_exclamation_marks()
    {
        Dictionary<string, string> english = Load("Strings.resx");
        Dictionary<string, string> french = Load("Strings.fr.resx");

        foreach (string key in PendingPillText.NewKeys)
        {
            english[key].Should().NotContain("!");
            french[key].Should().NotContain("!");
            english[key].ToLowerInvariant().Should().NotContainAny("transaction", "undo_action", "call id");
        }

        PendingPillText.NewKeys.Where(k => k.EndsWith("_Tip", StringComparison.Ordinal) || k.StartsWith("Overlay_Blocked", StringComparison.Ordinal)).Should().NotBeEmpty();
        foreach (string key in new[] { PendingPillText.KeepKey, PendingPillText.UndoAllKey })
        {
            english[key].Split(' ').Length.Should().BeLessThanOrEqualTo(2, "buttons have one or two words");
            french[key].Split(' ').Length.Should().BeLessThanOrEqualTo(2);
        }
    }

    [Fact]
    public void The_done_pill_texts_and_the_pill_switch_texts_are_gone_and_nothing_reads_them()
    {
        Dictionary<string, string> english = Load("Strings.resx");
        english.Should().NotContainKey("Overlay_Done");
        english.Should().NotContainKey("Settings_PillLabel");
        english.Should().NotContainKey("Settings_PillDescription");

        string root = FindRoot();
        string[] sources = Directory.GetFiles(Path.Combine(root, "src"), "*.*", SearchOption.AllDirectories)
            .Where(p => (p.EndsWith(".cs", StringComparison.Ordinal) || p.EndsWith(".xaml", StringComparison.Ordinal))
                && !p.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                && !p.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            .ToArray();
        foreach (string path in sources)
        {
            string text = File.ReadAllText(path);
            text.Should().NotContain("Overlay_Done", path);
            text.Should().NotContain("SettingsPill", path);
            text.Should().NotContain("ShowPill", path);
        }
    }

    private static Dictionary<string, string> Load(string file) =>
        XDocument.Load(Path.Combine(FindRoot(), "src", "BIMproxy.Revit.UI", "Resources", file)).Root!
            .Elements("data")
            .ToDictionary(e => (string)e.Attribute("name")!, e => (string)e.Element("value")!);

    private static string FindRoot()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "BIMproxy.slnx")))
        {
            directory = directory.Parent;
        }

        return directory!.FullName;
    }

    private sealed class FakePendingSource : IPendingPillSource
    {
        public event EventHandler<string>? Changed;

        public Dictionary<string, PendingSnapshot> Sets { get; } = new(StringComparer.Ordinal);

        public List<string> Kept { get; } = [];

        public int UndoCalls { get; private set; }

        public Task<UndoUiOutcome> UndoResult { get; set; } = Task.FromResult(new UndoUiOutcome(true));

        public PendingSnapshot? GetPending(string documentId) => Sets.TryGetValue(documentId, out PendingSnapshot? set) ? set : null;

        public void Keep(string documentId)
        {
            Kept.Add(documentId);
            _ = Sets.Remove(documentId);
            Changed?.Invoke(this, documentId);
        }

        public Task<UndoUiOutcome> UndoAllAsync(string documentId, CancellationToken cancellationToken)
        {
            UndoCalls++;
            return UndoResult;
        }
    }
}
