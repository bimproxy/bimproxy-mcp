// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using BIMproxy.Core.Documents;
using BIMproxy.Core.Writes;

namespace BIMproxy.Core.Tests.Writes;

public sealed class UndoRecordTests
{
    private static UndoRecord MakeRecord(
        string callId = "call-1",
        string documentId = "doc-1",
        UndoCreatedElement[]? created = null,
        UndoOperation[]? operations = null,
        long[]? deleted = null,
        bool isUndone = false) =>
        new()
        {
            CallId = callId,
            Tool = "set_parameters",
            DocumentId = documentId,
            PostModelVersion = "doc-1:epoch-1:5",
            CreatedAtUtc = new DateTimeOffset(2026, 11, 28, 10, 0, 0, TimeSpan.Zero),
            CreatedElements = created ?? [],
            Operations = operations ?? [],
            DeletedElementIds = deleted ?? [],
            IsUndone = isUndone,
        };

    [Fact]
    public void CanUndo_is_true_when_created_or_modified_and_no_deletions_and_not_undone()
    {
        UndoRecord created = MakeRecord(created: [new UndoCreatedElement(101, "uid-101")]);
        UndoRecord modified = MakeRecord(operations: [new UndoOperation(202, "uid-202", UndoOperationKind.SetElementName, ValueKind: UndoValueKind.Text, StringValue: "Old")]);
        UndoRecord deleted = MakeRecord(deleted: [303]);
        UndoRecord empty = MakeRecord();
        UndoRecord undone = MakeRecord(created: [new UndoCreatedElement(101, "uid-101")], isUndone: true);

        created.CanUndo.Should().BeTrue();
        modified.CanUndo.Should().BeTrue();
        deleted.CanUndo.Should().BeFalse();
        empty.CanUndo.Should().BeFalse();
        undone.CanUndo.Should().BeFalse();
    }

    [Fact]
    public void A_toposolid_points_operation_makes_the_record_undoable_and_names_its_element()
    {
        UndoRecord record = MakeRecord(operations: [new UndoOperation(77, "u77", UndoOperationKind.RestoreToposolidPoints, StringValue: "0,0,1;3.5,0,1.25")]);

        record.CanUndo.Should().BeTrue();
        record.GetAllAffectedElementIds().Should().Equal(77L);
    }

    [Fact]
    public void A_cut_operation_makes_the_record_undoable_and_names_the_cut_element_and_its_cutter()
    {
        UndoRecord record = MakeRecord(operations:
        [
            new UndoOperation(77, "u77", UndoOperationKind.CutGeometry, ValueKind: UndoValueKind.WholeNumber, IntValue: 4, ElementIdValue: 88),
            new UndoOperation(88, "u88", UndoOperationKind.CutGeometry),
        ]);

        record.CanUndo.Should().BeTrue();
        record.GetAllAffectedElementIds().Should().Equal(77L, 88L);
    }

    [Fact]
    public void GetAllAffectedElementIds_returns_sorted_distinct_ids()
    {
        UndoRecord record = MakeRecord(
            created: [new UndoCreatedElement(50, "u50"), new UndoCreatedElement(10, "u10")],
            operations: [new UndoOperation(50, "u50", UndoOperationKind.SetElementName), new UndoOperation(25, "u25", UndoOperationKind.SetLevelElevation)],
            deleted: [10, 5]);

        record.GetAllAffectedElementIds().Should().Equal(5L, 10L, 25L, 50L);
    }

    [Fact]
    public void Evaluate_allows_undo_when_no_affected_element_changed_afterwards()
    {
        UndoRecord record = MakeRecord(
            created: [new UndoCreatedElement(101, "u101")],
            operations: [new UndoOperation(202, "u202", UndoOperationKind.SetElementName, ValueKind: UndoValueKind.Text, StringValue: "L1")]);
        var unrelatedChanges = new MergedChanges(5, 7, [900], [901], [902], ["User edit"]);

        UndoConflictCheck check = UndoConflictEvaluator.Evaluate(record, "doc-1", changesAvailable: true, unrelatedChanges);

        check.CanUndo.Should().BeTrue();
        check.ReasonCode.Should().BeNull();
        check.ConflictingElementIds.Should().BeEmpty();
    }

    [Fact]
    public void Evaluate_refuses_when_affected_element_was_modified_or_deleted_after_action()
    {
        UndoRecord record = MakeRecord(
            created: [new UndoCreatedElement(101, "u101")],
            operations: [new UndoOperation(202, "u202", UndoOperationKind.SetElementName)]);
        var laterChanges = new MergedChanges(5, 6, [], [202, 999], [101], ["User edit"]);

        UndoConflictCheck check = UndoConflictEvaluator.Evaluate(record, "doc-1", changesAvailable: true, laterChanges);

        check.CanUndo.Should().BeFalse();
        check.ReasonCode.Should().Be("modified_after_action");
        check.ConflictingElementIds.Should().Equal(101L, 202L);
        check.Message.Should().Contain("Ctrl+Z");
    }

    [Fact]
    public void Evaluate_refuses_deletions_already_undone_wrong_document_missing_and_unavailable_history()
    {
        UndoConflictCheck missing = UndoConflictEvaluator.Evaluate(null, "doc-1", true, MergedChanges.Empty(5));
        missing.CanUndo.Should().BeFalse();
        missing.ReasonCode.Should().Be("not_found");

        UndoRecord wrongDocRecord = MakeRecord(documentId: "doc-2", created: [new UndoCreatedElement(1, "u1")]);
        UndoConflictCheck wrongDoc = UndoConflictEvaluator.Evaluate(wrongDocRecord, "doc-1", true, MergedChanges.Empty(5));
        wrongDoc.CanUndo.Should().BeFalse();
        wrongDoc.ReasonCode.Should().Be("wrong_document");

        UndoRecord alreadyUndoneRecord = MakeRecord(created: [new UndoCreatedElement(1, "u1")], isUndone: true);
        UndoConflictCheck alreadyUndone = UndoConflictEvaluator.Evaluate(alreadyUndoneRecord, "doc-1", true, MergedChanges.Empty(5));
        alreadyUndone.CanUndo.Should().BeFalse();
        alreadyUndone.ReasonCode.Should().Be("already_undone");

        UndoRecord deletedRecord = MakeRecord(deleted: [77]);
        UndoConflictCheck deleted = UndoConflictEvaluator.Evaluate(deletedRecord, "doc-1", true, MergedChanges.Empty(5));
        deleted.CanUndo.Should().BeFalse();
        deleted.ReasonCode.Should().Be("contains_deletions");
        deleted.Message.Should().Contain("Ctrl+Z");

        UndoRecord validRecord = MakeRecord(created: [new UndoCreatedElement(1, "u1")]);
        UndoConflictCheck noHistory = UndoConflictEvaluator.Evaluate(validRecord, "doc-1", changesAvailable: false, changesSinceCommit: null);
        noHistory.CanUndo.Should().BeFalse();
        noHistory.ReasonCode.Should().Be("history_unavailable");
    }

    [Fact]
    public void InMemoryUndoStore_saves_marks_undone_once_and_raises_event()
    {
        var store = new InMemoryUndoStore();
        string? raisedCallId = null;
        store.Undone += (_, id) => raisedCallId = id;

        UndoRecord record = MakeRecord(callId: "c-42", created: [new UndoCreatedElement(10, "u10")]);
        store.Save(record);

        store.TryGet("c-42").Should().NotBeNull();
        store.TryGet("c-42")!.CanUndo.Should().BeTrue();

        DateTimeOffset now = DateTimeOffset.UtcNow;
        store.TryMarkUndone("c-42", "undo-1", now).Should().BeTrue();
        raisedCallId.Should().Be("c-42");

        UndoRecord updated = store.TryGet("c-42")!;
        updated.IsUndone.Should().BeTrue();
        updated.UndoneByCallId.Should().Be("undo-1");
        updated.CanUndo.Should().BeFalse();

        // Second attempt returns false.
        store.TryMarkUndone("c-42", "undo-2", now).Should().BeFalse();
    }
}
