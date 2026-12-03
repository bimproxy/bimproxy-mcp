// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using BIMproxy.Contracts.Responses;
using BIMproxy.Core.Errors;

namespace BIMproxy.Core.Access;

/// <summary>
/// Controls whether AI tool calls are allowed to run in the current Revit session.
/// Turning access off refuses every call immediately without dropping the MCP connection.
/// Not persisted: always enabled at every Revit start.
/// </summary>
public interface IAiAccessGate
{
    /// <summary>Gets a value indicating whether AI access is currently enabled.</summary>
    bool IsEnabled { get; }

    /// <summary>Raised when <see cref="IsEnabled"/> changes.</summary>
    event EventHandler<bool>? Changed;

    /// <summary>Enables or disables AI access.</summary>
    /// <param name="enabled">True to allow AI calls; false to refuse all calls.</param>
    void SetEnabled(bool enabled);
}

/// <summary>Thread-safe default implementation of <see cref="IAiAccessGate"/>.</summary>
public sealed class AiAccessGate : IAiAccessGate
{
    /// <summary>Structured error message returned when AI access is turned off.</summary>
    public const string RefusalMessage = "AI access is turned off in Revit.";

    /// <summary>Actionable hint returned when AI access is turned off.</summary>
    public const string RefusalHint = "Ask the user to turn AI access back on in the BIMproxy panel.";

    private readonly object _gate = new();
    private bool _isEnabled;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="initialEnabled">Initial state; defaults to <see langword="true"/>.</param>
    public AiAccessGate(bool initialEnabled = true)
    {
        _isEnabled = initialEnabled;
    }

    /// <inheritdoc />
    public event EventHandler<bool>? Changed;

    /// <inheritdoc />
    public bool IsEnabled
    {
        get
        {
            lock (_gate)
            {
                return _isEnabled;
            }
        }
    }

    /// <inheritdoc />
    public void SetEnabled(bool enabled)
    {
        lock (_gate)
        {
            if (_isEnabled == enabled)
            {
                return;
            }

            _isEnabled = enabled;
        }

        Changed?.Invoke(this, enabled);
    }

    /// <summary>Evaluates the gate and returns the refusal exception when AI access is off, or null when allowed.</summary>
    /// <param name="gate">The AI access gate.</param>
    /// <returns>A <see cref="BimproxyException"/> with code <see cref="ErrorCodes.AiAccessOff"/> when disabled; otherwise null.</returns>
    public static BimproxyException? Evaluate(IAiAccessGate gate)
    {
        if (gate is null)
        {
            throw new ArgumentNullException(nameof(gate));
        }

        return gate.IsEnabled ? null : CreateRefusalException();
    }

    /// <summary>Creates the structured refusal exception for <see cref="ErrorCodes.AiAccessOff"/>.</summary>
    /// <returns>The refusal exception.</returns>
    public static BimproxyException CreateRefusalException() =>
        new(ErrorCodes.AiAccessOff, RefusalMessage, RefusalHint);
}
