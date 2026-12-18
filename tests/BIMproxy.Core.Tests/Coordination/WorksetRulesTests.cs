// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Linq;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Tools.Views;
using BIMproxy.Contracts.Tools.Worksets;
using BIMproxy.Core.Coordination;
using BIMproxy.Core.Errors;

namespace BIMproxy.Core.Tests.Coordination;

public sealed class WorksetRulesTests
{
    private static ManageWorksetsRequest Request(string operation, int? worksetId = null, string? name = null) =>
        new() { Operation = operation, WorksetId = worksetId, Name = name };

    private static void AssertInvalid(Action act, string messagePart) =>
        act.Should().Throw<BimproxyException>().Where(e => e.Code == ErrorCodes.InvalidArguments).Which.Message.Should().Contain(messagePart);

    [Fact]
    public void Create_needs_a_name_and_no_workset_id()
    {
        ManageWorksetsPlan plan = WorksetRules.CheckManageWorksets(Request(WorksetOperations.Create, name: "  Shell  "));

        plan.Should().Be(new ManageWorksetsPlan("create", null, "Shell"));
        AssertInvalid(() => WorksetRules.CheckManageWorksets(Request(WorksetOperations.Create)), "'name'");
        AssertInvalid(() => WorksetRules.CheckManageWorksets(Request(WorksetOperations.Create, 3, "Shell")), "'worksetId'");
    }

    [Fact]
    public void Rename_needs_a_workset_id_and_a_name()
    {
        WorksetRules.CheckManageWorksets(Request(WorksetOperations.Rename, 0, "Core")).Should().Be(new ManageWorksetsPlan("rename", 0, "Core"));
        AssertInvalid(() => WorksetRules.CheckManageWorksets(Request(WorksetOperations.Rename, name: "Core")), "'worksetId'");
        AssertInvalid(() => WorksetRules.CheckManageWorksets(Request(WorksetOperations.Rename, -1, "Core")), "'worksetId'");
        AssertInvalid(() => WorksetRules.CheckManageWorksets(Request(WorksetOperations.Rename, 4, " ")), "'name'");
    }

    [Theory]
    [InlineData("A{B")]
    [InlineData("A]B")]
    [InlineData("A|B")]
    [InlineData("A;B")]
    [InlineData("A<B")]
    [InlineData("A?B")]
    [InlineData("A`B")]
    [InlineData("A~B")]
    public void Names_with_characters_revit_refuses_are_refused(string name) =>
        AssertInvalid(() => WorksetRules.CheckName(name), "cannot contain");

    [Theory]
    [InlineData("synchronize")]
    [InlineData("sync_with_central")]
    [InlineData("relinquish")]
    [InlineData("reload_latest")]
    [InlineData("borrow")]
    [InlineData("checkout")]
    [InlineData("set_owner")]
    [InlineData("make_editable")]
    public void Team_actions_are_refused_with_their_own_message(string operation) =>
        AssertInvalid(() => WorksetRules.CheckManageWorksets(Request(operation, 1, "x")), "central_model");

    [Fact]
    public void An_unknown_operation_names_the_known_ones()
    {
        Action act = () => WorksetRules.CheckManageWorksets(Request("delete", 1));

        act.Should().Throw<BimproxyException>().Which.Hint.Should().Contain("'create' or 'rename'");
    }

    [Fact]
    public void Visibility_changes_keep_the_last_entry_of_a_workset()
    {
        WorksetVisibilityChange[] changes =
        [
            new() { WorksetId = 2, Visibility = WorksetVisibilities.Hidden },
            new() { WorksetId = 5, Visibility = WorksetVisibilities.Visible },
            new() { WorksetId = 2, Visibility = WorksetVisibilities.Global },
        ];

        WorksetRules.CheckVisibility(changes).Select(c => (c.WorksetId, c.Visibility)).Should().Equal((2, "global"), (5, "visible"));
        WorksetRules.CheckVisibility(null).Should().BeEmpty();
    }

    [Fact]
    public void Visibility_changes_are_checked()
    {
        AssertInvalid(() => WorksetRules.CheckVisibility([new() { WorksetId = 1, Visibility = "off" }]), "'off'");
        AssertInvalid(() => WorksetRules.CheckVisibility([new() { WorksetId = -1, Visibility = "hidden" }]), "id of a workset");
        AssertInvalid(
            () => WorksetRules.CheckVisibility(Enumerable.Range(0, WorksetRules.MaxVisibilityChanges + 1).Select(i => new WorksetVisibilityChange { WorksetId = i, Visibility = "hidden" }).ToArray()),
            "more than 50");
    }

    [Fact]
    public void A_workset_owned_by_another_user_is_refused_with_the_owner_as_person_data()
    {
        BimproxyException refusal = WorksetRules.OwnedByOther("alice");

        refusal.Code.Should().Be(ErrorCodes.ElementOwnedByOther);
        refusal.Details!["reason"].Value.Should().Be("workset_owned_by_other");
        refusal.Details["owner"].Class.Should().Be(DataClass.Person);
        WorksetRules.OwnedByOther(null).Details!.Should().NotContainKey("owner");
    }
}
