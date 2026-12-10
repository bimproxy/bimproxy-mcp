// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;

namespace BIMproxy.Revit.Tools;

/// <summary>What the audit journal needs to know about a call that waits for the user's approval in Revit.</summary>
public sealed record AwaitingApprovalCall(string ArgumentsJson, string? DocumentId, string? ProjectKey, string? ClientName);

/// <summary>Remembers, per call id, the arguments and document of the calls that wait for approval in Revit.</summary>
public sealed class AwaitingApprovalCalls
{
    private const int Capacity = 128;

    private readonly object _gate = new();
    private readonly Dictionary<string, (long Sequence, AwaitingApprovalCall Call)> _calls = new(StringComparer.Ordinal);
    private long _sequence;

    /// <summary>Remembers a call that waits for approval.</summary>
    public void Remember(string callId, AwaitingApprovalCall call)
    {
        if (string.IsNullOrEmpty(callId) || call is null)
        {
            return;
        }

        lock (_gate)
        {
            _calls[callId] = (++_sequence, call);
            if (_calls.Count <= Capacity)
            {
                return;
            }

            string? oldest = null;
            long oldestSequence = long.MaxValue;
            foreach (KeyValuePair<string, (long Sequence, AwaitingApprovalCall Call)> pair in _calls)
            {
                if (pair.Value.Sequence < oldestSequence)
                {
                    oldestSequence = pair.Value.Sequence;
                    oldest = pair.Key;
                }
            }

            if (oldest is not null)
            {
                _ = _calls.Remove(oldest);
            }
        }
    }

    /// <summary>Removes and returns what was remembered for a call.</summary>
    public AwaitingApprovalCall? Take(string callId)
    {
        lock (_gate)
        {
            if (!_calls.TryGetValue(callId, out (long Sequence, AwaitingApprovalCall Call) entry))
            {
                return null;
            }

            _ = _calls.Remove(callId);
            return entry.Call;
        }
    }
}
