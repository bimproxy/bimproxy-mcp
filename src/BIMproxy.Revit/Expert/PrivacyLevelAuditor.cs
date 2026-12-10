// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using BIMproxy.Core.Audit;
using BIMproxy.Core.Settings;
using BIMproxy.Revit.Hosting;

namespace BIMproxy.Revit.Expert;

/// <summary>Writes every change of the privacy level to the audit journal (ADR 0016).</summary>
public sealed class PrivacyLevelAuditor : IDisposable
{
    private readonly BimproxySettingsStore _settings;
    private readonly IAuditJournal _journal;
    private readonly HostIdentity _identity;

    /// <summary>Initializes a new instance and starts listening to the settings.</summary>
    /// <param name="settings">Live settings.</param>
    /// <param name="journal">Audit journal.</param>
    /// <param name="identity">Host identity (session id of the entries).</param>
    public PrivacyLevelAuditor(BimproxySettingsStore settings, IAuditJournal journal, HostIdentity identity)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _journal = journal ?? throw new ArgumentNullException(nameof(journal));
        _identity = identity ?? throw new ArgumentNullException(nameof(identity));
        _settings.PrivacyLevelChanged += OnChanged;
    }

    /// <inheritdoc />
    public void Dispose() => _settings.PrivacyLevelChanged -= OnChanged;

    private void OnChanged(object? sender, PrivacyLevelChange change) =>
        _journal.Append(PrivacyLevelAuditEntry.Build(change, _identity.InstanceId, _settings.Current.PrivacyLevel));
}
