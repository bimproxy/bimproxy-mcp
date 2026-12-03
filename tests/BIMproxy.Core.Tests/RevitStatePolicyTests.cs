// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Requests;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Tools;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Execution;

namespace BIMproxy.Core.Tests;

public sealed class RevitStatePolicyTests
{
    private static ToolDescriptor MakeDescriptor(
        RiskLevel risk = RiskLevel.Read,
        DocumentKinds documentKinds = DocumentKinds.Project) =>
        new(
            name: "test_tool",
            version: 1,
            toolset: Toolsets.Core,
            risk: risk,
            title: "Test tool",
            description: "Test tool descriptor used by RevitStatePolicy unit tests to verify guard decisions and error mappings.",
            requestType: typeof(DocumentRequest),
            resultType: typeof(object),
            modelFields: Array.Empty<ModelField>(),
            typicalResponseSize: "small",
            documentKinds: documentKinds);

    [Fact]
    public void Tracker_starts_idle_and_records_and_clears_dialog()
    {
        var tracker = new RevitStateTracker();

        tracker.HasActiveDialog.Should().BeFalse();
        tracker.Snapshot().Should().Be(RevitStateSnapshot.Idle);

        tracker.RecordDialog("Dialog_Revit_Options");
        tracker.HasActiveDialog.Should().BeTrue();
        tracker.Snapshot().ActiveDialogId.Should().Be("Dialog_Revit_Options");

        tracker.RecordDialog("TaskDialog_Unsaved_Changes");
        tracker.Snapshot().ActiveDialogId.Should().Be("TaskDialog_Unsaved_Changes");

        tracker.ClearDialog();
        tracker.HasActiveDialog.Should().BeFalse();
        tracker.Snapshot().ActiveDialogId.Should().BeNull();
    }

    [Theory]
    [InlineData(null, "MessageBox", "MessageBox")]
    [InlineData("", "TaskDialog", "TaskDialog")]
    [InlineData("   ", "UnknownDialog", "UnknownDialog")]
    [InlineData("  Dialog_Id\r\n\t123  ", "UnknownDialog", "Dialog_Id123")]
    public void Tracker_sanitizes_dialog_identifiers_and_uses_technical_fallback(string? raw, string fallback, string expected)
    {
        var tracker = new RevitStateTracker();

        tracker.RecordDialog(raw, fallback);

        tracker.Snapshot().ActiveDialogId.Should().Be(expected);
    }

    [Fact]
    public void Tracker_bounds_overlong_dialog_identifiers()
    {
        string overlong = new('D', 300);

        string sanitized = RevitStateTracker.SanitizeTechnicalId(overlong, "UnknownDialog");

        sanitized.Should().HaveLength(128);
    }

    [Fact]
    public void Tracker_reference_counts_synchronizing_documents_and_clears_on_close()
    {
        var tracker = new RevitStateTracker();

        tracker.BeginSynchronizing("doc-a");
        tracker.BeginSynchronizing("doc-a");
        tracker.BeginSynchronizing("doc-b");

        tracker.IsDocumentSynchronizing("doc-a").Should().BeTrue();
        tracker.IsDocumentSynchronizing("doc-b").Should().BeTrue();
        tracker.IsDocumentSynchronizing("doc-c").Should().BeFalse();
        tracker.Snapshot().SynchronizingDocumentIds.Should().Equal("doc-a", "doc-b");

        tracker.EndSynchronizing("doc-a");
        tracker.IsDocumentSynchronizing("doc-a").Should().BeTrue("one overlapping sync is still active");

        tracker.EndSynchronizing("doc-a");
        tracker.IsDocumentSynchronizing("doc-a").Should().BeFalse();

        // Unknown document end is a safe no-op.
        tracker.EndSynchronizing("doc-missing");

        // Closing clears unconditionally even with stacked counts.
        tracker.BeginSynchronizing("doc-b");
        tracker.ClearDocument("doc-b");
        tracker.IsDocumentSynchronizing("doc-b").Should().BeFalse();
        tracker.Snapshot().IsAnyDocumentSynchronizing.Should().BeFalse();
    }

    [Fact]
    public async Task Tracker_is_thread_safe_under_concurrent_updates_and_snapshots()
    {
        var tracker = new RevitStateTracker();
        var tasks = new List<Task>();
        for (int i = 0; i < 8; i++)
        {
            int worker = i;
            tasks.Add(Task.Run(() =>
            {
                for (int step = 0; step < 200; step++)
                {
                    string docId = "doc-" + (worker % 3);
                    tracker.RecordDialog("Dialog_" + worker);
                    tracker.BeginSynchronizing(docId);
                    _ = tracker.Snapshot();
                    tracker.EndSynchronizing(docId);
                    tracker.ClearDialog();
                }
            }, TestContext.Current.CancellationToken));
        }

        await Task.WhenAll(tasks);
        tracker.Snapshot().IsAnyDocumentSynchronizing.Should().BeFalse();
        tracker.HasActiveDialog.Should().BeFalse();
    }

    [Fact]
    public void Waiting_cause_prefers_dialog_then_sync_then_busy()
    {
        RevitStatePolicy.DescribeWaitingCause(RevitStateSnapshot.Idle)
            .Should().Be(RevitStatePolicy.DefaultBusyCause);

        RevitStatePolicy.DescribeWaitingCause(new RevitStateSnapshot(null, ["doc-1"]))
            .Should().Be(RevitStatePolicy.SynchronizingCause);

        RevitStatePolicy.DescribeWaitingCause(new RevitStateSnapshot("Dialog_Revit_Options", ["doc-1"]))
            .Should().Be("Dialog_Revit_Options");
    }

    [Fact]
    public void Queue_timeout_maps_open_dialog_to_revit_dialog_open_with_exact_hint()
    {
        var state = new RevitStateSnapshot("Dialog_Revit_Options", Array.Empty<string>());

        BimproxyException error = RevitStatePolicy.CreateQueueTimeoutError(state);

        error.Code.Should().Be(ErrorCodes.RevitDialogOpen);
        error.Hint.Should().Be("A Revit dialog is open (Dialog_Revit_Options). Ask the user to close it, then retry.");
        error.Details.Should().ContainKey("dialogId");
        error.Details!["dialogId"].Value.Should().Be("Dialog_Revit_Options");
        error.Details["dialogId"].Class.Should().Be(DataClass.Technical);
    }

    [Fact]
    public void Queue_timeout_maps_synchronizing_and_idle_states()
    {
        BimproxyException syncError = RevitStatePolicy.CreateQueueTimeoutError(new RevitStateSnapshot(null, ["doc-1"]));
        syncError.Code.Should().Be(ErrorCodes.DocumentSynchronizing);
        syncError.Hint.Should().Contain("synchronizing");

        BimproxyException busyError = RevitStatePolicy.CreateQueueTimeoutError(RevitStateSnapshot.Idle, "Revit refused.");
        busyError.Code.Should().Be(ErrorCodes.RevitBusy);
        busyError.Message.Should().Be("Revit refused.");
        busyError.Hint.Should().Contain("dialog");
    }

    [Fact]
    public void Guard_allows_valid_project_and_family_documents()
    {
        var project = new DocumentStateSnapshot("doc-p", IsFamilyDocument: false, IsReadOnly: false, ActiveEditMode: null, IsSynchronizing: false);
        var family = new DocumentStateSnapshot("doc-f", IsFamilyDocument: true, IsReadOnly: false, ActiveEditMode: null, IsSynchronizing: false);

        RevitStatePolicy.ValidateDocument(project, MakeDescriptor(RiskLevel.Read, DocumentKinds.Project)).Should().BeNull();
        RevitStatePolicy.ValidateDocument(project, MakeDescriptor(RiskLevel.Write, DocumentKinds.Project)).Should().BeNull();
        RevitStatePolicy.ValidateDocument(family, MakeDescriptor(RiskLevel.Read, DocumentKinds.Family)).Should().BeNull();
        RevitStatePolicy.ValidateDocument(family, MakeDescriptor(RiskLevel.Read, DocumentKinds.Any)).Should().BeNull();
        RevitStatePolicy.ValidateDocument(project, MakeDescriptor(RiskLevel.Read, DocumentKinds.Any)).Should().BeNull();
    }

    [Fact]
    public void Guard_refuses_family_document_for_project_only_tool()
    {
        var family = new DocumentStateSnapshot("doc-f", IsFamilyDocument: true, IsReadOnly: false, ActiveEditMode: null, IsSynchronizing: false);

        BimproxyException? error = RevitStatePolicy.ValidateDocument(family, MakeDescriptor(RiskLevel.Read, DocumentKinds.Project));

        error.Should().NotBeNull();
        error!.Code.Should().Be(ErrorCodes.WrongDocumentKind);
        error.Hint.Should().Contain("family").And.Contain("project");
        error.Details!["actual"].Value.Should().Be("family");
        error.Details["expected"].Value.Should().Be("project");
    }

    [Fact]
    public void Guard_refuses_project_document_for_family_only_tool()
    {
        var project = new DocumentStateSnapshot("doc-p", IsFamilyDocument: false, IsReadOnly: false, ActiveEditMode: null, IsSynchronizing: false);

        BimproxyException? error = RevitStatePolicy.ValidateDocument(project, MakeDescriptor(RiskLevel.Read, DocumentKinds.Family));

        error.Should().NotBeNull();
        error!.Code.Should().Be(ErrorCodes.WrongDocumentKind);
        error.Details!["actual"].Value.Should().Be("project");
        error.Details["expected"].Value.Should().Be("family");
    }

    [Theory]
    [InlineData(RiskLevel.Read, false)]
    [InlineData(RiskLevel.View, true)]
    [InlineData(RiskLevel.Write, true)]
    [InlineData(RiskLevel.Destructive, true)]
    [InlineData(RiskLevel.Script, true)]
    public void Guard_allows_read_tools_on_read_only_document_and_refuses_non_read_tools(RiskLevel risk, bool shouldRefuse)
    {
        var readOnlyProject = new DocumentStateSnapshot("doc-ro", IsFamilyDocument: false, IsReadOnly: true, ActiveEditMode: null, IsSynchronizing: false);

        BimproxyException? error = RevitStatePolicy.ValidateDocument(readOnlyProject, MakeDescriptor(risk, DocumentKinds.Project));

        if (shouldRefuse)
        {
            error.Should().NotBeNull();
            error!.Code.Should().Be(ErrorCodes.DocumentReadOnly);
        }
        else
        {
            error.Should().BeNull();
        }
    }

    [Theory]
    [InlineData(RiskLevel.Write)]
    [InlineData(RiskLevel.Destructive)]
    public void Session_tools_may_run_while_the_active_document_is_read_only(RiskLevel risk)
    {
        var readOnlyProject = new DocumentStateSnapshot("doc-ro", IsFamilyDocument: false, IsReadOnly: true, ActiveEditMode: null, IsSynchronizing: false);
        var editingReadOnly = new DocumentStateSnapshot("doc-ro", IsFamilyDocument: false, IsReadOnly: true, ActiveEditMode: "Sketch", IsSynchronizing: false);
        var syncing = new DocumentStateSnapshot("doc-ro", IsFamilyDocument: false, IsReadOnly: true, ActiveEditMode: null, IsSynchronizing: true);
        ToolDescriptor descriptor = MakeDescriptor(risk, DocumentKinds.Project);

        RevitStatePolicy.ValidateDocument(readOnlyProject, descriptor, ignoreReadOnly: true).Should().BeNull();
        RevitStatePolicy.ValidateDocument(editingReadOnly, descriptor, ignoreReadOnly: true)!.Code.Should().Be(ErrorCodes.RevitEditMode);
        RevitStatePolicy.ValidateDocument(syncing, descriptor, ignoreReadOnly: true)!.Code.Should().Be(ErrorCodes.DocumentSynchronizing);
    }

    [Fact]
    public void Guard_refuses_document_in_edit_mode()
    {
        var editing = new DocumentStateSnapshot("doc-e", IsFamilyDocument: false, IsReadOnly: false, ActiveEditMode: "Sketch", IsSynchronizing: false);

        Action act = () => RevitStatePolicy.EnsureDocumentReady(editing, MakeDescriptor(RiskLevel.Read, DocumentKinds.Project));

        BimproxyException ex = act.Should().Throw<BimproxyException>().Which;
        ex.Code.Should().Be(ErrorCodes.RevitEditMode);
        ex.Hint.Should().Contain("Sketch");
        ex.Details!["editMode"].Value.Should().Be("Sketch");
        ex.Details["editMode"].Class.Should().Be(DataClass.Technical);
    }

    [Fact]
    public void Guard_refuses_synchronizing_document_before_other_checks()
    {
        var syncingFamily = new DocumentStateSnapshot("doc-s", IsFamilyDocument: true, IsReadOnly: true, ActiveEditMode: "Group", IsSynchronizing: true);

        BimproxyException? error = RevitStatePolicy.ValidateDocument(syncingFamily, MakeDescriptor(RiskLevel.Write, DocumentKinds.Project));

        error.Should().NotBeNull();
        error!.Code.Should().Be(ErrorCodes.DocumentSynchronizing);
    }
}
