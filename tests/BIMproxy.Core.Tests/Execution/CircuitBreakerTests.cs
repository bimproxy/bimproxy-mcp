// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.IO;
using System.Text.Json;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Tools.Meta;
using BIMproxy.Core.Execution;
using BIMproxy.Core.Settings;

namespace BIMproxy.Core.Tests.Execution;

public sealed class CircuitBreakerTests
{
    [Fact]
    public void Identical_calls_trip_on_fifth_call_within_60_seconds_and_key_order_is_ignored()
    {
        DateTimeOffset now = new(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);
        var breaker = new CircuitBreaker(CircuitBreakerSettings.Default, () => now);
        string hashA = Hash("{\"limit\":10,\"offset\":0}");
        string hashB = Hash("{\"offset\":0,\"limit\":10}");
        hashA.Should().Be(hashB);

        for (int i = 0; i < 4; i++)
        {
            now = now.AddSeconds(5);
            CircuitBreakerDecision ok = breaker.EvaluateBeforeCall("list_levels", i % 2 == 0 ? hashA : hashB);
            ok.IsAllowed.Should().BeTrue();
            breaker.RecordOutcome("list_levels", isError: false).Should().BeNull();
        }

        now = now.AddSeconds(5);
        CircuitBreakerDecision tripped = breaker.EvaluateBeforeCall("list_levels", hashA);
        tripped.IsAllowed.Should().BeFalse();
        tripped.JustTripped.Should().BeTrue();
        tripped.Trip.Should().NotBeNull();
        tripped.Trip!.Reason.Should().Be(CircuitBreakerTripReason.RepeatedIdenticalCalls);
        tripped.Trip.Tool.Should().Be("list_levels");
        tripped.Trip.ObservedCount.Should().Be(5);
        tripped.Trip.Threshold.Should().Be(5);
        tripped.RemainingCooldown.Should().Be(TimeSpan.FromMinutes(2));

        ToolError error = CircuitBreaker.CreateOpenError(tripped, "call-5");
        error.Code.Should().Be(ErrorCodes.CircuitOpen);
        error.Message.Should().Contain("5 identical calls to list_levels in 60 s").And.Contain("stop and ask the user for help");
        error.Hint.Should().Contain("Re-arm").And.Contain(DescribeCapabilitiesTool.Name);
        error.Details!["reason"].Value.Should().Be(CircuitBreakerTrip.RepeatedIdenticalCallsCode);
    }

    [Fact]
    public void Successful_write_resets_repeated_reads_but_not_the_repeated_write_itself()
    {
        DateTimeOffset now = new(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);
        var breaker = new CircuitBreaker(CircuitBreakerSettings.Default, () => now);
        string read = Hash("{}");
        string write = Hash("{\"name\":\"L1\"}");

        // read, write, read, write... : each read follows a model change, so it is progress.
        for (int i = 0; i < 4; i++)
        {
            breaker.EvaluateBeforeCall("list_levels", read).IsAllowed.Should().BeTrue();
            breaker.EvaluateBeforeCall("create_level", write).IsAllowed.Should().BeTrue();
            breaker.NotifyModelChanged("create_level", write);
        }

        breaker.EvaluateBeforeCall("list_levels", read).IsAllowed.Should().BeTrue();

        // The same write a 5th time is still a loop.
        CircuitBreakerDecision looping = breaker.EvaluateBeforeCall("create_level", write);
        looping.IsAllowed.Should().BeFalse();
        looping.Trip!.Tool.Should().Be("create_level");
    }

    [Fact]
    public void Identical_calls_expire_after_60_seconds_sliding_window()
    {
        DateTimeOffset now = new(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);
        var breaker = new CircuitBreaker(CircuitBreakerSettings.Default, () => now);
        string hash = Hash("{\"limit\":5}");

        for (int i = 0; i < 4; i++)
        {
            breaker.EvaluateBeforeCall("list_levels", hash).IsAllowed.Should().BeTrue();
            now = now.AddSeconds(1);
        }

        // Advance past 60 s from the first call so the first call leaves the window.
        now = new DateTimeOffset(2026, 11, 28, 12, 1, 0, TimeSpan.Zero);
        breaker.EvaluateBeforeCall("list_levels", hash).IsAllowed.Should().BeTrue();
        breaker.IsOpen.Should().BeFalse();
    }

    [Fact]
    public void Different_arguments_do_not_trigger_identical_calls_rule()
    {
        DateTimeOffset now = new(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);
        var breaker = new CircuitBreaker(CircuitBreakerSettings.Default, () => now);

        for (int i = 0; i < 12; i++)
        {
            string hash = Hash("{\"limit\":" + (i + 1) + "}");
            breaker.EvaluateBeforeCall("list_levels", hash).IsAllowed.Should().BeTrue();
            breaker.RecordOutcome("list_levels", isError: false).Should().BeNull();
        }

        breaker.IsOpen.Should().BeFalse();
    }

    [Fact]
    public void Ten_consecutive_failures_on_one_tool_trip_the_breaker_and_success_resets_counter()
    {
        DateTimeOffset now = new(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);
        var breaker = new CircuitBreaker(CircuitBreakerSettings.Default, () => now);

        // 9 failures followed by 1 success must reset the streak.
        for (int i = 0; i < 9; i++)
        {
            breaker.EvaluateBeforeCall("create_wall", Hash("{\"i\":" + i + "}")).IsAllowed.Should().BeTrue();
            breaker.RecordOutcome("create_wall", isError: true).Should().BeNull();
        }

        breaker.EvaluateBeforeCall("create_wall", Hash("{\"i\":99}")).IsAllowed.Should().BeTrue();
        breaker.RecordOutcome("create_wall", isError: false).Should().BeNull();
        breaker.IsOpen.Should().BeFalse();

        // Now 10 consecutive failures trip the circuit.
        CircuitBreakerTrip? trip = null;
        for (int i = 0; i < 10; i++)
        {
            breaker.EvaluateBeforeCall("create_wall", Hash("{\"fail\":" + i + "}")).IsAllowed.Should().BeTrue();
            trip = breaker.RecordOutcome("create_wall", isError: true);
            if (i < 9)
            {
                trip.Should().BeNull();
            }
        }

        trip.Should().NotBeNull();
        trip!.Reason.Should().Be(CircuitBreakerTripReason.ConsecutiveFailures);
        trip.Tool.Should().Be("create_wall");
        trip.ObservedCount.Should().Be(10);
        trip.Threshold.Should().Be(10);
        trip.FormatAiMessage().Should().Be("10 consecutive failures on create_wall: stop and ask the user for help.");
        breaker.IsOpen.Should().BeTrue();

        // Next call to any non-exempt tool is refused immediately.
        CircuitBreakerDecision refused = breaker.EvaluateBeforeCall("list_levels", Hash("{}"));
        refused.IsAllowed.Should().BeFalse();
        refused.JustTripped.Should().BeFalse();
        refused.Trip!.TripId.Should().Be(trip.TripId);
    }

    [Fact]
    public void Failures_are_tracked_independently_per_tool()
    {
        DateTimeOffset now = new(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);
        var breaker = new CircuitBreaker(CircuitBreakerSettings.Default, () => now);

        for (int i = 0; i < 6; i++)
        {
            breaker.RecordOutcome("create_wall", isError: true).Should().BeNull();
            breaker.RecordOutcome("modify_wall", isError: true).Should().BeNull();
        }

        // Success on modify_wall does not clear create_wall's 6 consecutive failures.
        breaker.RecordOutcome("modify_wall", isError: false).Should().BeNull();

        for (int i = 0; i < 3; i++)
        {
            breaker.RecordOutcome("create_wall", isError: true).Should().BeNull();
        }

        CircuitBreakerTrip? trip = breaker.RecordOutcome("create_wall", isError: true);
        trip.Should().NotBeNull();
        trip!.Tool.Should().Be("create_wall");
        trip.ObservedCount.Should().Be(10);
    }

    [Fact]
    public void Check_open_counts_nothing_and_refuses_only_while_open()
    {
        DateTimeOffset now = new(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);
        var breaker = new CircuitBreaker(new CircuitBreakerSettings(MaxCallsPerMinute: 2), () => now);

        breaker.EvaluateBeforeCall("read_chain", Hash("{\"n\":1}")).IsAllowed.Should().BeTrue();
        for (int i = 0; i < 100; i++)
        {
            breaker.CheckOpen().IsAllowed.Should().BeTrue("the inner calls of a chain are not counted");
        }

        breaker.EvaluateBeforeCall("list_levels", Hash("{\"n\":2}")).IsAllowed.Should().BeTrue("call 2 of a limit of 2");
        CircuitBreakerDecision tripped = breaker.EvaluateBeforeCall("list_levels", Hash("{\"n\":3}"));
        tripped.IsAllowed.Should().BeFalse();
        tripped.Trip!.ObservedCount.Should().Be(3);

        CircuitBreakerDecision refused = breaker.CheckOpen();
        refused.IsAllowed.Should().BeFalse();
        refused.JustTripped.Should().BeFalse();
        refused.Trip!.TripId.Should().Be(tripped.Trip.TripId);

        now = now.AddMinutes(3);
        breaker.CheckOpen().IsAllowed.Should().BeTrue("the cooldown is over");
    }

    [Fact]
    public void More_than_120_calls_per_minute_trips_on_call_121_and_window_slides()
    {
        DateTimeOffset now = new(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);
        var breaker = new CircuitBreaker(CircuitBreakerSettings.Default, () => now);

        for (int i = 0; i < 120; i++)
        {
            breaker.EvaluateBeforeCall("list_levels", Hash("{\"n\":" + i + "}")).IsAllowed.Should().BeTrue();
        }

        breaker.IsOpen.Should().BeFalse();

        // 121st call inside 60 s trips the rate limit.
        CircuitBreakerDecision tripped = breaker.EvaluateBeforeCall("list_grids", Hash("{\"n\":120}"));
        tripped.IsAllowed.Should().BeFalse();
        tripped.JustTripped.Should().BeTrue();
        tripped.Trip!.Reason.Should().Be(CircuitBreakerTripReason.RateLimitExceeded);
        tripped.Trip.ObservedCount.Should().Be(121);
        tripped.Trip.Threshold.Should().Be(120);
        tripped.Trip.FormatAiMessage().Should().Contain("More than 120 calls per minute");

        // Re-arm, run 120 calls at t0, advance 60 s, next call is allowed because old timestamps expired.
        breaker.Rearm().Should().BeTrue();
        for (int i = 0; i < 120; i++)
        {
            breaker.EvaluateBeforeCall("list_levels", Hash("{\"k\":" + i + "}")).IsAllowed.Should().BeTrue();
        }

        now = now.AddSeconds(60);
        breaker.EvaluateBeforeCall("list_levels", Hash("{\"k\":999}")).IsAllowed.Should().BeTrue();
    }

    [Fact]
    public void Open_circuit_refuses_calls_for_two_minutes_then_closes_automatically_and_resets_counters()
    {
        DateTimeOffset now = new(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);
        var breaker = new CircuitBreaker(CircuitBreakerSettings.Default, () => now);
        string hash = Hash("{}");

        for (int i = 0; i < 4; i++)
        {
            breaker.EvaluateBeforeCall("list_levels", hash).IsAllowed.Should().BeTrue();
        }

        breaker.EvaluateBeforeCall("list_levels", hash).IsAllowed.Should().BeFalse();
        breaker.IsOpen.Should().BeTrue();

        // At 119 s: still refused with 1 s remaining.
        now = now.AddSeconds(119);
        CircuitBreakerDecision stillOpen = breaker.EvaluateBeforeCall("list_views", Hash("{}"));
        stillOpen.IsAllowed.Should().BeFalse();
        stillOpen.JustTripped.Should().BeFalse();
        stillOpen.RemainingCooldown.Should().Be(TimeSpan.FromSeconds(1));

        // At 120 s: automatically closed and counters reset.
        now = now.AddSeconds(1);
        breaker.IsOpen.Should().BeFalse();
        breaker.EvaluateBeforeCall("list_levels", hash).IsAllowed.Should().BeTrue();
    }

    [Fact]
    public void Describe_capabilities_stays_allowed_while_circuit_is_open()
    {
        DateTimeOffset now = new(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);
        var breaker = new CircuitBreaker(CircuitBreakerSettings.Default, () => now);
        string hash = Hash("{}");

        for (int i = 0; i < 5; i++)
        {
            _ = breaker.EvaluateBeforeCall("list_levels", hash);
        }

        breaker.IsOpen.Should().BeTrue();
        breaker.EvaluateBeforeCall(DescribeCapabilitiesTool.Name, hash).IsAllowed.Should().BeTrue();
        breaker.EvaluateBeforeCall("list_grids", hash).IsAllowed.Should().BeFalse();
    }

    [Fact]
    public void Describe_tool_is_exempt_from_the_rate_limit_and_stays_allowed_while_circuit_is_open()
    {
        DateTimeOffset now = new(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);
        var breaker = new CircuitBreaker(CircuitBreakerSettings.Default, () => now);
        string hash = Hash("{}");

        for (int i = 0; i < 300; i++)
        {
            breaker.EvaluateBeforeCall(GatewayTools.DescribeToolName, Hash("{\"tool\":\"t" + i + "\"}")).IsAllowed.Should().BeTrue();
        }

        breaker.IsOpen.Should().BeFalse("describe_tool calls are not counted");

        for (int i = 0; i < 5; i++)
        {
            _ = breaker.EvaluateBeforeCall("list_levels", hash);
        }

        breaker.IsOpen.Should().BeTrue();
        breaker.EvaluateBeforeCall(GatewayTools.DescribeToolName, hash).IsAllowed.Should().BeTrue();
    }

    [Fact]
    public void An_a_b_a_b_cycle_of_successful_writes_that_undo_each_other_still_trips()
    {
        DateTimeOffset now = new(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);
        var breaker = new CircuitBreaker(CircuitBreakerSettings.Default, () => now);
        string toggleOn = Hash("{\"value\":1}");
        string toggleOff = Hash("{\"value\":0}");

        for (int i = 0; i < 4; i++)
        {
            now = now.AddSeconds(2);
            breaker.EvaluateBeforeCall("set_parameters", toggleOn).IsAllowed.Should().BeTrue();
            breaker.NotifyModelChanged("set_parameters", toggleOn);
            now = now.AddSeconds(2);
            breaker.EvaluateBeforeCall("set_parameters", toggleOff).IsAllowed.Should().BeTrue();
            breaker.NotifyModelChanged("set_parameters", toggleOff);
        }

        now = now.AddSeconds(2);
        CircuitBreakerDecision fifth = breaker.EvaluateBeforeCall("set_parameters", toggleOn);
        fifth.IsAllowed.Should().BeFalse("the same write succeeded four times within a minute, whatever the writes in between");
        fifth.Trip!.Reason.Should().Be(CircuitBreakerTripReason.RepeatedIdenticalCalls);
    }

    [Fact]
    public void Rearm_closes_open_circuit_immediately_and_clears_windows()
    {
        DateTimeOffset now = new(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);
        var breaker = new CircuitBreaker(CircuitBreakerSettings.Default, () => now);
        string hash = Hash("{}");

        for (int i = 0; i < 5; i++)
        {
            _ = breaker.EvaluateBeforeCall("list_levels", hash);
        }

        breaker.IsOpen.Should().BeTrue();
        breaker.Rearm().Should().BeTrue();
        breaker.IsOpen.Should().BeFalse();
        breaker.Rearm().Should().BeFalse();

        // After re-arm, the window is fresh (4 calls succeed before tripping on the 5th again).
        for (int i = 0; i < 4; i++)
        {
            breaker.EvaluateBeforeCall("list_levels", hash).IsAllowed.Should().BeTrue();
        }

        breaker.EvaluateBeforeCall("list_levels", hash).IsAllowed.Should().BeFalse();
    }

    [Fact]
    public void Custom_settings_are_honored_validated_and_persisted_in_settings_json()
    {
        CircuitBreakerSettings.TryCreate(1, 10, 120, 120, out _).Should().BeFalse("identical calls limit must be at least 2");
        CircuitBreakerSettings.TryCreate(5, 0, 120, 120, out _).Should().BeFalse();
        CircuitBreakerSettings.TryCreate(5, 10, 0, 120, out _).Should().BeFalse();
        CircuitBreakerSettings.TryCreate(5, 10, 120, 0, out _).Should().BeFalse();

        CircuitBreakerSettings.TryCreate(3, 4, 25, 30, out CircuitBreakerSettings? custom).Should().BeTrue();
        custom!.MaxIdenticalCallsInWindow.Should().Be(3);
        custom.MaxConsecutiveFailures.Should().Be(4);
        custom.MaxCallsPerMinute.Should().Be(25);
        custom.CooldownSeconds.Should().Be(30);

        string tempDir = Path.Combine(Path.GetTempPath(), "bimproxy-cb-settings-" + Guid.NewGuid().ToString("N"));
        string path = Path.Combine(tempDir, "settings.json");
        try
        {
            var store = new BimproxySettingsStore(new BimproxySettings(PrivacyLevel.Protected), path);
            store.UpdateCircuitBreaker(custom).Should().BeTrue();

            BimproxySettings reloaded = BimproxySettings.Load(path, out string? warning);
            warning.Should().BeNull();
            reloaded.EffectiveCircuitBreaker.Should().Be(custom);

            BimproxySettings bad = BimproxySettings.Parse(
                "{\"circuitBreaker\":{\"maxIdenticalCallsInWindow\":1,\"maxConsecutiveFailures\":10,\"maxCallsPerMinute\":120}}",
                out string? badWarning);
            badWarning.Should().NotBeNull();
            bad.EffectiveCircuitBreaker.Should().Be(CircuitBreakerSettings.Default);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void Circuit_breaker_monitor_tracks_active_trip_expiry_and_clear()
    {
        DateTimeOffset now = new(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);
        var monitor = new CircuitBreakerMonitor(() => now);
        int notifications = 0;
        monitor.StateChanged += (_, _) => notifications++;

        monitor.IsOpen.Should().BeFalse();
        monitor.ActiveTrip.Should().BeNull();

        var trip = new CircuitBreakerTrip(
            "trip-1",
            CircuitBreakerTripReason.RepeatedIdenticalCalls,
            "list_levels",
            5,
            5,
            now,
            now.AddMinutes(2));

        monitor.ReportTrip(trip);
        monitor.IsOpen.Should().BeTrue();
        monitor.ActiveTrip.Should().Be(trip);
        monitor.RemainingCooldown.Should().Be(TimeSpan.FromMinutes(2));
        notifications.Should().Be(1);

        now = now.AddSeconds(90);
        monitor.RemainingCooldown.Should().Be(TimeSpan.FromSeconds(30));

        // Round-trip through IPC notification DTO.
        CircuitBreakerTrip? roundTripped = CircuitBreakerTrip.FromNotification(trip.ToOpenNotification());
        roundTripped.Should().Be(trip);

        monitor.Clear();
        monitor.IsOpen.Should().BeFalse();
        notifications.Should().Be(2);

        // Auto-expiry when cooldown passes.
        monitor.ReportTrip(trip);
        now = trip.OpenUntilUtc;
        monitor.IsOpen.Should().BeFalse();
        monitor.ActiveTrip.Should().BeNull();
    }

    private static string Hash(string json)
    {
        using JsonDocument doc = JsonDocument.Parse(json);
        return CircuitBreaker.ComputeArgumentsHash(doc.RootElement);
    }
}
