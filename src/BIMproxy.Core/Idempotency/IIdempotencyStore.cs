// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;

namespace BIMproxy.Core.Idempotency;

/// <summary>Stored outcome of one completed write call keyed by its idempotency key (docs/adr/0020-write-pipeline.md §9).</summary>
/// <param name="Key">Idempotency key (client-supplied or server-derived).</param>
/// <param name="Tool">MCP tool name.</param>
/// <param name="RequestHash">SHA-256 hex hash of the tool name and canonical AI arguments (before alias rehydration, excluding <c>confirm</c>).</param>
/// <param name="ResultJson">Serialized <c>ToolCallResult</c> JSON (already egress-filtered).</param>
/// <param name="CreatedAtUtc">UTC creation timestamp.</param>
/// <param name="ExpiresAtUtc">UTC expiry timestamp (24 hours after creation by default).</param>
public sealed record IdempotencyRecord(
    string Key,
    string Tool,
    string RequestHash,
    string ResultJson,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset ExpiresAtUtc);

/// <summary>Persistent or in-memory store for idempotent write results.</summary>
public interface IIdempotencyStore
{
    /// <summary>Returns the non-expired record for <paramref name="key"/> at <paramref name="nowUtc"/>, or null.</summary>
    /// <param name="key">Idempotency key.</param>
    /// <param name="nowUtc">Current UTC timestamp.</param>
    /// <returns>The stored record, or null if missing or expired.</returns>
    IdempotencyRecord? TryGet(string key, DateTimeOffset nowUtc);

    /// <summary>Stores or replaces a completed write record.</summary>
    /// <param name="record">The record to store.</param>
    void Put(IdempotencyRecord record);

    /// <summary>Deletes all records expired at or before <paramref name="nowUtc"/>.</summary>
    /// <param name="nowUtc">Current UTC timestamp.</param>
    /// <returns>Number of purged records.</returns>
    int PurgeExpired(DateTimeOffset nowUtc);
}
