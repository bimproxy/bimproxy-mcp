// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools.Elements;
using BIMproxy.Core.Writes;

namespace BIMproxy.Core.Tests.Writes;

public sealed class WriteResultLimitsTests
{
    private static List<ElementRef> Refs(int n) => [.. Enumerable.Range(1, n).Select(i => new ElementRef(i, "u" + i))];

    [Theory]
    [InlineData(0, 0, null)]
    [InlineData(99, 99, null)]
    [InlineData(100, 100, null)]
    [InlineData(101, 100, 101)]
    [InlineData(1500, 100, 1500)]
    public void Lists_are_cut_at_one_hundred_with_the_total_only_when_cut(int count, int kept, int? total)
    {
        List<ElementRef> all = Refs(count);
        List<DeletedElement> deleted = [.. all.Select(r => new DeletedElement(r.Id))];

        CutLists cut = WriteResultLimits.Cut(all, all, deleted);

        cut.Created.Should().HaveCount(kept);
        cut.Modified.Should().HaveCount(kept);
        cut.Deleted.Should().HaveCount(kept);
        cut.CreatedTotal.Should().Be(total);
        cut.ModifiedTotal.Should().Be(total);
        cut.DeletedTotal.Should().Be(total);
        cut.Created.Select(r => r.Id).Should().Equal(all.Take(kept).Select(r => r.Id));
    }

    [Fact]
    public void Each_list_is_cut_on_its_own()
    {
        CutLists cut = WriteResultLimits.Cut(Refs(250), Refs(3), []);

        cut.Created.Should().HaveCount(100);
        cut.CreatedTotal.Should().Be(250);
        cut.Modified.Should().HaveCount(3);
        cut.ModifiedTotal.Should().BeNull();
        cut.DeletedTotal.Should().BeNull();
    }

    [Fact]
    public void A_batch_step_list_is_cut_at_twenty()
    {
        CutLists cut = WriteResultLimits.Cut(Refs(158), Refs(20), [], WriteResult.MaxListedPerStep);

        cut.Created.Should().HaveCount(20);
        cut.CreatedTotal.Should().Be(158);
        cut.ModifiedTotal.Should().BeNull();
    }

    [Fact]
    public void A_change_repeated_on_many_elements_is_listed_three_times_and_distinct_changes_all()
    {
        ParameterData glazed = ParameterData.FromElement(new ElementRef(5290, "g"));
        ParameterData empty = ParameterData.FromElement(new ElementRef(155405, "e"));
        List<ValueChange> changes = [.. Enumerable.Range(1, 80).Select(i => new ValueChange(i, "type", glazed, empty))];
        changes.Add(new ValueChange(100, "wallType", glazed, empty));
        changes.Add(new ValueChange(101, "type", empty, glazed));

        IReadOnlyList<ValueChange> kept = WriteResultLimits.CutChanges(changes);

        kept.Select(c => c.ElementId).Should().Equal(1, 2, 3, 100, 101);
        changes.Should().HaveCount(82);
    }

    [Fact]
    public void Changes_that_never_repeat_more_than_three_times_are_returned_as_they_are()
    {
        List<ValueChange> changes = [.. Enumerable.Range(1, 30).Select(i => new ValueChange(i, "Mark", null, ParameterData.FromInteger(i)))];

        WriteResultLimits.CutChanges(changes).Should().BeSameAs(changes);
    }

    [Fact]
    public void The_input_lists_are_not_modified_so_references_between_batch_steps_still_see_them()
    {
        List<ElementRef> all = Refs(150);

        _ = WriteResultLimits.Cut(all, [], []);

        all.Should().HaveCount(150);
        all[149].Id.Should().Be(150);
    }

    [Fact]
    public void A_write_on_1500_elements_stays_far_under_the_response_cap_once_cut()
    {
        // A Revit UniqueId is 45 characters (a GUID and an 8-digit episode id).
        List<ElementRef> all = [.. Enumerable.Range(1, 1500).Select(i => new ElementRef(1_000_000 + i, "0b6c1f2e-4a7d-4c1e-9f3a-2d5e8b7a1c90-" + i.ToString("x8", System.Globalization.CultureInfo.InvariantCulture)))];
        static long Size(IReadOnlyList<ElementRef> created, IReadOnlyList<ElementRef> modified) => JsonSerializer.Serialize(
            new ToolResponse<WriteResult<DeleteElementsResult>>(
                new WriteResult<DeleteElementsResult>(new DeleteElementsResult([], 0), false, "s", created, modified, [], [], 0, UndoAvailability.ForCall("c")),
                null,
                null,
                null,
                [],
                []),
            ContractsJsonContext.Default.ToolResponseWriteResultDeleteElementsResult).Length;

        long before = Size(all, all);
        CutLists cut = WriteResultLimits.Cut(all, all, []);
        long after = Size(cut.Created, cut.Modified);

        before.Should().BeGreaterThan(BimproxyLimits.Default.MaxResponseChars);
        after.Should().BeLessThan(BimproxyLimits.Default.MaxResponseChars / 5);
    }
    [Fact]
    public void A_batch_reference_beyond_the_100th_element_of_a_step_still_resolves()
    {
        // The step result a batch keeps is built from the snapshot, never from the cut response (RevitWriteHandler, batch step).
        string created = string.Join(",", Enumerable.Range(1, 150).Select(i => "{\"id\":" + (1000 + i) + ",\"uniqueId\":\"u" + i + "\"}"));
        using JsonDocument step = JsonDocument.Parse("{\"created\":[" + created + "],\"modified\":[],\"deleted\":[]}");
        var args = new Dictionary<string, JsonElement>
        {
            ["id"] = JsonDocument.Parse("\"$1.created[149].id\"").RootElement.Clone(),
        };

        JsonElement resolved = BatchReferenceResolver.ResolveArguments(2, "set_parameters", args, [step.RootElement]);

        resolved.GetProperty("id").GetInt64().Should().Be(1150);
    }
}
