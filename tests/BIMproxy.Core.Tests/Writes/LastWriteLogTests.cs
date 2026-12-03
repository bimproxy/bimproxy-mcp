// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using BIMproxy.Core.Writes;

namespace BIMproxy.Core.Tests.Writes;

public sealed class LastWriteLogTests
{
    private static LastWriteReport Report(string tool, string outcome, params LastWriteFailure[] failures) =>
        new(tool, "call-" + tool, "doc-1", new DateTimeOffset(2026, 12, 2, 10, 0, 0, TimeSpan.Zero), outcome, null, failures);

    [Fact]
    public void There_is_no_report_before_the_first_write()
    {
        new LastWriteLog().Current.Should().BeNull();
    }

    [Fact]
    public void The_last_write_replaces_the_previous_one()
    {
        var log = new LastWriteLog();
        log.Record(Report("create_wall", LastWriteLog.Applied, new LastWriteFailure("Warning", Handled: true, "Walls overlap", [12, 14])));
        log.Record(Report("set_parameters", LastWriteLog.Failed));

        log.Current.Should().NotBeNull();
        log.Current!.Tool.Should().Be("set_parameters");
        log.Current.Outcome.Should().Be("failed");
        log.Current.Failures.Should().BeEmpty();
    }

    [Fact]
    public void The_write_safety_state_carries_the_log()
    {
        var state = new WriteSafetyState();
        state.LastWrite.Record(Report("create_wall", LastWriteLog.Applied));

        state.LastWrite.Current!.Tool.Should().Be("create_wall");
    }

    [Fact]
    public void A_batch_failure_keeps_its_step()
    {
        var log = new LastWriteLog();
        log.Record(Report("execute_batch", LastWriteLog.Applied, new LastWriteFailure("Warning", Handled: true, "Walls overlap", [12], Step: 2)));

        log.Current!.Failures[0].Step.Should().Be(2);
        new LastWriteFailure("Warning", Handled: true, "x", []).Step.Should().BeNull();
    }

    [Fact]
    public void A_null_report_is_refused()
    {
        Action act = () => new LastWriteLog().Record(null!);

        act.Should().Throw<ArgumentNullException>();
    }
}
