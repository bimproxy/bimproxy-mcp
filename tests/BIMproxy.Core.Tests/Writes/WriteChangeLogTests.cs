// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Core.Writes;

namespace BIMproxy.Core.Tests.Writes;

public sealed class WriteChangeLogTests
{
    [Fact]
    public void Orders_created_modified_deleted_and_changes_deterministically()
    {
        var log = new WriteChangeLog();
        log.RecordCreated(new ElementRef(30, "u-30"));
        log.RecordCreated(new ElementRef(10, "u-10"));
        log.RecordModified(new ElementRef(25, "u-25"));
        log.RecordModified(new ElementRef(15, "u-15"));
        log.RecordDeleted(50);
        log.RecordDeleted(40);
        log.RecordChange(25, "z_field", ParameterData.FromInteger(1), ParameterData.FromInteger(2));
        log.RecordChange(25, "a_field", ParameterData.FromDouble(1.0), ParameterData.FromDouble(2.0));
        log.RecordChange(15, "name", ParameterData.FromText(new ModelText("A", false, DataClass.Technical)), ParameterData.FromText(new ModelText("B", false, DataClass.Technical)));

        WriteChangeSnapshot snapshot = log.Snapshot();

        snapshot.Created.Select(e => e.Id).Should().Equal(10L, 30L);
        snapshot.Modified.Select(e => e.Id).Should().Equal(15L, 25L);
        snapshot.Deleted.Select(e => e.Id).Should().Equal(40L, 50L);
        snapshot.TotalChanges.Should().Be(3);
        snapshot.Changes.Select(c => (c.ElementId, c.Field)).Should().Equal((15L, "name"), (25L, "a_field"), (25L, "z_field"));
    }

    [Fact]
    public void Merges_repeated_value_changes_on_same_element_and_field()
    {
        var log = new WriteChangeLog();
        ParameterData v0 = ParameterData.FromText(new ModelText("Original", false, DataClass.Technical));
        ParameterData v1 = ParameterData.FromText(new ModelText("Intermediate", false, DataClass.Technical));
        ParameterData v2 = ParameterData.FromText(new ModelText("Final", false, DataClass.Technical));

        log.RecordChange(101, "name", v0, v1);
        log.RecordChange(101, "name", v1, v2);

        WriteChangeSnapshot snapshot = log.Snapshot();

        snapshot.TotalChanges.Should().Be(1);
        snapshot.Changes.Should().ContainSingle();
        snapshot.Changes[0].Before.Should().Be(v0);
        snapshot.Changes[0].After.Should().Be(v2);
    }

    [Fact]
    public void Drops_net_no_op_value_change_when_merged_back_to_original()
    {
        var log = new WriteChangeLog();
        ParameterData v0 = ParameterData.FromInteger(1);
        ParameterData v1 = ParameterData.FromInteger(2);

        log.RecordChange(101, "count", v0, v1);
        log.RecordChange(101, "count", v1, v0);
        log.RecordChange(102, "same", v0, v0);

        WriteChangeSnapshot snapshot = log.Snapshot();

        snapshot.TotalChanges.Should().Be(0);
        snapshot.Changes.Should().BeEmpty();
    }

    [Fact]
    public void Merges_element_lifecycle_across_sub_transactions()
    {
        var log = new WriteChangeLog();

        // Created then modified -> stays Created.
        log.ApplyDocumentChanges(
            added: [new ElementRef(10, "u-10"), new ElementRef(11, "u-11")],
            modified: [new ElementRef(20, "u-20")],
            deleted: []);

        log.RecordChange(11, "name", null, ParameterData.FromText(new ModelText("Temp", false, DataClass.Technical)));

        // 10 modified -> stays Created; 11 deleted -> ephemeral net no-op (and its changes removed); 20 deleted -> Deleted.
        log.ApplyDocumentChanges(
            added: [],
            modified: [new ElementRef(10, "u-10")],
            deleted: [11, 20]);

        WriteChangeSnapshot snapshot = log.Snapshot();

        snapshot.Created.Select(e => e.Id).Should().Equal(10L);
        snapshot.Modified.Should().BeEmpty();
        snapshot.Deleted.Select(e => e.Id).Should().Equal(20L);
        snapshot.TotalChanges.Should().Be(0);
        snapshot.Changes.Should().BeEmpty();
    }

    [Fact]
    public void Caps_changes_at_200_and_reports_total_count()
    {
        var log = new WriteChangeLog();
        for (int i = 1; i <= 250; i++)
        {
            log.RecordChange(i, "offset", ParameterData.FromDouble(0.0), ParameterData.FromDouble(i));
        }

        WriteChangeSnapshot snapshot = log.Snapshot();

        snapshot.TotalChanges.Should().Be(250);
        snapshot.Changes.Should().HaveCount(WriteChangeLog.MaxChanges);
        snapshot.Changes[0].ElementId.Should().Be(1);
        snapshot.Changes[^1].ElementId.Should().Be(200);
    }

    [Fact]
    public void Rejects_invalid_arguments()
    {
        Action invalidCap = () => _ = new WriteChangeLog(0);
        invalidCap.Should().Throw<ArgumentOutOfRangeException>();

        var log = new WriteChangeLog();
        Action emptyField = () => log.RecordChange(1, " ", ParameterData.FromInteger(0), ParameterData.FromInteger(1));
        emptyField.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Internal_elements_are_not_listed_as_modified_or_deleted_but_internal_creations_are_kept_for_undo()
    {
        var log = new WriteChangeLog();

        // One wall (created), two internal elements Revit modifies, one internal element Revit creates.
        log.ApplyDocumentChanges(
            added: [new ElementRef(100, "u-100"), new ElementRef(300, "u-300")],
            modified: [new ElementRef(441, "u-441"), new ElementRef(442, "u-442"), new ElementRef(20, "u-20")],
            deleted: [],
            internalIds: new HashSet<long> { 300, 441, 442 });
        log.ApplyDocumentChanges(added: [], modified: [], deleted: [441, 300], internalIds: new HashSet<long>());

        WriteChangeSnapshot snapshot = log.Snapshot();

        snapshot.Created.Select(e => e.Id).Should().Equal(100L);
        snapshot.Modified.Select(e => e.Id).Should().Equal(20L);
        snapshot.Deleted.Should().BeEmpty("an internal element deleted later is not a deletion the user sees");
        snapshot.InternalCreated.Should().BeEmpty("300 was deleted again");
    }

    [Fact]
    public void An_internal_creation_stays_available_to_the_undo_record_but_is_not_listed()
    {
        var log = new WriteChangeLog();

        log.ApplyDocumentChanges([new ElementRef(100, "u-100"), new ElementRef(300, "u-300")], [], [], new HashSet<long> { 300 });

        WriteChangeSnapshot snapshot = log.Snapshot();
        snapshot.Created.Select(e => e.Id).Should().Equal(100L);
        snapshot.InternalCreated!.Select(e => e.Id).Should().Equal(300L);
    }

    [Fact]
    public void An_element_a_handler_recorded_on_purpose_is_never_filtered()
    {
        var log = new WriteChangeLog();

        // A material has no category but the tool recorded it: before or after the change feed sees it, it is listed.
        log.RecordModified(new ElementRef(500, "u-500"));
        log.ApplyDocumentChanges([], [new ElementRef(500, "u-500"), new ElementRef(501, "u-501")], [], new HashSet<long> { 500, 501 });
        log.ApplyDocumentChanges([], [new ElementRef(502, "u-502")], [], new HashSet<long> { 502 });
        log.RecordModified(new ElementRef(502, "u-502"));

        log.Snapshot().Modified.Select(e => e.Id).Should().Equal(500L, 502L);
    }
}
