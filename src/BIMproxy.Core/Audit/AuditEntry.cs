// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using BIMproxy.Contracts.Model;

namespace BIMproxy.Core.Audit;

/// <summary>
/// One audited AI action: what the AI asked and what it received.
/// Sensitive values are stored as aliases, never in clear.
/// </summary>
public sealed record AuditEntry
{
    /// <summary>Gets the UTC timestamp of the start of the call.</summary>
    public required DateTimeOffset Timestamp { get; init; }

    /// <summary>Gets the host instance id (one per Revit session).</summary>
    public required string SessionId { get; init; }

    /// <summary>Gets the call id (also the correlation id given to the AI on errors).</summary>
    public required string CallId { get; init; }

    /// <summary>Gets the MCP client name, when known.</summary>
    public string? ClientName { get; init; }

    /// <summary>Gets the tool name.</summary>
    public required string Tool { get; init; }

    /// <summary>Gets the tool schema version.</summary>
    public required int ToolVersion { get; init; }

    /// <summary>Gets the risk level name.</summary>
    public required string Risk { get; init; }

    /// <summary>Gets the approval decision (e.g. "direct", "confirmed", "refused-policy").</summary>
    public required string Approval { get; init; }

    /// <summary>Gets the document id, when a document was targeted.</summary>
    public string? DocumentId { get; init; }

    /// <summary>Gets the document title, when a document was targeted.</summary>
    public string? DocumentTitle { get; init; }

    /// <summary>Gets the exact JSON arguments received.</summary>
    public required string ArgumentsJson { get; init; }

    /// <summary>Gets the exact content returned to the AI, serialized as JSON content blocks.</summary>
    public required string ResponseJson { get; init; }

    /// <summary>Whether the call failed.</summary>
    public required bool IsError { get; init; }

    /// <summary>Gets the error code, when the call failed.</summary>
    public string? ErrorCode { get; init; }

    /// <summary>
    /// Where an <c>internal_error</c> was thrown (exception type and first BIMproxy frame, never the message); omitted
    /// when null, so entries written before this field existed keep their hash.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ErrorSite { get; init; }

    /// <summary>Gets the elements affected (written) by the call; empty for reads.</summary>
    public IReadOnlyList<ElementRef> AffectedElements { get; init; } = [];

    /// <summary>Gets the duration of the call in milliseconds.</summary>
    public required long DurationMs { get; init; }

    /// <summary>
    /// Privacy level of the response (<c>strict</c>, <c>protected</c>, <c>open</c>); omitted when null, so entries
    /// written before this field existed keep their hash.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? PrivacyLevel { get; init; }

    /// <summary>
    /// Key of the project whose alias table filtered the response (local only: lets the History show real values next
    /// to aliases); omitted when null, so entries written before this field existed keep their hash.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ProjectKey { get; init; }

    /// <summary>
    /// Identifier of the <c>read_chain</c> call this entry is an inner call of (ADR 0030); omitted when null, so
    /// entries written before this field existed keep their hash.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ChainId { get; init; }

    /// <summary>1-based step of the chain this inner call ran; omitted when null.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? ChainStep { get; init; }

    /// <summary>
    /// The chain definition (steps and return clause as the AI sent them, never results), on the entry of the first
    /// inner call of the chain only; omitted when null.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ChainDefinitionJson { get; init; }
}

/// <summary>An audit entry as stored: sequence number and hash chain.</summary>
public sealed record AuditRecord(long Sequence, string PreviousHash, string Hash, AuditEntry Entry);
