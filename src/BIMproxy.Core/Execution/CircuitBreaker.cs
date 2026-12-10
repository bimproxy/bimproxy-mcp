// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Tools.Meta;
using BIMproxy.Core.Json;
using BIMproxy.Core.Privacy;

namespace BIMproxy.Core.Execution;

/// <summary>
/// Configurable thresholds for the anti-loop circuit breaker.
/// </summary>
/// <param name="MaxIdenticalCallsInWindow">Number of identical calls (same tool + arguments hash) within 60 s that trips the breaker (default 5, minimum 2).</param>
/// <param name="MaxConsecutiveFailures">Number of consecutive failures on the same tool that trips the breaker (default 10, minimum 1).</param>
/// <param name="MaxCallsPerMinute">Maximum total non-exempt calls allowed within 60 s before tripping on the next call (default 120, minimum 1).</param>
/// <param name="CooldownSeconds">Duration in seconds during which calls are refused after tripping (default 120, minimum 1).</param>
public sealed record CircuitBreakerSettings(
    int MaxIdenticalCallsInWindow = CircuitBreakerSettings.DefaultMaxIdenticalCallsInWindow,
    int MaxConsecutiveFailures = CircuitBreakerSettings.DefaultMaxConsecutiveFailures,
    int MaxCallsPerMinute = CircuitBreakerSettings.DefaultMaxCallsPerMinute,
    int CooldownSeconds = CircuitBreakerSettings.DefaultCooldownSeconds)
{
    /// <summary>Default identical calls threshold within the sliding window.</summary>
    public const int DefaultMaxIdenticalCallsInWindow = 5;

    /// <summary>Default consecutive failures threshold per tool.</summary>
    public const int DefaultMaxConsecutiveFailures = 10;

    /// <summary>Default maximum calls per minute before tripping.</summary>
    public const int DefaultMaxCallsPerMinute = 120;

    /// <summary>Default cooldown duration in seconds (2 minutes).</summary>
    public const int DefaultCooldownSeconds = 120;

    /// <summary>Minimum allowed value for <see cref="MaxIdenticalCallsInWindow"/>.</summary>
    public const int MinIdenticalCallsInWindow = 2;

    /// <summary>Sliding window used for repeated identical call detection (60 s).</summary>
    public static readonly TimeSpan IdenticalCallWindow = TimeSpan.FromSeconds(60);

    /// <summary>Sliding window used for call-rate limiting (60 s).</summary>
    public static readonly TimeSpan RateWindow = TimeSpan.FromSeconds(60);

    /// <summary>Gets the default circuit breaker settings.</summary>
    public static CircuitBreakerSettings Default { get; } = new();

    /// <summary>Gets the cooldown duration as a <see cref="TimeSpan"/>.</summary>
    public TimeSpan Cooldown => TimeSpan.FromSeconds(CooldownSeconds);

    /// <summary>Validates and creates a <see cref="CircuitBreakerSettings"/> instance using the default cooldown.</summary>
    /// <param name="maxIdenticalCallsInWindow">Identical calls threshold (&gt;= 2).</param>
    /// <param name="maxConsecutiveFailures">Consecutive failures threshold (&gt;= 1).</param>
    /// <param name="maxCallsPerMinute">Maximum calls per minute (&gt;= 1).</param>
    /// <param name="settings">Validated settings when valid.</param>
    /// <returns>True when all values are valid.</returns>
    public static bool TryCreate(
        int maxIdenticalCallsInWindow,
        int maxConsecutiveFailures,
        int maxCallsPerMinute,
        out CircuitBreakerSettings? settings) =>
        TryCreate(maxIdenticalCallsInWindow, maxConsecutiveFailures, maxCallsPerMinute, DefaultCooldownSeconds, out settings);

    /// <summary>Validates and creates a <see cref="CircuitBreakerSettings"/> instance.</summary>
    /// <param name="maxIdenticalCallsInWindow">Identical calls threshold (&gt;= 2).</param>
    /// <param name="maxConsecutiveFailures">Consecutive failures threshold (&gt;= 1).</param>
    /// <param name="maxCallsPerMinute">Maximum calls per minute (&gt;= 1).</param>
    /// <param name="cooldownSeconds">Cooldown duration in seconds (&gt;= 1).</param>
    /// <param name="settings">Validated settings when valid.</param>
    /// <returns>True when all values are valid.</returns>
    public static bool TryCreate(
        int maxIdenticalCallsInWindow,
        int maxConsecutiveFailures,
        int maxCallsPerMinute,
        int cooldownSeconds,
        out CircuitBreakerSettings? settings)
    {
        if (maxIdenticalCallsInWindow < MinIdenticalCallsInWindow
            || maxConsecutiveFailures < 1
            || maxCallsPerMinute < 1
            || cooldownSeconds < 1)
        {
            settings = null;
            return false;
        }

        settings = new CircuitBreakerSettings(
            maxIdenticalCallsInWindow,
            maxConsecutiveFailures,
            maxCallsPerMinute,
            cooldownSeconds);
        return true;
    }
}

/// <summary>Rule that caused the circuit breaker to open.</summary>
public enum CircuitBreakerTripReason
{
    /// <summary>Too many identical calls (same tool and arguments) within 60 s.</summary>
    RepeatedIdenticalCalls,

    /// <summary>Too many consecutive failures on the same tool.</summary>
    ConsecutiveFailures,

    /// <summary>Call rate per minute exceeded the configured limit.</summary>
    RateLimitExceeded,
}

/// <summary>Immutable description of a circuit breaker trip event (technical data only; never model text).</summary>
/// <param name="TripId">Unique identifier of the trip event.</param>
/// <param name="Reason">Rule that tripped the breaker.</param>
/// <param name="Tool">Tool name that triggered the trip.</param>
/// <param name="ObservedCount">Observed count that crossed the threshold.</param>
/// <param name="Threshold">Configured threshold that was tripped.</param>
/// <param name="OpenedAtUtc">UTC timestamp when the circuit opened.</param>
/// <param name="OpenUntilUtc">UTC timestamp when the cooldown ends automatically.</param>
public sealed record CircuitBreakerTrip(
    string TripId,
    CircuitBreakerTripReason Reason,
    string Tool,
    int ObservedCount,
    int Threshold,
    DateTimeOffset OpenedAtUtc,
    DateTimeOffset OpenUntilUtc)
{
    /// <summary>Stable wire code for <see cref="CircuitBreakerTripReason.RepeatedIdenticalCalls"/>.</summary>
    public const string RepeatedIdenticalCallsCode = "repeated_identical_calls";

    /// <summary>Stable wire code for <see cref="CircuitBreakerTripReason.ConsecutiveFailures"/>.</summary>
    public const string ConsecutiveFailuresCode = "consecutive_failures";

    /// <summary>Stable wire code for <see cref="CircuitBreakerTripReason.RateLimitExceeded"/>.</summary>
    public const string RateLimitExceededCode = "rate_limit_exceeded";

    /// <summary>Gets the stable wire code for <see cref="Reason"/>.</summary>
    public string ReasonCode => ToWireCode(Reason);

    /// <summary>Maps a <see cref="CircuitBreakerTripReason"/> to its wire code.</summary>
    /// <param name="reason">The reason.</param>
    /// <returns>The wire code.</returns>
    public static string ToWireCode(CircuitBreakerTripReason reason) => reason switch
    {
        CircuitBreakerTripReason.RepeatedIdenticalCalls => RepeatedIdenticalCallsCode,
        CircuitBreakerTripReason.ConsecutiveFailures => ConsecutiveFailuresCode,
        CircuitBreakerTripReason.RateLimitExceeded => RateLimitExceededCode,
        _ => RepeatedIdenticalCallsCode,
    };

    /// <summary>Parses a wire code back to <see cref="CircuitBreakerTripReason"/>.</summary>
    /// <param name="code">Wire code.</param>
    /// <param name="reason">Parsed reason when valid.</param>
    /// <returns>True when recognized.</returns>
    public static bool TryParseWireCode(string? code, out CircuitBreakerTripReason reason)
    {
        switch (code)
        {
            case RepeatedIdenticalCallsCode:
                reason = CircuitBreakerTripReason.RepeatedIdenticalCalls;
                return true;
            case ConsecutiveFailuresCode:
                reason = CircuitBreakerTripReason.ConsecutiveFailures;
                return true;
            case RateLimitExceededCode:
                reason = CircuitBreakerTripReason.RateLimitExceeded;
                return true;
            default:
                reason = CircuitBreakerTripReason.RepeatedIdenticalCalls;
                return false;
        }
    }

    /// <summary>Formats the clear message directed at the AI explaining why calls are refused.</summary>
    /// <returns>The AI-facing message (technical data only).</returns>
    public string FormatAiMessage() => Reason switch
    {
        CircuitBreakerTripReason.RepeatedIdenticalCalls => string.Format(
            CultureInfo.InvariantCulture,
            "{0} identical calls to {1} in 60 s: stop and ask the user for help.",
            ObservedCount,
            Tool),
        CircuitBreakerTripReason.ConsecutiveFailures => string.Format(
            CultureInfo.InvariantCulture,
            "{0} consecutive failures on {1}: stop and ask the user for help.",
            ObservedCount,
            Tool),
        CircuitBreakerTripReason.RateLimitExceeded => string.Format(
            CultureInfo.InvariantCulture,
            "More than {0} calls per minute ({1} in 60 s): stop and ask the user for help.",
            Threshold,
            ObservedCount),
        _ => "Circuit breaker open: stop and ask the user for help.",
    };

    /// <summary>Formats the actionable hint directed at the AI when calls are refused.</summary>
    /// <param name="remaining">Remaining cooldown duration.</param>
    /// <returns>The AI-facing hint.</returns>
    public static string FormatAiHint(TimeSpan remaining)
    {
        int seconds = Math.Max(1, (int)Math.Ceiling(remaining.TotalSeconds));
        return string.Format(
            CultureInfo.InvariantCulture,
            "Stop retrying and ask the user for help. Calls are refused for {0} s, or until the user clicks Re-arm in the BIMproxy window. You may still call {1}.",
            seconds,
            DescribeCapabilitiesTool.Name);
    }

    /// <summary>Converts this trip into an IPC notification payload.</summary>
    /// <returns>The notification payload.</returns>
    public CircuitBreakerStateNotification ToOpenNotification() =>
        new(
            IsOpen: true,
            TripId: TripId,
            Reason: ReasonCode,
            Tool: Tool,
            ObservedCount: ObservedCount,
            Threshold: Threshold,
            OpenedAtUtc: OpenedAtUtc,
            OpenUntilUtc: OpenUntilUtc);

    /// <summary>Reconstructs a <see cref="CircuitBreakerTrip"/> from an open IPC notification.</summary>
    /// <param name="notification">Incoming notification.</param>
    /// <returns>The trip, or null if the notification does not describe an open trip.</returns>
    public static CircuitBreakerTrip? FromNotification(CircuitBreakerStateNotification notification)
    {
        if (notification is null
            || !notification.IsOpen
            || string.IsNullOrWhiteSpace(notification.TripId)
            || string.IsNullOrWhiteSpace(notification.Tool)
            || notification.OpenedAtUtc is not { } openedAt
            || notification.OpenUntilUtc is not { } openUntil
            || !TryParseWireCode(notification.Reason, out CircuitBreakerTripReason reason))
        {
            return null;
        }

        return new CircuitBreakerTrip(
            notification.TripId!,
            reason,
            notification.Tool!,
            notification.ObservedCount,
            notification.Threshold,
            openedAt,
            openUntil);
    }
}

/// <summary>Result of checking the circuit breaker before executing a tool call.</summary>
/// <param name="IsAllowed">True when the call may proceed.</param>
/// <param name="Trip">Active trip details when refused; null when allowed.</param>
/// <param name="RemainingCooldown">Remaining refusal duration when refused.</param>
/// <param name="JustTripped">True when this call caused the circuit to transition from closed to open.</param>
public sealed record CircuitBreakerDecision(
    bool IsAllowed,
    CircuitBreakerTrip? Trip,
    TimeSpan RemainingCooldown,
    bool JustTripped)
{
    /// <summary>Decision allowing the call to proceed.</summary>
    public static CircuitBreakerDecision Allowed { get; } = new(true, null, TimeSpan.Zero, false);

    /// <summary>Creates a refusal decision for an open circuit.</summary>
    /// <param name="trip">The active trip event.</param>
    /// <param name="remainingCooldown">Remaining refusal duration.</param>
    /// <param name="justTripped">True if this evaluation just opened the circuit.</param>
    /// <returns>The refusal decision.</returns>
    public static CircuitBreakerDecision Refused(CircuitBreakerTrip trip, TimeSpan remainingCooldown, bool justTripped)
    {
        if (trip is null)
        {
            throw new ArgumentNullException(nameof(trip));
        }

        return new CircuitBreakerDecision(false, trip, remainingCooldown < TimeSpan.Zero ? TimeSpan.Zero : remainingCooldown, justTripped);
    }
}

/// <summary>
/// Pure, thread-safe, clock-injected anti-loop circuit breaker (ADR 0020 §2).
/// Runs in the MCP server before calls reach Revit: trips on repeated identical calls within 60 s,
/// consecutive failures on a single tool, or abnormal calls-per-minute volume.
/// Refuses calls for the configured cooldown (default 2 minutes) with <see cref="ErrorCodes.CircuitOpen"/>
/// while keeping <see cref="DescribeCapabilitiesTool.Name"/> allowed; supports immediate one-click re-arm.
/// </summary>
public sealed class CircuitBreaker
{
    private readonly object _gate = new();
    private readonly Func<CircuitBreakerSettings> _settingsProvider;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly Queue<DateTimeOffset> _allCallTimestamps = new();
    private readonly Dictionary<string, Queue<DateTimeOffset>> _identicalCallTimestamps = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _consecutiveFailures = new(StringComparer.Ordinal);

    // Successful writes by signature, kept apart from the identical-call history: a write that changed the model clears the
    // history of the other calls, which would hide an A, B, A, B cycle of writes that undo each other.
    private readonly Dictionary<string, Queue<DateTimeOffset>> _writeTimestamps = new(StringComparer.Ordinal);

    private CircuitBreakerTrip? _currentTrip;
    private DateTimeOffset? _openUntilUtc;

    /// <summary>Initializes a new instance with fixed settings.</summary>
    /// <param name="settings">Thresholds and cooldown; defaults to <see cref="CircuitBreakerSettings.Default"/>.</param>
    /// <param name="utcNow">Optional UTC clock for deterministic tests; defaults to <see cref="DateTimeOffset.UtcNow"/>.</param>
    public CircuitBreaker(CircuitBreakerSettings? settings = null, Func<DateTimeOffset>? utcNow = null)
        : this(() => settings ?? CircuitBreakerSettings.Default, utcNow)
    {
    }

    /// <summary>Initializes a new instance with a live settings provider.</summary>
    /// <param name="settingsProvider">Returns the active <see cref="CircuitBreakerSettings"/>.</param>
    /// <param name="utcNow">Optional UTC clock for deterministic tests; defaults to <see cref="DateTimeOffset.UtcNow"/>.</param>
    public CircuitBreaker(Func<CircuitBreakerSettings> settingsProvider, Func<DateTimeOffset>? utcNow = null)
    {
        _settingsProvider = settingsProvider ?? throw new ArgumentNullException(nameof(settingsProvider));
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
    }

    /// <summary>Gets a value indicating whether the circuit is currently open.</summary>
    public bool IsOpen
    {
        get
        {
            lock (_gate)
            {
                return IsOpenUnlocked(_utcNow());
            }
        }
    }

    /// <summary>Gets the active trip when the circuit is currently open, else null.</summary>
    public CircuitBreakerTrip? CurrentTrip
    {
        get
        {
            lock (_gate)
            {
                return IsOpenUnlocked(_utcNow()) ? _currentTrip : null;
            }
        }
    }

    /// <summary>
    /// Returns whether a tool is exempt from the circuit breaker: <c>describe_capabilities</c> and <c>describe_tool</c> (cheap,
    /// server-side lookups the AI needs to recover) always stay allowed and are never counted.
    /// </summary>
    /// <param name="tool">Tool name.</param>
    /// <returns>True when exempt.</returns>
    public static bool IsExempt(string tool) =>
        string.Equals(tool, DescribeCapabilitiesTool.Name, StringComparison.Ordinal)
        || string.Equals(tool, GatewayTools.DescribeToolName, StringComparison.Ordinal);

    /// <summary>Computes a stable, key-order-independent SHA-256 hash of a tool call's JSON arguments.</summary>
    /// <param name="arguments">Arguments JSON element.</param>
    /// <returns>Lowercase hex SHA-256 digest.</returns>
    public static string ComputeArgumentsHash(JsonElement arguments) =>
        CanonicalJson.Sha256Hex(CanonicalJson.Canonicalize(arguments));

    /// <summary>
    /// Evaluates whether a tool call may proceed. Checks cooldown, rate limit (&gt; max calls/min),
    /// and repeated identical call limit (same tool + arguments hash in 60 s).
    /// </summary>
    /// <param name="tool">MCP tool name.</param>
    /// <param name="argumentsHash">Canonical hash of the tool arguments (see <see cref="ComputeArgumentsHash"/>).</param>
    /// <returns>The decision: allowed, or refused with trip metadata.</returns>
    public CircuitBreakerDecision EvaluateBeforeCall(string tool, string argumentsHash)
    {
        if (string.IsNullOrEmpty(tool))
        {
            throw new ArgumentException("Tool name must not be empty.", nameof(tool));
        }

        if (argumentsHash is null)
        {
            throw new ArgumentNullException(nameof(argumentsHash));
        }

        if (IsExempt(tool))
        {
            return CircuitBreakerDecision.Allowed;
        }

        DateTimeOffset now = _utcNow();
        CircuitBreakerSettings settings = GetValidatedSettings();

        lock (_gate)
        {
            if (_openUntilUtc is { } openUntil)
            {
                if (now < openUntil && _currentTrip is not null)
                {
                    return CircuitBreakerDecision.Refused(_currentTrip, openUntil - now, justTripped: false);
                }

                ResetStateUnlocked();
            }

            PruneWindowsUnlocked(now);

            int projectedRateCount = _allCallTimestamps.Count + 1;
            if (projectedRateCount > settings.MaxCallsPerMinute)
            {
                CircuitBreakerTrip trip = OpenUnlocked(
                    CircuitBreakerTripReason.RateLimitExceeded,
                    tool,
                    projectedRateCount,
                    settings.MaxCallsPerMinute,
                    now,
                    settings.Cooldown);
                return CircuitBreakerDecision.Refused(trip, settings.Cooldown, justTripped: true);
            }

            string signature = tool + "\n" + argumentsHash;
            int existingIdentical = _identicalCallTimestamps.TryGetValue(signature, out Queue<DateTimeOffset>? signatureCalls)
                ? signatureCalls.Count
                : 0;
            if (_writeTimestamps.TryGetValue(signature, out Queue<DateTimeOffset>? writes))
            {
                existingIdentical = Math.Max(existingIdentical, writes.Count);
            }
            int projectedIdenticalCount = existingIdentical + 1;
            if (projectedIdenticalCount >= settings.MaxIdenticalCallsInWindow)
            {
                CircuitBreakerTrip trip = OpenUnlocked(
                    CircuitBreakerTripReason.RepeatedIdenticalCalls,
                    tool,
                    projectedIdenticalCount,
                    settings.MaxIdenticalCallsInWindow,
                    now,
                    settings.Cooldown);
                return CircuitBreakerDecision.Refused(trip, settings.Cooldown, justTripped: true);
            }

            _allCallTimestamps.Enqueue(now);
            if (signatureCalls is null)
            {
                signatureCalls = new Queue<DateTimeOffset>();
                _identicalCallTimestamps[signature] = signatureCalls;
            }

            signatureCalls.Enqueue(now);
            return CircuitBreakerDecision.Allowed;
        }
    }

    /// <summary>
    /// Refuses while the circuit is open, without counting anything: for the inner calls of <c>read_chain</c>, where the
    /// <c>read_chain</c> call itself was counted once by <see cref="EvaluateBeforeCall"/> (ADR 0030).
    /// </summary>
    /// <returns>The decision: allowed, or refused with the active trip.</returns>
    public CircuitBreakerDecision CheckOpen()
    {
        DateTimeOffset now = _utcNow();
        lock (_gate)
        {
            return IsOpenUnlocked(now) && _openUntilUtc is { } openUntil && _currentTrip is not null
                ? CircuitBreakerDecision.Refused(_currentTrip, openUntil - now, justTripped: false)
                : CircuitBreakerDecision.Allowed;
        }
    }

    /// <summary>
    /// Records the outcome of an executed tool call. A success resets the consecutive failure counter for
    /// <paramref name="tool"/>; reaching the configured failure limit opens the circuit and returns the trip event.
    /// </summary>
    /// <param name="tool">MCP tool name.</param>
    /// <param name="isError">True when the call failed.</param>
    /// <returns>The new <see cref="CircuitBreakerTrip"/> if this outcome just opened the circuit; otherwise null.</returns>
    public CircuitBreakerTrip? RecordOutcome(string tool, bool isError)
    {
        if (string.IsNullOrEmpty(tool) || IsExempt(tool))
        {
            return null;
        }

        DateTimeOffset now = _utcNow();
        CircuitBreakerSettings settings = GetValidatedSettings();

        lock (_gate)
        {
            if (IsOpenUnlocked(now))
            {
                return null;
            }

            if (!isError)
            {
                _ = _consecutiveFailures.Remove(tool);
                return null;
            }

            int failures = (_consecutiveFailures.TryGetValue(tool, out int current) ? current : 0) + 1;
            _consecutiveFailures[tool] = failures;
            if (failures >= settings.MaxConsecutiveFailures)
            {
                return OpenUnlocked(
                    CircuitBreakerTripReason.ConsecutiveFailures,
                    tool,
                    failures,
                    settings.MaxConsecutiveFailures,
                    now,
                    settings.Cooldown);
            }

            return null;
        }
    }

    /// <summary>Closes the circuit immediately and resets all sliding windows and failure counters.</summary>
    /// <returns>True when the circuit was open prior to re-arming.</returns>
    public bool Rearm()
    {
        DateTimeOffset now = _utcNow();
        lock (_gate)
        {
            bool wasOpen = IsOpenUnlocked(now);
            ResetStateUnlocked();
            return wasOpen;
        }
    }

    /// <summary>Builds the structured <see cref="ErrorCodes.CircuitOpen"/> error for a refused call.</summary>
    /// <param name="decision">A refused decision from <see cref="EvaluateBeforeCall"/>.</param>
    /// <param name="callId">Correlation identifier of the refused call.</param>
    /// <returns>The structured tool error (technical fields only; ready for <c>EgressFilter.Error</c>).</returns>
    public static ToolError CreateOpenError(CircuitBreakerDecision decision, string callId)
    {
        if (decision is null)
        {
            throw new ArgumentNullException(nameof(decision));
        }

        if (decision.IsAllowed || decision.Trip is null)
        {
            throw new ArgumentException("Decision must represent a refused call.", nameof(decision));
        }

        CircuitBreakerTrip trip = decision.Trip;
        int retryAfterSeconds = Math.Max(1, (int)Math.Ceiling(decision.RemainingCooldown.TotalSeconds));
        return new ToolError(
            ErrorCodes.CircuitOpen,
            trip.FormatAiMessage(),
            CircuitBreakerTrip.FormatAiHint(decision.RemainingCooldown),
            ErrorDetails.Technical(
                ("reason", trip.ReasonCode),
                ("tool", trip.Tool),
                ("count", trip.ObservedCount.ToString(CultureInfo.InvariantCulture)),
                ("threshold", trip.Threshold.ToString(CultureInfo.InvariantCulture)),
                ("retryAfterSeconds", retryAfterSeconds.ToString(CultureInfo.InvariantCulture))),
            callId);
    }

    private CircuitBreakerSettings GetValidatedSettings() =>
        _settingsProvider() ?? CircuitBreakerSettings.Default;

    private bool IsOpenUnlocked(DateTimeOffset now)
    {
        if (_openUntilUtc is not { } openUntil || _currentTrip is null)
        {
            return false;
        }

        if (now < openUntil)
        {
            return true;
        }

        ResetStateUnlocked();
        return false;
    }

    private CircuitBreakerTrip OpenUnlocked(
        CircuitBreakerTripReason reason,
        string tool,
        int observedCount,
        int threshold,
        DateTimeOffset now,
        TimeSpan cooldown)
    {
        DateTimeOffset openUntil = now + cooldown;
        var trip = new CircuitBreakerTrip(
            Guid.NewGuid().ToString("N"),
            reason,
            tool,
            observedCount,
            threshold,
            now,
            openUntil);
        _currentTrip = trip;
        _openUntilUtc = openUntil;
        return trip;
    }

    /// <summary>
    /// Called after a write succeeded: the model changed, so repeating an earlier read (for example
    /// <c>list_levels</c> after each step) is progress, not a loop. Clears the identical-call history of every
    /// other call; the write's own history is kept so the same write repeated in a loop still trips.
    /// </summary>
    /// <param name="tool">Tool name of the successful write.</param>
    /// <param name="argumentsHash">Arguments hash of the successful write.</param>
    public void NotifyModelChanged(string tool, string argumentsHash)
    {
        string keep = tool + "\n" + argumentsHash;
        DateTimeOffset now = _utcNow();
        lock (_gate)
        {
            if (!_writeTimestamps.TryGetValue(keep, out Queue<DateTimeOffset>? writes))
            {
                writes = new Queue<DateTimeOffset>();
                _writeTimestamps[keep] = writes;
            }

            writes.Enqueue(now);

            if (_identicalCallTimestamps.TryGetValue(keep, out Queue<DateTimeOffset>? own))
            {
                _identicalCallTimestamps.Clear();
                _identicalCallTimestamps[keep] = own;
            }
            else
            {
                _identicalCallTimestamps.Clear();
            }
        }
    }

    private void ResetStateUnlocked()
    {
        _currentTrip = null;
        _openUntilUtc = null;
        _allCallTimestamps.Clear();
        _identicalCallTimestamps.Clear();
        _writeTimestamps.Clear();
        _consecutiveFailures.Clear();
    }

    private void PruneWindowsUnlocked(DateTimeOffset now)
    {
        DateTimeOffset rateCutoff = now - CircuitBreakerSettings.RateWindow;
        while (_allCallTimestamps.Count > 0 && _allCallTimestamps.Peek() <= rateCutoff)
        {
            _ = _allCallTimestamps.Dequeue();
        }

        DateTimeOffset identicalCutoff = now - CircuitBreakerSettings.IdenticalCallWindow;
        PruneHistory(_identicalCallTimestamps, identicalCutoff);
        PruneHistory(_writeTimestamps, identicalCutoff);
    }

    private static void PruneHistory(Dictionary<string, Queue<DateTimeOffset>> history, DateTimeOffset cutoff)
    {
        if (history.Count == 0)
        {
            return;
        }

        List<string>? emptyKeys = null;
        foreach (KeyValuePair<string, Queue<DateTimeOffset>> pair in history)
        {
            Queue<DateTimeOffset> timestamps = pair.Value;
            while (timestamps.Count > 0 && timestamps.Peek() <= cutoff)
            {
                _ = timestamps.Dequeue();
            }

            if (timestamps.Count == 0)
            {
                emptyKeys ??= [];
                emptyKeys.Add(pair.Key);
            }
        }

        if (emptyKeys is not null)
        {
            for (int i = 0; i < emptyKeys.Count; i++)
            {
                _ = history.Remove(emptyKeys[i]);
            }
        }
    }
}

/// <summary>
/// Thread-safe observable state of the server's circuit breaker as mirrored in the Revit window.
/// Automatically expires when <see cref="CircuitBreakerTrip.OpenUntilUtc"/> passes.
/// </summary>
public sealed class CircuitBreakerMonitor
{
    private readonly object _gate = new();
    private readonly Func<DateTimeOffset> _utcNow;
    private CircuitBreakerTrip? _activeTrip;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="utcNow">Optional UTC clock for deterministic tests; defaults to <see cref="DateTimeOffset.UtcNow"/>.</param>
    public CircuitBreakerMonitor(Func<DateTimeOffset>? utcNow = null)
    {
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
    }

    /// <summary>Raised whenever the mirrored circuit state changes (non-null trip when opened, null when closed or re-armed).</summary>
    public event EventHandler<CircuitBreakerTrip?>? StateChanged;

    /// <summary>Gets the active trip when the circuit is still within its cooldown, else null.</summary>
    public CircuitBreakerTrip? ActiveTrip
    {
        get
        {
            DateTimeOffset now = _utcNow();
            lock (_gate)
            {
                if (_activeTrip is null)
                {
                    return null;
                }

                if (now >= _activeTrip.OpenUntilUtc)
                {
                    _activeTrip = null;
                    return null;
                }

                return _activeTrip;
            }
        }
    }

    /// <summary>Gets a value indicating whether the circuit is currently open.</summary>
    public bool IsOpen => ActiveTrip is not null;

    /// <summary>Gets the remaining cooldown duration, or <see cref="TimeSpan.Zero"/> when closed.</summary>
    public TimeSpan RemainingCooldown
    {
        get
        {
            CircuitBreakerTrip? trip = ActiveTrip;
            if (trip is null)
            {
                return TimeSpan.Zero;
            }

            TimeSpan remaining = trip.OpenUntilUtc - _utcNow();
            return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
        }
    }

    /// <summary>Records an open trip reported by the MCP server.</summary>
    /// <param name="trip">The trip event.</param>
    public void ReportTrip(CircuitBreakerTrip trip)
    {
        if (trip is null)
        {
            throw new ArgumentNullException(nameof(trip));
        }

        lock (_gate)
        {
            _activeTrip = trip;
        }

        StateChanged?.Invoke(this, trip);
    }

    /// <summary>Clears the active trip (when re-armed or closed by the server).</summary>
    public void Clear()
    {
        bool hadTrip;
        lock (_gate)
        {
            hadTrip = _activeTrip is not null;
            _activeTrip = null;
        }

        if (hadTrip)
        {
            StateChanged?.Invoke(this, null);
        }
    }
}

/// <summary>Re-arms connected MCP server circuit breakers from the Revit window.</summary>
public interface ICircuitBreakerRearmer
{
    /// <summary>Sends a re-arm signal to connected MCP servers and clears the local state.</summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>True when at least one server was notified or local state was cleared.</returns>
    Task<bool> RearmAsync(CancellationToken cancellationToken);
}

/// <summary>Internal IPC method names used to synchronize circuit breaker state between <c>BIMproxy.Server</c> and <c>BIMproxy.Revit</c>.</summary>
public static class CircuitBreakerProtocol
{
    /// <summary>Server-to-Revit request notifying the window that the circuit breaker opened or closed.</summary>
    public const string StateMethod = "bimproxy/circuit/state";

    /// <summary>Revit-to-Server request asking the server to re-arm its circuit breaker immediately.</summary>
    public const string RearmMethod = "bimproxy/circuit/rearm";
}

/// <summary>IPC payload sent from the server to Revit when the circuit breaker opens or closes.</summary>
/// <param name="IsOpen">True when the circuit opened; false when it closed.</param>
/// <param name="TripId">Unique trip identifier when open.</param>
/// <param name="Reason">Wire reason code when open.</param>
/// <param name="Tool">Tool name that tripped the breaker when open.</param>
/// <param name="ObservedCount">Observed count when open.</param>
/// <param name="Threshold">Configured threshold when open.</param>
/// <param name="OpenedAtUtc">UTC timestamp when opened.</param>
/// <param name="OpenUntilUtc">UTC timestamp when cooldown ends.</param>
public sealed record CircuitBreakerStateNotification(
    bool IsOpen,
    string? TripId,
    string? Reason,
    string? Tool,
    int ObservedCount,
    int Threshold,
    DateTimeOffset? OpenedAtUtc,
    DateTimeOffset? OpenUntilUtc)
{
    /// <summary>Creates a closed-state notification payload.</summary>
    public static CircuitBreakerStateNotification Closed { get; } = new(false, null, null, null, 0, 0, null, null);
}

/// <summary>Acknowledgement returned by Revit for <see cref="CircuitBreakerProtocol.StateMethod"/>.</summary>
/// <param name="Received">Always true.</param>
public sealed record CircuitBreakerAck(bool Received);

/// <summary>Result returned by the server for <see cref="CircuitBreakerProtocol.RearmMethod"/>.</summary>
/// <param name="Rearmed">True if the circuit was open and has now been closed.</param>
public sealed record CircuitBreakerRearmResult(bool Rearmed);

/// <summary>Source-generated JSON context for circuit breaker IPC payloads.</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = false)]
[JsonSerializable(typeof(CircuitBreakerStateNotification))]
[JsonSerializable(typeof(CircuitBreakerAck))]
[JsonSerializable(typeof(CircuitBreakerRearmResult))]
public sealed partial class CircuitBreakerJsonContext : JsonSerializerContext;
