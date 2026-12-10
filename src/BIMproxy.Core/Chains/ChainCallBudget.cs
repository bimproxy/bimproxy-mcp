// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Globalization;
using BIMproxy.Contracts.Responses;
using BIMproxy.Core.Errors;

namespace BIMproxy.Core.Chains;

/// <summary>
/// Counts the inner calls of one <c>read_chain</c> call against <see cref="BimproxyLimits.MaxChainInnerCalls"/>
/// (ADR 0030 §6): every page and every <c>ids</c> split is one call. Reserve before calling, never after.
/// Not thread safe: a chain runs its inner calls one after the other.
/// </summary>
public sealed class ChainCallBudget
{
    private readonly int _maxCalls;

    /// <summary>Initializes a budget of <see cref="BimproxyLimits.MaxChainInnerCalls"/> calls.</summary>
    public ChainCallBudget()
        : this(BimproxyLimits.MaxChainInnerCalls)
    {
    }

    internal ChainCallBudget(int maxCalls)
    {
        if (maxCalls < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxCalls), "A chain allows at least one call.");
        }

        _maxCalls = maxCalls;
    }

    /// <summary>Gets the number of calls reserved so far.</summary>
    public int Used { get; private set; }

    /// <summary>Gets the number of calls still available.</summary>
    public int Remaining => _maxCalls - Used;

    /// <summary>Reserves <paramref name="calls"/> inner calls, or fails with <c>limit_exceeded</c> and reserves nothing.</summary>
    /// <param name="step">1-based step that needs the calls, for the message.</param>
    /// <param name="calls">Number of calls, at least 1.</param>
    public void Reserve(int step, int calls)
    {
        if (calls < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(calls), "Reserve at least one call.");
        }

        if (calls > Remaining)
        {
            throw new BimproxyException(
                ErrorCodes.LimitExceeded,
                string.Format(
                    CultureInfo.InvariantCulture,
                    "Step {0} needs {1} more inner call(s); a chain makes at most {2} ({3} already used).",
                    step,
                    calls,
                    _maxCalls,
                    Used),
                "Narrow the steps (filters, category, level, fewer ids) or split the request into several chains.",
                Privacy.ErrorDetails.Technical(("step", step.ToString(CultureInfo.InvariantCulture))));
        }

        Used += calls;
    }
}
