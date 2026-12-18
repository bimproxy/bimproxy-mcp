// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Tools.Elements;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Privacy;
using BIMproxy.Core.Writes;

namespace BIMproxy.Core.Tests.Writes;

public sealed class ElementOwnershipTests
{
    private static readonly Guid OwnedFailure = new("aaaaaaaa-0000-0000-0000-000000000001");
    private static readonly Guid StaleFailure = new("aaaaaaaa-0000-0000-0000-000000000002");
    private static readonly Guid OtherFailure = new("aaaaaaaa-0000-0000-0000-000000000003");

    private static ElementEditStatus Status(long id, OwnershipKind kind = OwnershipKind.NotOwned, string? owner = null, CentralUpdateKind update = CentralUpdateKind.Current) =>
        new(id, kind, owner, update);

    [Fact]
    public void Unowned_and_own_and_current_elements_are_editable()
    {
        ElementOwnership.Decide([]).Should().BeNull();
        ElementOwnership.Decide([Status(1), Status(2, OwnershipKind.OwnedByCurrentUser, "me")]).Should().BeNull();
    }

    [Fact]
    public void Statuses_have_the_names_get_element_returns()
    {
        ElementOwnership.CheckoutName(OwnershipKind.NotOwned).Should().Be(CheckoutStates.NotOwned);
        ElementOwnership.CheckoutName(OwnershipKind.OwnedByCurrentUser).Should().Be("owned_by_current_user");
        ElementOwnership.CheckoutName(OwnershipKind.OwnedByOtherUser).Should().Be("owned_by_other_user");
        ElementOwnership.CentralName(CentralUpdateKind.Current).Should().Be(CentralStates.Current);
        ElementOwnership.CentralName(CentralUpdateKind.UpdatedInCentral).Should().Be("updated_in_central");
        ElementOwnership.CentralName(CentralUpdateKind.DeletedInCentral).Should().Be("deleted_in_central");
    }

    [Fact]
    public void Element_owned_by_another_user_is_refused_with_its_owner()
    {
        OwnershipRefusal? refusal = ElementOwnership.Decide([Status(1), Status(7, OwnershipKind.OwnedByOtherUser, "alice")]);

        refusal.Should().NotBeNull();
        refusal!.Reason.Should().Be(OwnershipRefusalReason.OwnedByOther);
        refusal.ElementIds.Should().Equal(7L);
        refusal.Owner.Should().Be("alice");
        refusal.OtherOwnerCount.Should().Be(0);
    }

    [Theory]
    [InlineData(CentralUpdateKind.UpdatedInCentral)]
    [InlineData(CentralUpdateKind.DeletedInCentral)]
    public void Element_changed_or_deleted_in_central_is_out_of_date(CentralUpdateKind update)
    {
        OwnershipRefusal? refusal = ElementOwnership.Decide([Status(3, update: update)]);

        refusal!.Reason.Should().Be(OwnershipRefusalReason.OutOfDate);
        refusal.ElementIds.Should().Equal(3L);
        refusal.Owner.Should().BeNull();
    }

    [Fact]
    public void Owned_by_other_wins_over_out_of_date_and_lists_only_the_owned_ids()
    {
        OwnershipRefusal? refusal = ElementOwnership.Decide(
            [Status(1, update: CentralUpdateKind.UpdatedInCentral), Status(9, OwnershipKind.OwnedByOtherUser, "bob")]);

        refusal!.Reason.Should().Be(OwnershipRefusalReason.OwnedByOther);
        refusal.ElementIds.Should().Equal(9L);
    }

    [Fact]
    public void Several_owners_name_the_first_by_element_id_and_count_the_others()
    {
        OwnershipRefusal? refusal = ElementOwnership.Decide(
        [
            Status(30, OwnershipKind.OwnedByOtherUser, "carol"),
            Status(10, OwnershipKind.OwnedByOtherUser, "alice"),
            Status(20, OwnershipKind.OwnedByOtherUser, "bob"),
            Status(11, OwnershipKind.OwnedByOtherUser, "alice"),
        ]);

        refusal!.Owner.Should().Be("alice");
        refusal.OtherOwnerCount.Should().Be(2);
        refusal.ElementIds.Should().Equal(10L, 11L, 20L, 30L);
    }

    [Fact]
    public void Unknown_owner_name_is_left_out()
    {
        OwnershipRefusal? refusal = ElementOwnership.Decide([Status(4, OwnershipKind.OwnedByOtherUser, owner: null)]);

        refusal!.Owner.Should().BeNull();
        ElementOwnership.CreateException(refusal).Details!.Should().NotContainKey("owner");
    }

    [Fact]
    public void Exception_lists_at_most_twenty_ids_with_the_total_and_the_hint()
    {
        ElementEditStatus[] many = Enumerable.Range(1, 35).Select(i => Status(i, OwnershipKind.OwnedByOtherUser, "alice")).ToArray();

        BimproxyException ex = ElementOwnership.CreateException(ElementOwnership.Decide(many)!);

        ex.Code.Should().Be(ErrorCodes.ElementOwnedByOther);
        ex.Code.Should().Be("element_owned_by_other");
        ex.Hint.Should().Be(ElementOwnership.Hint).And.Contain("never synchronizes");
        ex.Details!["reason"].Value.Should().Be("owned_by_other");
        ex.Details["elementCount"].Value.Should().Be("35");
        ex.Details["elementIds"].Value.Split(',').Length.Should().Be(20);
        ex.Details["owner"].Value.Should().Be("alice");
        ex.Details["owner"].Class.Should().Be(DataClass.Person);
    }

    [Fact]
    public void Out_of_date_exception_has_its_reason()
    {
        BimproxyException ex = ElementOwnership.CreateException(ElementOwnership.Decide([Status(5, update: CentralUpdateKind.DeletedInCentral)])!);

        ex.Details!["reason"].Value.Should().Be("out_of_date");
    }

    [Fact]
    public void Owner_is_an_alias_at_the_protected_level()
    {
        BimproxyException ex = ElementOwnership.CreateException(ElementOwnership.Decide([Status(8, OwnershipKind.OwnedByOtherUser, "Alice Martin")])!);
        var egress = new EgressFilter(PrivacyLevel.Protected, new AliasTable());

        string json = egress.Failure(ex, "call-1").Content[0].Text!;

        json.Should().Contain("element_owned_by_other").And.Contain("PERSON").And.NotContain("Alice").And.NotContain("Martin");
    }

    [Fact]
    public void Revit_ownership_failure_becomes_the_same_error_with_the_ids_and_no_owner()
    {
        var failures = new[]
        {
            new RevitFailureRecord(OwnedFailure, "Error", "Can't edit the element until X relinquishes it", [12L, 13L]),
            new RevitFailureRecord(OtherFailure, "Error", "something else", [99L]),
        };

        BimproxyException ex = FailureClassifier.CreateBlockingException(failures, [OwnedFailure], [StaleFailure]);

        ex.Code.Should().Be(ErrorCodes.ElementOwnedByOther);
        ex.Details!["reason"].Value.Should().Be("owned_by_other");
        ex.Details["elementIds"].Value.Should().Be("12, 13");
        ex.Details.Should().NotContainKey("owner");
    }

    [Fact]
    public void Revit_out_of_date_failure_maps_to_out_of_date()
    {
        var failures = new[] { new RevitFailureRecord(StaleFailure, "Error", "Reload latest first", [5L]) };

        BimproxyException ex = FailureClassifier.CreateBlockingException(failures, [OwnedFailure], [StaleFailure]);

        ex.Code.Should().Be(ErrorCodes.ElementOwnedByOther);
        ex.Details!["reason"].Value.Should().Be("out_of_date");
    }

    [Fact]
    public void Other_blocking_failures_stay_revit_failure()
    {
        var failures = new[] { new RevitFailureRecord(OtherFailure, "Error", "boom", [1L]) };

        FailureClassifier.CreateBlockingException(failures, [OwnedFailure], [StaleFailure]).Code.Should().Be(ErrorCodes.RevitFailure);
    }

    [Fact]
    public void Product_code_never_synchronizes_reloads_relinquishes_or_checks_out()
    {
        // Only the DEBUG methods of the test fixture (Dev folder) and central_model (ADR 0038) may call these.
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "BIMproxy.slnx")))
        {
            dir = dir.Parent;
        }

        dir.Should().NotBeNull();
        var pattern = new Regex(@"\b(SynchronizeWithCentral|ReloadLatest|RelinquishOwnership|RelinquishAll|CheckoutElements|CheckoutWorksets)\s*\(");
        string sep = Path.DirectorySeparatorChar.ToString();
        string[] offenders = Directory.GetFiles(Path.Combine(dir!.FullName, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains(sep + "obj" + sep, StringComparison.Ordinal) && !f.Contains(sep + "bin" + sep, StringComparison.Ordinal))
            .Where(f => !f.Contains(sep + "Dev" + sep, StringComparison.Ordinal))
            .Where(f => !f.EndsWith(sep + "CentralModelHandler.cs", StringComparison.Ordinal))
            .Where(f => pattern.IsMatch(File.ReadAllText(f)))
            .ToArray();

        offenders.Should().BeEmpty();
    }
}
