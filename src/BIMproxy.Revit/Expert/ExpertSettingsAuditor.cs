// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using BIMproxy.Contracts.Model;
using BIMproxy.Core.Audit;
using BIMproxy.Core.Expert;
using BIMproxy.Core.Settings;
using BIMproxy.Revit.Hosting;

namespace BIMproxy.Revit.Expert;

/// <summary>Writes every change of the expert settings to the audit journal (ADR 0027 §1): who changed what is part of the history.</summary>
public sealed class ExpertSettingsAuditor : IDisposable
{
    /// <summary>Tool name of the audit entries written for a change of the expert settings.</summary>
    public const string AuditTool = "expert_settings";

    private readonly BimproxySettingsStore _settings;
    private readonly IAuditJournal _journal;
    private readonly HostIdentity _identity;

    /// <summary>Initializes a new instance and starts listening to the settings.</summary>
    /// <param name="settings">Live settings.</param>
    /// <param name="journal">Audit journal.</param>
    /// <param name="identity">Host identity (session id of the entries).</param>
    public ExpertSettingsAuditor(BimproxySettingsStore settings, IAuditJournal journal, HostIdentity identity)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _journal = journal ?? throw new ArgumentNullException(nameof(journal));
        _identity = identity ?? throw new ArgumentNullException(nameof(identity));
        _settings.ExpertChanged += OnExpertChanged;
    }

    /// <inheritdoc />
    public void Dispose() => _settings.ExpertChanged -= OnExpertChanged;

    private void OnExpertChanged(object? sender, ExpertSettingsChange change)
    {
        string description = ExpertSettings.Describe(change.Before, change.After);
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            writer.WriteStartObject();
            writer.WriteString("change", description);
            writer.WriteEndObject();
        }

        string json = Encoding.UTF8.GetString(buffer.ToArray());
        _journal.Append(new AuditEntry
        {
            Timestamp = DateTimeOffset.UtcNow,
            SessionId = _identity.InstanceId,
            CallId = Guid.NewGuid().ToString("N"),
            Tool = AuditTool,
            ToolVersion = 1,
            Risk = "Settings",
            Approval = "user",
            ArgumentsJson = json,
            ResponseJson = json,
            IsError = false,
            AffectedElements = Array.Empty<ElementRef>(),
            DurationMs = 0,
            PrivacyLevel = _settings.Current.PrivacyLevel.ToString().ToLowerInvariant(),
        });
    }
}
