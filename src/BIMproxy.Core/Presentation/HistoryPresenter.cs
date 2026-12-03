// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using BIMproxy.Contracts.Responses;
using BIMproxy.Core.Audit;

namespace BIMproxy.Core.Presentation;

/// <summary>Calendar day bucket for grouped history lists.</summary>
public enum DayGroupKind
{
    /// <summary>Same local calendar date as today.</summary>
    Today,

    /// <summary>Previous local calendar date.</summary>
    Yesterday,

    /// <summary>An earlier calendar date.</summary>
    Date,
}

/// <summary>Relative time granularity for localizable time labels.</summary>
public enum RelativeTimeUnit
{
    /// <summary>Under one minute ago.</summary>
    JustNow,

    /// <summary>Minutes ago (1–59).</summary>
    Minutes,

    /// <summary>Hours ago (1–23).</summary>
    Hours,

    /// <summary>Previous local calendar day.</summary>
    Yesterday,

    /// <summary>Two or more days ago (format <see cref="RelativeTimeValue.Timestamp"/> as a short date).</summary>
    Date,
}

/// <summary>Structured relative time value ready for localized formatting.</summary>
/// <param name="Unit">Granularity bucket.</param>
/// <param name="Count">Numeric value for <see cref="RelativeTimeUnit.Minutes"/> and <see cref="RelativeTimeUnit.Hours"/>.</param>
/// <param name="Timestamp">Local timestamp for date fallback.</param>
public sealed record RelativeTimeValue(RelativeTimeUnit Unit, int Count, DateTimeOffset Timestamp);

/// <summary>A group of audit records sharing the same local calendar day.</summary>
/// <param name="Kind">Whether this day is Today, Yesterday, or an earlier Date.</param>
/// <param name="Date">The local calendar date (time component is 00:00:00).</param>
/// <param name="Records">Records for that day, in the same order as the input (newest first).</param>
public sealed record HistoryDayGroup(DayGroupKind Kind, DateTime Date, IReadOnlyList<AuditRecord> Records);

/// <summary>Pure filtering, day grouping, duration, relative-time, and JSON formatting helpers for audit history.</summary>
public static class HistoryPresenter
{
    /// <summary>
    /// Gets a value indicating whether the user lists (History) show this entry: read-only calls of known test clients
    /// and the confirm handshake (<c>confirmation_required</c>) stay in the journal but are not listed. Calls that change the model are always listed.
    /// </summary>
    /// <param name="entry">Audit entry.</param>
    /// <returns>True when the entry is listed.</returns>
    public static bool IsListedForUser(AuditEntry entry)
    {
        if (entry is null)
        {
            throw new ArgumentNullException(nameof(entry));
        }

        return !ClientDisplayName.IsHiddenCall(entry.ClientName, entry.Tool)
            && ErrorPresentation.Classify(entry.ErrorCode) != ErrorKind.Handshake;
    }

    /// <summary>
    /// Filters audit records by search query against the tool name and error code (case-insensitive).
    /// An empty or whitespace query returns all records unchanged.
    /// </summary>
    /// <param name="records">Audit records to filter.</param>
    /// <param name="query">Optional search query.</param>
    /// <returns>Matching records in their original order.</returns>
    public static IReadOnlyList<AuditRecord> Filter(IReadOnlyList<AuditRecord> records, string? query)
    {
        if (records is null)
        {
            throw new ArgumentNullException(nameof(records));
        }

        if (string.IsNullOrWhiteSpace(query))
        {
            return records;
        }

        string needle = query!.Trim();
        var filtered = new List<AuditRecord>(records.Count);
        for (int i = 0; i < records.Count; i++)
        {
            AuditRecord record = records[i];
            if (ContainsIgnoreCase(record.Entry.Tool, needle)
                || ContainsIgnoreCase(record.Entry.ErrorCode, needle))
            {
                filtered.Add(record);
            }
        }

        return filtered;
    }

    /// <summary>Groups audit records by local calendar day relative to <paramref name="now"/>, preserving newest-first order.</summary>
    /// <param name="records">Audit records (newest first).</param>
    /// <param name="now">Reference current time (with local offset).</param>
    /// <returns>Ordered list of day groups.</returns>
    public static IReadOnlyList<HistoryDayGroup> GroupByDay(IReadOnlyList<AuditRecord> records, DateTimeOffset now)
    {
        if (records is null)
        {
            throw new ArgumentNullException(nameof(records));
        }

        if (records.Count == 0)
        {
            return Array.Empty<HistoryDayGroup>();
        }

        TimeSpan offset = now.Offset;
        DateTime today = now.Date;
        DateTime yesterday = today.AddDays(-1);

        var groups = new List<HistoryDayGroup>();
        DateTime? currentDate = null;
        List<AuditRecord>? currentBucket = null;

        for (int i = 0; i < records.Count; i++)
        {
            AuditRecord record = records[i];
            DateTime recordDate = record.Entry.Timestamp.ToOffset(offset).Date;
            if (currentDate != recordDate)
            {
                currentDate = recordDate;
                currentBucket = [];
                DayGroupKind kind = recordDate == today
                    ? DayGroupKind.Today
                    : recordDate == yesterday
                        ? DayGroupKind.Yesterday
                        : DayGroupKind.Date;
                groups.Add(new HistoryDayGroup(kind, recordDate, currentBucket));
            }

            currentBucket!.Add(record);
        }

        return groups;
    }

    /// <summary>Maps an <see cref="AuditEntry"/> outcome to its <see cref="UiState"/>.</summary>
    /// <param name="entry">Audit entry.</param>
    /// <returns><see cref="UiState.Completed"/>, <see cref="UiState.Cancelled"/>, or <see cref="UiState.Error"/>.</returns>
    public static UiState ResolveState(AuditEntry entry)
    {
        if (entry is null)
        {
            throw new ArgumentNullException(nameof(entry));
        }

        if (!entry.IsError)
        {
            return UiState.Completed;
        }

        return string.Equals(entry.ErrorCode, ErrorCodes.Cancelled, StringComparison.Ordinal)
            ? UiState.Cancelled
            : UiState.Error;
    }

    /// <summary>Computes a structured relative time relative to <paramref name="now"/>.</summary>
    /// <param name="timestamp">Timestamp of the event.</param>
    /// <param name="now">Reference current time (with local offset).</param>
    /// <returns>The relative time value.</returns>
    public static RelativeTimeValue ComputeRelativeTime(DateTimeOffset timestamp, DateTimeOffset now)
    {
        DateTimeOffset localTimestamp = timestamp.ToOffset(now.Offset);
        TimeSpan elapsed = now - localTimestamp;
        if (elapsed < TimeSpan.FromMinutes(1))
        {
            return new RelativeTimeValue(RelativeTimeUnit.JustNow, 0, localTimestamp);
        }

        if (elapsed < TimeSpan.FromHours(1))
        {
            int minutes = Math.Max(1, (int)elapsed.TotalMinutes);
            return new RelativeTimeValue(RelativeTimeUnit.Minutes, minutes, localTimestamp);
        }

        if (localTimestamp.Date == now.Date)
        {
            int hours = Math.Max(1, (int)elapsed.TotalHours);
            return new RelativeTimeValue(RelativeTimeUnit.Hours, hours, localTimestamp);
        }

        if (localTimestamp.Date == now.Date.AddDays(-1))
        {
            return new RelativeTimeValue(RelativeTimeUnit.Yesterday, 1, localTimestamp);
        }

        return new RelativeTimeValue(RelativeTimeUnit.Date, 0, localTimestamp);
    }

    /// <summary>Formats a duration in milliseconds as a concise string (e.g. <c>38 ms</c> or <c>1.4 s</c>).</summary>
    /// <param name="durationMs">Duration in milliseconds.</param>
    /// <param name="culture">Culture for decimal formatting; defaults to <see cref="CultureInfo.InvariantCulture"/>.</param>
    /// <returns>The formatted duration.</returns>
    public static string FormatDuration(long durationMs, CultureInfo? culture = null)
    {
        CultureInfo effective = culture ?? CultureInfo.InvariantCulture;
        long clamped = Math.Max(0, durationMs);
        if (clamped < 1000)
        {
            return clamped.ToString(effective) + " ms";
        }

        double seconds = clamped / 1000.0;
        return seconds.ToString("0.0", effective) + " s";
    }

    /// <summary>Formats a <see cref="TimeSpan"/> as a concise duration string.</summary>
    /// <param name="duration">The duration.</param>
    /// <param name="culture">Culture for decimal formatting; defaults to <see cref="CultureInfo.InvariantCulture"/>.</param>
    /// <returns>The formatted duration.</returns>
    public static string FormatDuration(TimeSpan duration, CultureInfo? culture = null) =>
        FormatDuration((long)Math.Round(Math.Max(0, duration.TotalMilliseconds)), culture);

    /// <summary>Indents valid JSON for readability in the History detail pane; falls back to the raw string on invalid JSON.</summary>
    /// <param name="rawJson">Raw JSON stored in the audit journal.</param>
    /// <returns>Formatted JSON text.</returns>
    public static string FormatJson(string? rawJson)
    {
        if (string.IsNullOrWhiteSpace(rawJson))
        {
            return "{}";
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(rawJson!);
            using var buffer = new MemoryStream();
            using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
            {
                document.WriteTo(writer);
            }

            return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
        }
        catch (JsonException)
        {
            return rawJson!;
        }
    }

    private static bool ContainsIgnoreCase(string? source, string needle) =>
        !string.IsNullOrEmpty(source)
        && CultureInfo.InvariantCulture.CompareInfo.IndexOf(source!, needle, CompareOptions.OrdinalIgnoreCase) >= 0;
}
