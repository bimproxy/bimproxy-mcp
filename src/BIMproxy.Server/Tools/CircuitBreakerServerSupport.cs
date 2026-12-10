// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.IO;
using BIMproxy.Core.Execution;
using BIMproxy.Core.Settings;

namespace BIMproxy.Server.Tools;

/// <summary>
/// Reads <see cref="CircuitBreakerSettings"/> from <c>settings.json</c> (or <c>BIMPROXY_SETTINGS_PATH</c>) and
/// reloads automatically whenever the file's last-write timestamp changes.
/// </summary>
internal sealed class LiveCircuitBreakerSettings
{
    /// <summary>Environment variable overriding the settings file path (used by automated tests).</summary>
    public const string SettingsPathVariable = "BIMPROXY_SETTINGS_PATH";

    private readonly object _gate = new();
    private readonly string _path;
    private DateTime? _lastWriteUtc;
    private CircuitBreakerSettings _cached = CircuitBreakerSettings.Default;

    public LiveCircuitBreakerSettings(string? path = null)
    {
        string? envPath = Environment.GetEnvironmentVariable(SettingsPathVariable);
        _path = !string.IsNullOrWhiteSpace(path)
            ? path
            : !string.IsNullOrWhiteSpace(envPath)
                ? envPath
                : BimproxySettings.DefaultPath;
    }

    public CircuitBreakerSettings GetCurrent()
    {
        lock (_gate)
        {
            try
            {
                if (!File.Exists(_path))
                {
                    _lastWriteUtc = null;
                    _cached = CircuitBreakerSettings.Default;
                    return _cached;
                }

                DateTime writeUtc = File.GetLastWriteTimeUtc(_path);
                if (_lastWriteUtc == writeUtc)
                {
                    return _cached;
                }

                BimproxySettings loaded = BimproxySettings.Load(_path, out _);
                _lastWriteUtc = writeUtc;
                _cached = loaded.EffectiveCircuitBreaker;
                return _cached;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Transient file-lock while Revit saves settings.json: keep the last known settings.
                return _cached;
            }
        }
    }
}
