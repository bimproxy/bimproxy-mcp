// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Privacy;
using BIMproxy.Core.Writes;

namespace BIMproxy.Core.Tests.Writes;

public sealed class FailureClassifierTests
{
    private static readonly Guid AllowedDuplicateId = new("11111111-1111-1111-1111-111111111111");
    private static readonly Guid AllowedOffAxisId = new("22222222-2222-2222-2222-222222222222");
    private static readonly Guid UnknownId = new("99999999-9999-9999-9999-999999999999");

    [Fact]
    public void Allow_listed_warning_is_deleted_and_warned()
    {
        var classifier = new FailureClassifier([AllowedDuplicateId, AllowedOffAxisId]);

        classifier.Classify(AllowedDuplicateId, isWarning: true).Should().Be(FailureAction.DeleteAndWarn);
        classifier.Classify(AllowedOffAxisId, isWarning: true).Should().Be(FailureAction.DeleteAndWarn);
    }

    [Fact]
    public void Allow_listed_id_with_error_severity_still_rolls_back()
    {
        var classifier = new FailureClassifier([AllowedDuplicateId]);

        classifier.Classify(AllowedDuplicateId, isWarning: false).Should().Be(FailureAction.RollBackAndFail);
    }

    [Fact]
    public void Non_allow_listed_warning_and_error_both_roll_back()
    {
        var classifier = new FailureClassifier([AllowedDuplicateId]);

        classifier.Classify(UnknownId, isWarning: true).Should().Be(FailureAction.RollBackAndFail);
        classifier.Classify(UnknownId, isWarning: false).Should().Be(FailureAction.RollBackAndFail);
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
