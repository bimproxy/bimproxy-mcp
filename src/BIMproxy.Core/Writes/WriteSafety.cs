// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BIMproxy.Core.Idempotency;

namespace BIMproxy.Core.Writes;

/// <summary>
/// Compact description of the plan a user confirmed or approved (ADR 0020 §4): the expected counts, the sensitive deleted kinds
/// and a hash of the plan summary. When the call is replayed with the confirmation and its new plan <see cref="Exceeds"/> the
/// approved one, the user is asked again.
/// </summary>
/// <param name="Create">Elements created.</param>
/// <param name="Modify">Elements modified.</param>
/// <param name="Delete">Elements deleted.</param>
/// <param name="Kinds">Sensitive element kinds among the deletions.</param>
/// <param name="SummaryHash">First 8 hexadecimal characters of the SHA-256 of the plan summary.</param>
public sealed record PlanFingerprint(int Create, int Modify, int Delete, SensitiveDeletedKinds Kinds, string SummaryHash)
{
    /// <summary>Builds the fingerprint of a counted impact.</summary>
    /// <param name="impact">The impact of the plan (without cumulative additions).</param>
    /// <returns>The fingerprint.</returns>
    public static PlanFingerprint From(WriteImpact impact)
    {
        if (impact is null)
        {
            throw new ArgumentNullException(nameof(impact));
        }

        return new PlanFingerprint(impact.CreateCount, impact.ModifyCount, impact.DeleteCount, impact.DeletedKinds, HashSummary(impact.Summary));
    }

    /// <summary>Tells whether this plan is larger than the one that was approved.</summary>
    /// <param name="approved">The approved fingerprint.</param>
    /// <returns>True when any count is larger or a sensitive kind of deletion was added.</returns>
    public bool Exceeds(PlanFingerprint approved)
    {
        if (approved is null)
        {
            throw new ArgumentNullException(nameof(approved));
        }

        return Create > approved.Create
            || Modify > approved.Modify
            || Delete > approved.Delete
            || (Kinds & ~approved.Kinds) != SensitiveDeletedKinds.None;
    }

    /// <inheritdoc />
    public override string ToString() =>
        string.Format(CultureInfo.InvariantCulture, "c{0}:m{1}:d{2}:k{3}:{4}", Create, Modify, Delete, (int)Kinds, SummaryHash);

    private static string HashSummary(string? summary)
    {
        using var sha = SHA256.Create();
        byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(summary ?? string.Empty));
        var builder = new StringBuilder(8);
        for (int i = 0; i < 4; i++)
        {
            _ = builder.Append(hash[i].ToString("x2", CultureInfo.InvariantCulture));
        }

        return builder.ToString();
    }
}

/// <summary>
/// Remembers, for a short time, the plan the user was asked to confirm, under the call id (a confirmation replays the same call)
/// and under a hash of the arguments (an AI that retries with <c>confirm: true</c> starts a new call). The first key that is known
/// wins when the confirmation is checked.
/// </summary>
public sealed class PlanApprovalLedger
{
    /// <summary>How long a recorded plan stays valid (10 minutes).</summary>
    public static readonly TimeSpan DefaultLifetime = TimeSpan.FromMinutes(10);

    private const int Capacity = 256;

    private readonly object _gate = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly TimeSpan _lifetime;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="utcNow">Optional clock for tests.</param>
    /// <param name="lifetime">Optional lifetime of a recorded plan.</param>
    public PlanApprovalLedger(Func<DateTimeOffset>? utcNow = null, TimeSpan? lifetime = null)
    {
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        _lifetime = lifetime ?? DefaultLifetime;
    }

    /// <summary>Builds the key of a call.</summary>
    /// <param name="callId">Call id.</param>
    /// <returns>The key.</returns>
    public static string CallKey(string callId) => "call:" + callId;

    /// <summary>Builds the key of a request.</summary>
    /// <param name="documentId">Document id.</param>
    /// <param name="tool">Tool name.</param>
    /// <param name="canonicalRequestHash">Hash of the canonical request without <c>confirm</c>, <c>idempotencyKey</c> and <c>modelVersion</c>.</param>
    /// <returns>The key.</returns>
    public static string ArgumentsKey(string documentId, string tool, string canonicalRequestHash) =>
        "args:" + documentId + ":" + tool + ":" + canonicalRequestHash;

    /// <summary>Hashes a request so that a retry of the same change gives the same value whatever its confirmation or model version.</summary>
    /// <param name="request">The request as JSON.</param>
    /// <returns>The first 16 hexadecimal characters of the SHA-256 of the canonical request.</returns>
    public static string HashRequest(JsonElement request)
    {
        string canonical = IdempotencyCoordinator.CanonicalizeArguments(request, "modelVersion", "dryRun");
        using var sha = SHA256.Create();
        byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(canonical));
        var builder = new StringBuilder(16);
        for (int i = 0; i < 8; i++)
        {
            _ = builder.Append(hash[i].ToString("x2", CultureInfo.InvariantCulture));
        }

        return builder.ToString();
    }

    /// <summary>Records the plan the user is asked to confirm.</summary>
    /// <param name="fingerprint">The plan.</param>
    /// <param name="keys">Keys to record it under.</param>
    public void Record(PlanFingerprint fingerprint, params string[] keys)
    {
        if (fingerprint is null)
        {
            throw new ArgumentNullException(nameof(fingerprint));
        }

        if (keys is null)
        {
            throw new ArgumentNullException(nameof(keys));
        }

        lock (_gate)
        {
            DateTimeOffset now = _utcNow();
            Prune(now);
            foreach (string key in keys)
            {
                _entries[key] = new Entry(fingerprint, now + _lifetime);
            }
        }
    }

    /// <summary>Returns the plan that was shown to the user under the first of the keys that is known.</summary>
    /// <param name="keys">Keys in order of preference.</param>
    /// <returns>The recorded plan, or null when none is known (the confirmation did not follow a prompt of this session).</returns>
    public PlanFingerprint? TryGet(params string[] keys)
    {
        if (keys is null)
        {
            throw new ArgumentNullException(nameof(keys));
        }

        lock (_gate)
        {
            DateTimeOffset now = _utcNow();
            foreach (string key in keys)
            {
                if (_entries.TryGetValue(key, out Entry? entry) && entry.ExpiresAtUtc > now)
                {
                    return entry.Fingerprint;
                }
            }

            return null;
        }
    }

    private void Prune(DateTimeOffset now)
    {
        if (_entries.Count < Capacity)
        {
            return;
        }

        foreach (string key in _entries.Where(pair => pair.Value.ExpiresAtUtc <= now).Select(pair => pair.Key).ToList())
        {
            _ = _entries.Remove(key);
        }

        if (_entries.Count >= Capacity)
        {
            foreach (string key in _entries.OrderBy(pair => pair.Value.ExpiresAtUtc).Take(Capacity / 4).Select(pair => pair.Key).ToList())
            {
                _ = _entries.Remove(key);
            }
        }
    }

    private sealed record Entry(PlanFingerprint Fingerprint, DateTimeOffset ExpiresAtUtc);
}

/// <summary>
/// Rolling per-document window of the deletions and modifications that writes already made (ADR 0020 §3). They are added to the
/// plan of the next call before the thresholds are applied, so a big change split into many small calls still asks for
/// confirmation.
/// </summary>
public sealed class CumulativeWriteTracker
{
    private const int MaxEntriesPerDocument = 1000;

    private static readonly TimeSpan Retention = TimeSpan.FromHours(1);

    private readonly object _gate = new();
    private readonly Dictionary<string, List<Entry>> _byDocument = new(StringComparer.Ordinal);
    private readonly Func<DateTimeOffset> _utcNow;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="utcNow">Optional clock for tests.</param>
    public CumulativeWriteTracker(Func<DateTimeOffset>? utcNow = null)
    {
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
    }

    /// <summary>Records the elements a committed write modified and deleted.</summary>
    /// <param name="documentId">Document id.</param>
    /// <param name="modified">Elements modified.</param>
    /// <param name="deleted">Elements deleted.</param>
    public void Record(string documentId, int modified, int deleted)
    {
        if (string.IsNullOrEmpty(documentId) || (modified <= 0 && deleted <= 0))
        {
            return;
        }

        lock (_gate)
        {
            DateTimeOffset now = _utcNow();
            if (!_byDocument.TryGetValue(documentId, out List<Entry>? entries))
            {
                entries = [];
                _byDocument[documentId] = entries;
            }

            _ = entries.RemoveAll(entry => now - entry.AtUtc > Retention);
            if (entries.Count >= MaxEntriesPerDocument)
            {
                entries.RemoveAt(0);
            }

            entries.Add(new Entry(now, Math.Max(0, modified), Math.Max(0, deleted)));
        }
    }

    /// <summary>Returns the modifications and deletions recorded within the window.</summary>
    /// <param name="documentId">Document id.</param>
    /// <param name="window">Length of the window.</param>
    /// <returns>The sums.</returns>
    public (int Modified, int Deleted) GetRecent(string documentId, TimeSpan window)
    {
        lock (_gate)
        {
            if (!_byDocument.TryGetValue(documentId, out List<Entry>? entries))
            {
                return (0, 0);
            }

            DateTimeOffset now = _utcNow();
            long modified = 0;
            long deleted = 0;
            foreach (Entry entry in entries)
            {
                if (now - entry.AtUtc <= window)
                {
                    modified += entry.Modified;
                    deleted += entry.Deleted;
                }
            }

            return ((int)Math.Min(int.MaxValue, modified), (int)Math.Min(int.MaxValue, deleted));
        }
    }

    /// <summary>Forgets the history of every document (development and test hook).</summary>
    public void ClearAll()
    {
        lock (_gate)
        {
            _byDocument.Clear();
        }
    }

    /// <summary>Forgets the history of a document (closed document).</summary>
    /// <param name="documentId">Document id.</param>
    public void Clear(string documentId)
    {
        lock (_gate)
        {
            _ = _byDocument.Remove(documentId);
        }
    }

    private sealed record Entry(DateTimeOffset AtUtc, int Modified, int Deleted);
}

/// <summary>Per-process state of the write pipeline that spans calls: the plan the user confirmed and the cumulative window.</summary>
public sealed class WriteSafetyState
{
    /// <summary>Gets the plans the users were asked to confirm.</summary>
    public PlanApprovalLedger Plans { get; } = new();

    /// <summary>Gets the rolling window of modifications and deletions.</summary>
    public CumulativeWriteTracker Cumulative { get; } = new();

    /// <summary>Gets the report of the last write of the session (failures and warnings Revit raised).</summary>
    public LastWriteLog LastWrite { get; } = new();
}

/// <summary>Per-open generation of documents (ADR 0020 §2): a closed and reopened document is a new generation.</summary>
public sealed class OpenGenerationRegistry
{
    private readonly object _gate = new();
    private readonly Dictionary<string, string> _generations = new(StringComparer.Ordinal);

    /// <summary>Starts a new generation for a document that was just opened.</summary>
    /// <param name="documentId">Document id.</param>
    /// <returns>The new generation.</returns>
    public string Open(string documentId)
    {
        string generation = NewGeneration();
        lock (_gate)
        {
            _generations[documentId] = generation;
        }

        return generation;
    }

    /// <summary>Returns the generation of a document, starting one when the document was opened before BIMproxy was watching.</summary>
    /// <param name="documentId">Document id.</param>
    /// <returns>The generation.</returns>
    public string Get(string documentId)
    {
        lock (_gate)
        {
            if (_generations.TryGetValue(documentId, out string? generation))
            {
                return generation;
            }

            generation = NewGeneration();
            _generations[documentId] = generation;
            return generation;
        }
    }

    /// <summary>Forgets the generation of a closed document, so that the next open starts a new one.</summary>
    /// <param name="documentId">Document id.</param>
    public void Close(string documentId)
    {
        lock (_gate)
        {
            _ = _generations.Remove(documentId);
        }
    }

    private static string NewGeneration() => Guid.NewGuid().ToString("N").Substring(0, 8);
}
