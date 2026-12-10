// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Text.Json;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Revit.Verification;

namespace BIMproxy.Core.Tests.Verification;

// The guard of the write check wiring (src/BIMproxy.Revit/Verification/WriteCheckGuard.cs, compiled into this project).
// The same failure in Revit, through a real write, is WriteCheckInRevitTests.A_failing_probe_never_hurts_the_write.
public sealed class WriteCheckGuardTests
{
    [Fact]
    public void A_failing_probe_gives_a_report_that_says_probe_failed_and_never_throws()
    {
        WriteCheck? check = WriteCheckGuard.Run(() => throw new InvalidOperationException("probe broke"));

        check.Should().NotBeNull();
        check!.Ok.Should().BeTrue("nothing was examined, so nothing was found");
        check.Checked.Should().Be(0);
        check.Issues.Should().BeNull();
        check.Skipped.Should().ContainSingle().Which.Reason.Should().Be(WriteCheckSkipReasons.ProbeFailed);
        JsonSerializer.Serialize(check, ContractsJsonContext.Default.WriteCheck)
            .Should().Be("{\"ok\":true,\"checked\":0,\"skipped\":[{\"reason\":\"probe_failed\"}]}");
    }

    [Fact]
    public void Any_exception_type_is_caught_even_a_cancellation()
    {
        WriteCheckGuard.Run(() => throw new OperationCanceledException()).Should().BeSameAs(WriteCheckGuard.ProbeFailed);
        WriteCheckGuard.Run(() => throw new ArgumentNullException("x")).Should().BeSameAs(WriteCheckGuard.ProbeFailed);
    }

    [Fact]
    public void The_computed_report_is_returned_unchanged_and_null_stays_null()
    {
        var report = new WriteCheck(true, 12);

        WriteCheckGuard.Run(() => report).Should().BeSameAs(report);
        WriteCheckGuard.Run(() => null).Should().BeNull();
    }

    [Theory]
    [InlineData(false, 1, 0, true)]
    [InlineData(false, 0, 1, true)]
    [InlineData(false, 0, 0, false)]
    [InlineData(true, 3, 2, false)]
    public void A_write_gets_a_check_only_when_it_changed_the_model_or_raised_a_warning_and_is_not_a_batch_step(
        bool isInBatch,
        int committedTransactions,
        int raisedFailures,
        bool expected)
    {
        WriteCheckGuard.Applies(isInBatch, committedTransactions, raisedFailures).Should().Be(expected);
    }
}
