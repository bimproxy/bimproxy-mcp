// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Core.Settings;

namespace BIMproxy.Core.Audit;

/// <summary>The audit entry of a change of the privacy level (ADR 0016): who (the Windows user), from which level to which, and when.</summary>
public static class PrivacyLevelAuditEntry
{
    /// <summary>Tool name of the audit entries written for a change of the privacy level.</summary>
    public const string Tool = "privacy_level";

    /// <summary>Builds the entry of a change; the same JSON is the arguments and the response.</summary>
    /// <param name="change">The change.</param>
    /// <param name="sessionId">Host instance id.</param>
    /// <param name="runningLevel">Level the session runs with (a change applies at the next start).</param>
    /// <returns>The audit entry.</returns>
    public static AuditEntry Build(PrivacyLevelChange change, string sessionId, PrivacyLevel runningLevel)
    {
        if (change is null)
        {
            throw new ArgumentNullException(nameof(change));
        }

        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            writer.WriteStartObject();
            writer.WriteString("user", change.WindowsUser);
            writer.WriteString("from", Name(change.From));
            writer.WriteString("to", Name(change.To));
            writer.WriteString("appliesAt", "next-revit-start");
            writer.WriteEndObject();
        }

        string json = Encoding.UTF8.GetString(buffer.ToArray());
        return new AuditEntry
        {
            Timestamp = change.At,
            SessionId = sessionId,
            CallId = Guid.NewGuid().ToString("N"),
            Tool = Tool,
            ToolVersion = 1,
            Risk = "Settings",
            Approval = "user",
            ArgumentsJson = json,
            ResponseJson = json,
            IsError = false,
            AffectedElements = Array.Empty<ElementRef>(),
            DurationMs = 0,
            PrivacyLevel = Name(runningLevel),
        };
    }

    private static string Name(PrivacyLevel level) => level.ToString().ToLowerInvariant();
}
