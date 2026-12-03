// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using BIMproxy.Contracts.Model;

namespace BIMproxy.Contracts.Responses;

/// <summary>
/// Structured, actionable error returned to the AI (MCP <c>isError: true</c>).
/// </summary>
/// <param name="Code">Stable machine-readable code, see <see cref="ErrorCodes"/>.</param>
/// <param name="Message">What went wrong, written by BIMproxy.</param>
/// <param name="Hint">What the AI or the user should do next; null when there is nothing to do.</param>
/// <param name="Details">Optional structured details (e.g. valid values), as model text: rendered by the egress filter.</param>
/// <param name="CorrelationId">Identifier to find the matching entry in the local logs and audit journal.</param>
public sealed record ToolError(
    string Code,
    string Message,
    string? Hint,
    IReadOnlyDictionary<string, ModelText>? Details,
    string? CorrelationId);

/// <summary>Envelope of an error response: <c>{ "error": { ... } }</c>.</summary>
/// <param name="Error">The error.</param>
public sealed record ToolErrorResponse(ToolError Error);
