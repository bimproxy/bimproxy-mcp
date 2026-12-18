// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Tools.Phases;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Phases;

namespace BIMproxy.Core.Tests.Phases;

public sealed class PhaseFilterPlannerTests
{
    private static readonly PhaseFilterState ShowAll = new("Show All", ["by_category", "overridden", "overridden", "overridden"]);
    private static readonly PhaseFilterState ShowNew = new("Show New", ["by_category", "not_displayed", "not_displayed", "not_displayed"]);

    [Fact]
    public void A_creation_keeps_the_revit_defaults_for_the_statuses_it_leaves_out()
    {
        IReadOnlyList<PlannedPhaseFilterOperation> planned = PhaseFilterPlanner.Plan(
            [new PhaseFilterOperation { Op = "create", Name = " Demolition only ", Presentation = new PhaseFilterPresentationSpec { New = "not_displayed", Demolished = "by_category" } }],
            [ShowAll]);

        PlannedPhaseFilterOperation create = planned.Single();
        create.Outcome.Should().Be(PhaseFilterPlanner.Created);
        create.Name.Should().Be("Demolition only");
        create.Changes.Should().Equal("not_displayed", null, "by_category", null);
    }

    [Fact]
    public void An_update_keeps_only_the_values_that_change_and_a_later_operation_sees_the_new_name()
    {
        IReadOnlyList<PlannedPhaseFilterOperation> planned = PhaseFilterPlanner.Plan(
            [
                new PhaseFilterOperation { Op = "update", Name = "show new", NewName = "New only", Presentation = new PhaseFilterPresentationSpec { New = "by_category", Temporary = "overridden" } },
                new PhaseFilterOperation { Op = "update", Name = "New only", Presentation = new PhaseFilterPresentationSpec { Existing = "not_displayed" } },
            ],
            [ShowAll, ShowNew]);

        planned[0].Name.Should().Be("Show New");
        planned[0].NewName.Should().Be("New only");
        planned[0].Changes.Should().Equal(null, null, null, "overridden");
        planned[0].Outcome.Should().Be(PhaseFilterPlanner.Updated);
        planned[1].Name.Should().Be("New only");
        planned[1].Outcome.Should().Be(PhaseFilterPlanner.Unchanged);
    }

    [Fact]
    public void A_filter_created_earlier_in_the_request_can_be_updated()
    {
        IReadOnlyList<PlannedPhaseFilterOperation> planned = PhaseFilterPlanner.Plan(
            [
                new PhaseFilterOperation { Op = "create", Name = "Existing grey" },
                new PhaseFilterOperation { Op = "update", Name = "Existing grey", Presentation = new PhaseFilterPresentationSpec { New = "by_category", Existing = "not_displayed" } },
            ],
            []);

        planned[1].Outcome.Should().Be(PhaseFilterPlanner.Updated);
        planned[1].Changes.Should().Equal(null, "not_displayed", null, null);
    }

    [Fact]
    public void A_case_only_rename_is_allowed_and_renaming_to_the_same_name_changes_nothing()
    {
        IReadOnlyList<PlannedPhaseFilterOperation> planned = PhaseFilterPlanner.Plan(
            [
                new PhaseFilterOperation { Op = "update", Name = "Show All", NewName = "SHOW ALL" },
                new PhaseFilterOperation { Op = "update", Name = "Show New", NewName = "Show New" },
            ],
            [ShowAll, ShowNew]);

        planned[0].NewName.Should().Be("SHOW ALL");
        planned[0].Outcome.Should().Be(PhaseFilterPlanner.Updated);
        planned[1].NewName.Should().BeNull();
        planned[1].Outcome.Should().Be(PhaseFilterPlanner.Unchanged);
    }

    [Theory]
    [InlineData("create", "Show all", null, null, "name_in_use")]
    [InlineData("create", "Plan", "Other", null, "unused_argument")]
    [InlineData("update", "Missing", null, "by_category", "not_found")]
    [InlineData("update", "Show All", null, null, "nothing_to_change")]
    [InlineData("update", "Show All", "Show New", null, "name_in_use")]
    [InlineData("update", "Show All", "Bad:name", null, "invalid_name")]
    [InlineData("create", "   ", null, null, "invalid_name")]
    [InlineData("create", "Plan", null, "hidden", "invalid_value")]
    [InlineData("delete", "Show All", null, null, "invalid_value")]
    public void Invalid_operations_are_refused_with_their_index_and_reason(string op, string name, string? newName, string? presentation, string reason)
    {
        var operation = new PhaseFilterOperation
        {
            Op = op,
            Name = name,
            NewName = newName,
            Presentation = presentation is null ? null : new PhaseFilterPresentationSpec { Demolished = presentation },
        };

        Action plan = () => PhaseFilterPlanner.Plan([new PhaseFilterOperation { Op = "create", Name = "First" }, operation], [ShowAll, ShowNew]);

        BimproxyException error = plan.Should().Throw<BimproxyException>().Which;
        error.Code.Should().Be(ErrorCodes.InvalidArguments);
        error.Message.Should().StartWith("Operation 1 ");
        error.Details!["reason"].Value.Should().Be(reason);
        error.Details["operationIndex"].Value.Should().Be("1");
    }

    [Fact]
    public void An_empty_presentation_and_an_empty_or_oversized_request_are_refused()
    {
        Action emptyPresentation = () => PhaseFilterPlanner.Plan(
            [new PhaseFilterOperation { Op = "update", Name = "Show All", Presentation = new PhaseFilterPresentationSpec() }],
            [ShowAll]);
        emptyPresentation.Should().Throw<BimproxyException>().Which.Details!["reason"].Value.Should().Be("invalid_value");

        Action none = () => PhaseFilterPlanner.Plan([], [ShowAll]);
        none.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.InvalidArguments);

        PhaseFilterOperation[] tooMany = [.. Enumerable.Range(0, 51).Select(i => new PhaseFilterOperation { Op = "create", Name = "F" + i })];
        Action oversized = () => PhaseFilterPlanner.Plan(tooMany, []);
        oversized.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.InvalidArguments);
    }

    [Fact]
    public void A_presentation_survives_the_undo_record_and_bad_text_decodes_to_nothing()
    {
        string encoded = PhaseFilterPlanner.Encode(ShowNew.Presentation);

        PhaseFilterPlanner.Decode(encoded).Should().Equal(ShowNew.Presentation);
        PhaseFilterPlanner.Decode(null).Should().BeNull();
        PhaseFilterPlanner.Decode("by_category,overridden").Should().BeNull();
        PhaseFilterPlanner.Decode("by_category,overridden,hidden,overridden").Should().BeNull();
    }
}
