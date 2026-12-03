// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using BIMproxy.Contracts.Model;

namespace BIMproxy.Core.Errors;

/// <summary>
/// An expected, user-facing failure (bad arguments, Revit busy, no document...). It becomes a structured
/// <c>ToolError</c> for the AI. Any other exception is a bug and becomes <c>internal_error</c>.
/// </summary>
public sealed class BimproxyException : Exception
{
    /// <summary>Initializes a new instance.</summary>
    /// <param name="code">Error code from <c>ErrorCodes</c>.</param>
    /// <param name="message">What went wrong. Must not contain model text.</param>
    /// <param name="hint">What to do next, or null.</param>
    /// <param name="details">Structured details, or null. Values are model text, rendered by the egress filter.</param>
    public BimproxyException(string code, string message, string? hint = null, IReadOnlyDictionary<string, ModelText>? details = null)
        : base(message)
    {
        Code = code ?? throw new ArgumentNullException(nameof(code));
        Hint = hint;
        Details = details;
    }

    /// <summary>Initializes a new instance wrapping an inner exception.</summary>
    /// <param name="code">Error code from <c>ErrorCodes</c>.</param>
    /// <param name="message">What went wrong. Must not contain model text.</param>
    /// <param name="hint">What to do next, or null.</param>
    /// <param name="innerException">The underlying exception.</param>
    public BimproxyException(string code, string message, string? hint, Exception innerException)
        : base(message, innerException)
    {
        Code = code ?? throw new ArgumentNullException(nameof(code));
        Hint = hint;
    }

    /// <summary>Gets the error code.</summary>
    public string Code { get; }

    /// <summary>Gets the hint.</summary>
    public string? Hint { get; }

    /// <summary>Gets the structured details.</summary>
    public IReadOnlyDictionary<string, ModelText>? Details { get; }
}
