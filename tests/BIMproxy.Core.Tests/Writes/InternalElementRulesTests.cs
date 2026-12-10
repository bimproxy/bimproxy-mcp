// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using System.Linq;
using BIMproxy.Contracts.Model;
using BIMproxy.Core.Writes;

namespace BIMproxy.Core.Tests.Writes;

public sealed class InternalElementRulesTests
{
    [Theory]
    [InlineData("Element")]
    [InlineData("DataStorage")]
    [InlineData("SketchPlane")]
    public void A_plain_data_element_without_category_is_internal(string className) =>
        InternalElementRules.IsInternal(hasCategory: false, className).Should().BeTrue();

    [Theory]
    [InlineData("Wall")]
    [InlineData("Level")]
    [InlineData("Material")]
    [InlineData("GlobalParameter")]
    [InlineData("ParameterElement")]
    [InlineData("FillPatternElement")]
    [InlineData("Phase")]
    [InlineData(null)]
    [InlineData("")]
    public void A_specific_class_without_category_is_a_real_change(string? className) =>
        InternalElementRules.IsInternal(hasCategory: false, className).Should().BeFalse();

    [Theory]
    [InlineData("Element")]
    [InlineData("DataStorage")]
    [InlineData("Wall")]
    public void An_element_with_a_category_is_never_internal(string className) =>
        InternalElementRules.IsInternal(hasCategory: true, className).Should().BeFalse();

    [Fact]
    public void One_wall_and_two_internal_elements_count_as_one_element_in_the_pending_set()
    {
        // What PendingChangesRecorder adds: only the ids of the filtered snapshot.
        var log = new WriteChangeLog();
        log.ApplyDocumentChanges(
            [new ElementRef(155415, "u-wall")],
            [new ElementRef(441, "u-441"), new ElementRef(155403, "u-403")],
            [],
            new HashSet<long> { 441, 155403 });
        WriteChangeSnapshot snapshot = log.Snapshot();
        List<string> ids = [.. snapshot.Created.Select(e => e.UniqueId), .. snapshot.Modified.Select(e => e.UniqueId)];

        var set = new PendingChanges();
        set.Add("doc", "g", new PendingEntry("call-1", "create_wall", true, false, ids));

        PendingChangesState state = set.GetState("doc");
        state.ActionCount.Should().Be(1);
        state.ElementCount.Should().Be(1, "the pill says 1 AI change");
        snapshot.Modified.Should().BeEmpty();
    }
}
