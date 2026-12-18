// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using BIMproxy.Contracts.Responses;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Schedules;

namespace BIMproxy.Core.Tests.Schedules;

public sealed class ScheduleKindRulesTests
{
    [Theory]
    [InlineData(null, "OST_Doors", null, ScheduleKind.Regular)]
    [InlineData("regular", "Doors", null, ScheduleKind.Regular)]
    [InlineData("key", "OST_Rooms", null, ScheduleKind.Key)]
    [InlineData("materialTakeoff", "Walls", null, ScheduleKind.MaterialTakeoff)]
    [InlineData("sheetList", null, null, ScheduleKind.SheetList)]
    [InlineData("noteBlock", null, "Note symbol", ScheduleKind.NoteBlock)]
    [InlineData("revision", "", null, ScheduleKind.Revision)]
    public void Valid_combinations_parse(string? kind, string? category, string? family, ScheduleKind expected)
    {
        ScheduleKindRules.Validate(kind, category, family, hasFilters: false).Should().Be(expected);
    }

    [Theory]
    [InlineData("panel", "OST_Doors", null, "Unknown schedule kind")]
    [InlineData(null, null, null, "needs a 'category'")]
    [InlineData("key", " ", null, "needs a 'category'")]
    [InlineData("sheetList", "OST_Sheets", null, "takes no 'category'")]
    [InlineData("noteBlock", null, null, "needs a 'family'")]
    [InlineData("noteBlock", "OST_GenericAnnotation", "Note symbol", "takes no 'category'")]
    [InlineData("regular", "OST_Doors", "Door tag", "Only a note block")]
    public void Wrong_combinations_are_refused(string? kind, string? category, string? family, string message)
    {
        var act = () => ScheduleKindRules.Validate(kind, category, family, hasFilters: false);

        act.Should().Throw<BimproxyException>()
            .Where(e => e.Code == ErrorCodes.InvalidArguments && e.Message.Contains(message));
    }

    [Theory]
    [InlineData("key", "OST_Rooms", false)]
    [InlineData("revision", null, false)]
    [InlineData("materialTakeoff", "OST_Walls", true)]
    [InlineData("sheetList", null, true)]
    public void Key_and_revision_schedules_take_no_filters(string kind, string? category, bool accepted)
    {
        var act = () => ScheduleKindRules.Validate(kind, category, null, hasFilters: true);

        if (accepted)
        {
            act.Should().NotThrow();
        }
        else
        {
            act.Should().Throw<BimproxyException>().Where(e => e.Message.Contains("cannot be filtered"));
        }
    }

    [Fact]
    public void Only_element_kinds_take_a_category_and_a_phase()
    {
        ScheduleKindRules.TakesCategory(ScheduleKind.Key).Should().BeTrue();
        ScheduleKindRules.TakesCategory(ScheduleKind.SheetList).Should().BeFalse();
        ScheduleKindRules.HasPhase(ScheduleKind.MaterialTakeoff).Should().BeTrue();
        ScheduleKindRules.HasPhase(ScheduleKind.Key).Should().BeFalse();
        ScheduleKindRules.HasPhase(ScheduleKind.NoteBlock).Should().BeFalse();
    }
}
