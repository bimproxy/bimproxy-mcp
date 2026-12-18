// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Privacy;
using BIMproxy.Core.Writes;

namespace BIMproxy.Core.Tests.Writes;

public sealed class FailureClassifierTests
{
    private const string RoomsInRegion = "RoomFailures.RoomsInSameRegionRooms";
    private static readonly Guid RoomsInRegionId = new("11111111-1111-1111-1111-111111111111");
    private static readonly Guid UnknownId = new("99999999-9999-9999-9999-999999999999");

    private static readonly FailureNames Names = new(
    [
        new KeyValuePair<Guid, string>(RoomsInRegionId, RoomsInRegion),
        new KeyValuePair<Guid, string>(new Guid("22222222-2222-2222-2222-222222222222"), "OverlapFailures.WallsOverlap"),
        new KeyValuePair<Guid, string>(new Guid("33333333-3333-3333-3333-333333333333"), "InaccurateFailures.InaccurateWall"),
        new KeyValuePair<Guid, string>(new Guid("44444444-4444-4444-4444-444444444444"), "RoomFailures.RoomNotEnclosed"),
    ]);

    [Fact]
    public void A_warning_is_kept_by_default_whatever_its_name()
    {
        FailurePolicy policy = FailurePolicy.Create(null, null, Names);

        FailureClassifier.Classify(isWarning: true, RoomsInRegion, policy).Should().Be(FailureAction.KeepWarning);
        FailureClassifier.Classify(isWarning: true, null, policy).Should().Be(FailureAction.KeepWarning);
    }

    [Fact]
    public void A_warning_rolls_back_with_rollback_unless_its_name_is_accepted()
    {
        FailurePolicy strict = FailurePolicy.Create("rollback", null, Names);
        FailurePolicy accepting = FailurePolicy.Create("rollback", ["roomfailures.roomsinsameregionrooms"], Names);

        FailureClassifier.Classify(true, RoomsInRegion, strict).Should().Be(FailureAction.RollBackAndFail);
        FailureClassifier.Classify(true, null, strict).Should().Be(FailureAction.RollBackAndFail);
        FailureClassifier.Classify(true, RoomsInRegion, accepting).Should().Be(FailureAction.KeepWarning);
        FailureClassifier.Classify(true, "OverlapFailures.WallsOverlap", accepting).Should().Be(FailureAction.RollBackAndFail);
    }

    [Fact]
    public void An_error_rolls_back_in_every_mode()
    {
        FailureClassifier.Classify(false, RoomsInRegion, FailurePolicy.KeepAll).Should().Be(FailureAction.RollBackAndFail);
        FailureClassifier.Classify(false, RoomsInRegion, FailurePolicy.Create("rollback", [RoomsInRegion], Names)).Should().Be(FailureAction.RollBackAndFail);
    }

    [Fact]
    public void An_unknown_name_is_invalid_arguments_with_the_three_closest_names()
    {
        Action act = () => FailurePolicy.Create("rollback", ["RoomFailures.RoomsInSameRegion"], Names);

        BimproxyException ex = act.Should().Throw<BimproxyException>().Which;
        ex.Code.Should().Be(ErrorCodes.InvalidArguments);
        ex.Hint.Should().Contain(RoomsInRegion);
        ex.Hint!.Split(',').Length.Should().Be(3);
    }

    [Theory]
    [InlineData("loud")]
    public void An_unknown_on_warning_value_is_invalid_arguments(string value)
    {
        Action act = () => FailurePolicy.Create(value, null, Names);

        act.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.InvalidArguments);
    }

    [Fact]
    public void Accept_warnings_takes_one_to_twenty_names()
    {
        Action empty = () => FailurePolicy.Create("rollback", [], Names);
        Action many = () => FailurePolicy.Create("rollback", Enumerable.Repeat(RoomsInRegion, 21).ToArray(), Names);

        empty.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.InvalidArguments);
        many.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.InvalidArguments);
    }

    [Fact]
    public void The_name_table_finds_a_name_by_guid_and_leaves_a_foreign_failure_without_one()
    {
        Names.NameOf(RoomsInRegionId).Should().Be(RoomsInRegion);
        Names.NameOf(UnknownId).Should().BeNull();
        Names.Count.Should().Be(4);
        new FailureNames([new KeyValuePair<Guid, string>(RoomsInRegionId, "A.B"), new KeyValuePair<Guid, string>(RoomsInRegionId, "C.D")])
            .NameOf(RoomsInRegionId).Should().Be("A.B");
    }

    [Fact]
    public void A_warning_that_rolled_back_names_itself_and_how_to_keep_it()
    {
        var record = new RevitFailureRecord(RoomsInRegionId, "Warning", "Several rooms.", [5L], RoomsInRegion);

        BimproxyException ex = FailureClassifier.CreateBlockingException([record]);

        ex.Details!["failureName"].Value.Should().Be(RoomsInRegion);
        ex.Hint.Should().Contain("acceptWarnings");
    }

    [Fact]
    public void Blocking_failure_exception_carries_structured_details_filtered_by_egress()
    {
        var table = new AliasTable();
        _ = table.GetOrAdd("Canary Tower", Aliases.Project);
        var egress = new EgressFilter(PrivacyLevel.Protected, table);

        var record = new RevitFailureRecord(
            UnknownId,
            "Error",
            "Cannot join wall in Canary Tower.",
            [1001L, 1002L]);

        BimproxyException ex = FailureClassifier.CreateBlockingException([record]);

        ex.Code.Should().Be(ErrorCodes.RevitFailure);
        ex.Details.Should().NotBeNull();
        ex.Details!["description"].Class.Should().Be(DataClass.FreeText);
        ex.Details["elementIds"].Value.Should().Be("1001, 1002");

        string json = egress.Failure(ex, "call-1").Content[0].Text!;
        json.Should().Contain("revit_failure");
        json.Should().Contain("PROJECT_1");
        json.Should().NotContain("Canary Tower");
    }

    [Fact]
    public void Technical_warning_description_is_filtered_by_egress_and_includes_element_ids()
    {
        var table = new AliasTable();
        _ = table.GetOrAdd("Canary Tower", Aliases.Project);
        var egress = new EgressFilter(PrivacyLevel.Protected, table);

        string filtered = egress.FilterTechnicalText("Highlighted walls overlap in Canary Tower.");
        string formatted = FailureClassifier.FormatWarningMessage(filtered, [401L, 402L]);

        formatted.Should().Contain("PROJECT_1");
        formatted.Should().NotContain("Canary Tower");
        formatted.Should().Contain("(elements: 401, 402)");
    }

    [Fact]
    public void Empty_blocking_list_still_produces_revit_failure_exception()
    {
        BimproxyException ex = FailureClassifier.CreateBlockingException(Array.Empty<RevitFailureRecord>());
        ex.Code.Should().Be(ErrorCodes.RevitFailure);
        ex.Hint.Should().NotBeNullOrWhiteSpace();
    }
}
