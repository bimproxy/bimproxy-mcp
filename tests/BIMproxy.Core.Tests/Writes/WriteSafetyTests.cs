// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Text.Json;
using BIMproxy.Core.Documents;
using BIMproxy.Core.Settings;
using BIMproxy.Core.Writes;

namespace BIMproxy.Core.Tests.Writes;

/// <summary>Write pipeline hardening (foundation audit): plan-bound confirmation, cumulative window, open generation.</summary>
public sealed class WriteSafetyTests
{
    private static readonly DateTimeOffset Start = new(2026, 11, 30, 9, 0, 0, TimeSpan.Zero);

    private static WriteImpact Impact(int create = 0, int modify = 0, int delete = 0, SensitiveDeletedKinds kinds = SensitiveDeletedKinds.None, string summary = "Change.") =>
        new(create, modify, delete, kinds, summary);

    [Fact]
    public void A_plan_that_is_not_larger_than_the_approved_one_is_covered()
    {
        PlanFingerprint approved = PlanFingerprint.From(Impact(modify: 10, delete: 2, summary: "Change 10."));

        PlanFingerprint.From(Impact(modify: 10, delete: 2, summary: "Change 10.")).Exceeds(approved).Should().BeFalse();
        PlanFingerprint.From(Impact(modify: 4, delete: 1, summary: "Change 5.")).Exceeds(approved).Should().BeFalse();
    }

    [Theory]
    [InlineData(1, 10, 2)]
    [InlineData(0, 11, 2)]
    [InlineData(0, 10, 3)]
    public void A_plan_with_a_larger_count_exceeds_the_approved_one(int create, int modify, int delete)
    {
        PlanFingerprint approved = PlanFingerprint.From(Impact(modify: 10, delete: 2));

        PlanFingerprint.From(Impact(create, modify, delete)).Exceeds(approved).Should().BeTrue();
    }

    [Fact]
    public void A_new_sensitive_kind_of_deletion_exceeds_the_approved_plan_even_with_smaller_counts()
    {
        PlanFingerprint approved = PlanFingerprint.From(Impact(delete: 5, kinds: SensitiveDeletedKinds.View));

        PlanFingerprint.From(Impact(delete: 1, kinds: SensitiveDeletedKinds.View | SensitiveDeletedKinds.Sheet)).Exceeds(approved).Should().BeTrue();
        PlanFingerprint.From(Impact(delete: 1, kinds: SensitiveDeletedKinds.View)).Exceeds(approved).Should().BeFalse();
    }

    [Fact]
    public void The_fingerprint_text_carries_the_counts_and_a_hash_of_the_summary_only()
    {
        PlanFingerprint a = PlanFingerprint.From(Impact(1, 2, 3, summary: "Alpha"));
        PlanFingerprint b = PlanFingerprint.From(Impact(1, 2, 3, summary: "Beta"));

        a.ToString().Should().StartWith("c1:m2:d3:k0:");
        a.SummaryHash.Should().HaveLength(8).And.NotBe(b.SummaryHash);
        a.ToString().Should().NotContain("Alpha");
    }

    [Fact]
    public void The_ledger_finds_a_plan_by_call_or_by_request_and_forgets_it_after_its_lifetime()
    {
        DateTimeOffset now = Start;
        var ledger = new PlanApprovalLedger(() => now, TimeSpan.FromMinutes(10));
        PlanFingerprint plan = PlanFingerprint.From(Impact(modify: 600));
        string call = PlanApprovalLedger.CallKey("c1");
        string args = PlanApprovalLedger.ArgumentsKey("doc", "modify_elements", "abc");

        ledger.Record(plan, call, args);

        ledger.TryGet(call).Should().Be(plan);
        ledger.TryGet(PlanApprovalLedger.CallKey("other"), args).Should().Be(plan);
        ledger.TryGet(PlanApprovalLedger.CallKey("other")).Should().BeNull();

        now = Start.AddMinutes(11);
        ledger.TryGet(call, args).Should().BeNull();
    }

    [Fact]
    public void The_request_hash_ignores_confirmation_key_model_version_and_property_order()
    {
        using JsonDocument first = JsonDocument.Parse("{\"ids\":[1,2],\"operation\":\"move\",\"confirm\":false,\"modelVersion\":\"d.e.1\",\"idempotencyKey\":\"k1\"}");
        using JsonDocument second = JsonDocument.Parse("{\"operation\":\"move\",\"ids\":[1,2],\"confirm\":true,\"modelVersion\":\"d.e.9\",\"idempotencyKey\":\"k2\"}");
        using JsonDocument other = JsonDocument.Parse("{\"operation\":\"move\",\"ids\":[1,2,3]}");

        PlanApprovalLedger.HashRequest(first.RootElement).Should().Be(PlanApprovalLedger.HashRequest(second.RootElement));
        PlanApprovalLedger.HashRequest(first.RootElement).Should().NotBe(PlanApprovalLedger.HashRequest(other.RootElement));
    }

    [Fact]
    public void Writes_in_the_window_are_added_and_older_ones_leave_it()
    {
        DateTimeOffset now = Start;
        var tracker = new CumulativeWriteTracker(() => now);
        TimeSpan window = TimeSpan.FromMinutes(10);

        tracker.Record("doc", modified: 300, deleted: 20);
        now = Start.AddMinutes(4);
        tracker.Record("doc", modified: 150, deleted: 10);
        tracker.Record("other", modified: 999, deleted: 999);

        tracker.GetRecent("doc", window).Should().Be((450, 30));

        now = Start.AddMinutes(11);
        tracker.GetRecent("doc", window).Should().Be((150, 10));

        now = Start.AddMinutes(15);
        tracker.GetRecent("doc", window).Should().Be((0, 0));
        tracker.GetRecent("unknown", window).Should().Be((0, 0));
    }

    [Fact]
    public void Splitting_a_big_modification_in_small_calls_crosses_the_threshold_through_the_window()
    {
        var tracker = new CumulativeWriteTracker(() => Start);
        WriteThresholds thresholds = new WriteThresholds(50, 500);

        // Ten calls of 60 modifications each stay under the threshold of 500 on their own.
        PolicyAction last = PolicyAction.Run;
        int firstConfirmedCall = 0;
        for (int call = 1; call <= 10; call++)
        {
            (int recentModified, int recentDeleted) = tracker.GetRecent("doc", thresholds.CumulativeWindow);
            PolicyDecision decision = WritePolicy.Decide(
                BIMproxy.Contracts.Tools.RiskLevel.Write,
                new WriteImpact(0, 60 + recentModified, recentDeleted, SensitiveDeletedKinds.None, "Change."),
                thresholds,
                confirm: false);
            last = decision.Action;
            if (decision.Action == PolicyAction.Confirm && firstConfirmedCall == 0)
            {
                firstConfirmedCall = call;
                break;
            }

            tracker.Record("doc", 60, 0);
        }

        last.Should().Be(PolicyAction.Confirm);
        firstConfirmedCall.Should().Be(9, "8 calls of 60 are 480 and the 9th brings the total to 540");
    }

    [Fact]
    public void Deletions_accumulate_too_and_cleared_documents_start_again()
    {
        var tracker = new CumulativeWriteTracker(() => Start);
        tracker.Record("doc", 0, 40);
        tracker.Record("doc", 0, 40);

        tracker.GetRecent("doc", TimeSpan.FromMinutes(10)).Deleted.Should().Be(80);

        tracker.Clear("doc");
        tracker.GetRecent("doc", TimeSpan.FromMinutes(10)).Should().Be((0, 0));
    }

    [Fact]
    public void The_window_is_a_setting_that_survives_a_save_and_a_load()
    {
        WriteThresholds.TryCreate(25, 250, out WriteThresholds? custom, cumulativeWindowMinutes: 3).Should().BeTrue();
        custom!.CumulativeWindow.Should().Be(TimeSpan.FromMinutes(3));
        WriteThresholds.TryCreate(25, 250, out _, cumulativeWindowMinutes: 0).Should().BeFalse();
        WriteThresholds.Default.CumulativeWindowMinutes.Should().Be(10);

        string path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "bimproxy-window-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            (BimproxySettings.Default with { Thresholds = custom }).TrySave(path).Should().BeTrue();

            BimproxySettings.Load(path, out _).EffectiveThresholds.CumulativeWindowMinutes.Should().Be(3);
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    [Fact]
    public void A_reopened_document_is_a_new_generation_and_a_stale_token_is_rejected()
    {
        var generations = new OpenGenerationRegistry();
        string first = generations.Open("doc");

        generations.Get("doc").Should().Be(first);
        generations.Get("other").Should().NotBe(first);

        generations.Close("doc");
        string second = generations.Open("doc");
        second.Should().NotBe(first);

        var before = new ModelVersionToken("doc", "session-" + first, 0);
        var after = new ModelVersionToken("doc", "session-" + second, 0);
        before.IsStaleComparedTo(after).Should().BeTrue("same document id and counter, but another open");
    }

    [Fact]
    public void An_undo_record_of_a_previous_open_is_refused_with_its_own_reason()
    {
        var record = new UndoRecord
        {
            CallId = "c1",
            Tool = "create_wall",
            DocumentId = "doc",
            PostModelVersion = "doc.s-aaaa.3",
            OpenGeneration = "aaaa",
            CreatedAtUtc = Start,
            CreatedElements = [new UndoCreatedElement(10, "u10")],
        };

        UndoConflictCheck reopened = UndoConflictEvaluator.Evaluate(record, "doc", true, MergedChanges.Empty(3), "bbbb");
        UndoConflictCheck same = UndoConflictEvaluator.Evaluate(record, "doc", true, MergedChanges.Empty(3), "aaaa");
        UndoConflictCheck legacy = UndoConflictEvaluator.Evaluate(record with { OpenGeneration = null }, "doc", true, MergedChanges.Empty(3), "bbbb");

        reopened.CanUndo.Should().BeFalse();
        reopened.ReasonCode.Should().Be("document_reopened");
        same.CanUndo.Should().BeTrue();
        legacy.CanUndo.Should().BeTrue("records saved before generations existed carry none");
    }
}
