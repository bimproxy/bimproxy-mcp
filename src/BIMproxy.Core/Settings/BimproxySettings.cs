// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using BIMproxy.Contracts;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Core.Execution;
using BIMproxy.Core.Expert;
using BIMproxy.Core.Writes;

namespace BIMproxy.Core.Settings;

/// <summary>
/// User settings from <c>%LOCALAPPDATA%\BIMproxy\settings.json</c>, persisted when edited.
/// Missing or invalid falls back to the safe defaults: protected level, default thresholds.
/// <c>open</c> is accepted only with <c>openConfirmed: true</c>; the expert section only when signed.
/// </summary>
public sealed record BimproxySettings(
    PrivacyLevel PrivacyLevel,
    WriteThresholds? Thresholds = null,
    CircuitBreakerSettings? CircuitBreaker = null,
    bool LiveViewEnabled = true,
    ApprovalModeSettings? ApprovalMode = null,
    FilesSettings? Files = null,
    ExpertSettings? Expert = null,
    bool DefaultFolderOffered = false,
    bool CentralActionsEnabled = false)
{
    /// <summary>Maximum size of the settings file.</summary>
    public const int MaxFileBytes = 64 * 1024;

    /// <summary>Gets the defaults of a new install (no settings file).</summary>
    public static BimproxySettings Default { get; } = new(
        PrivacyLevel.Protected,
        WriteThresholds.Default,
        CircuitBreakerSettings.Default,
        LiveViewEnabled: true,
        ApprovalMode: ApprovalModeSettings.Default);

    /// <summary>
    /// Gets the defaults used when a settings file exists but cannot be used (unreadable, too large, not JSON): an existing
    /// install keeps the former approval default (off), as a file without an approval section does.
    /// </summary>
    public static BimproxySettings ExistingFileDefaults { get; } = Default with { ApprovalMode = ApprovalModeSettings.Legacy };

    /// <summary>Name of the environment variable that overrides the settings path (automated tests).</summary>
    public const string PathVariable = "BIMPROXY_SETTINGS_PATH";

    /// <summary>Gets the settings path: <c>BIMPROXY_SETTINGS_PATH</c> when set, else <c>settings.json</c> in the data folder.</summary>
    public static string DefaultPath => BimproxyPaths.Resolve(PathVariable, "settings.json");

    /// <summary>Gets the effective write safety thresholds (never null).</summary>
    public WriteThresholds EffectiveThresholds => Thresholds ?? WriteThresholds.Default;

    /// <summary>Gets the effective circuit breaker settings (never null).</summary>
    public CircuitBreakerSettings EffectiveCircuitBreaker => CircuitBreaker ?? CircuitBreakerSettings.Default;

    /// <summary>Gets the effective "Approve in Revit" mode settings (never null; on for a new install).</summary>
    public ApprovalModeSettings EffectiveApprovalMode => ApprovalMode ?? ApprovalModeSettings.Default;

    /// <summary>Gets the effective folders allowed for family files and exports (never null; none by default).</summary>
    public FilesSettings EffectiveFiles => Files ?? FilesSettings.Empty;

    /// <summary>Gets the alias of the folder BIMproxy offers on first run.</summary>
    public const string DefaultFolderAlias = "BIMproxy";

    /// <summary>Gets the effective expert mode settings (never null; everything off by default, ADR 0027).</summary>
    public ExpertSettings EffectiveExpert => Expert ?? ExpertSettings.Default;

    /// <summary>Loads the settings; never throws for a bad file.</summary>
    /// <param name="path">Settings file path</param>
    /// <param name="warning">A technical warning to log when the file was ignored or adjusted</param>
    /// <returns>The settings</returns>
    public static BimproxySettings Load(string path, out string? warning)
    {
        if (path is null)
        {
            throw new ArgumentNullException(nameof(path));
        }

        warning = null;
        string json;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                return Default;
            }

            if (info.Length > MaxFileBytes)
            {
                warning = "settings.json is too large; defaults are used.";
                return ExistingFileDefaults;
            }

            json = File.ReadAllText(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            warning = "settings.json cannot be read (" + ex.GetType().Name + "); defaults are used.";
            return ExistingFileDefaults;
        }

        BimproxySettings parsed = Parse(json, out warning);

        // Expert section is trusted only if this installation signed exactly these values (ADR 0027 §1); else Off.
        if (!parsed.EffectiveExpert.Equals(ExpertSettings.Default))
        {
            string? signature = null;
            try
            {
                signature = JsonSerializer.Deserialize(json, SettingsJsonContext.Default.SettingsFile)?.Expert?.Signature;
            }
            catch (JsonException)
            {
                signature = null;
            }

            if (!ExpertSettingsSigner.Verify(path, parsed.EffectiveExpert, signature))
            {
                warning = warning is null
                    ? "the expert section of settings.json is not signed by this installation; expert mode is off."
                    : warning + " the expert section of settings.json is not signed by this installation; expert mode is off.";
                return parsed with { Expert = null };
            }
        }

        return parsed;
    }

    /// <summary>Parses settings JSON; never throws.</summary>
    /// <param name="json">The JSON text</param>
    /// <param name="warning">A technical warning when something was ignored, else null</param>
    /// <returns>The settings</returns>
    public static BimproxySettings Parse(string json, out string? warning)
    {
        warning = null;
        SettingsFile? file;
        try
        {
            file = JsonSerializer.Deserialize(json ?? string.Empty, SettingsJsonContext.Default.SettingsFile);
        }
        catch (JsonException)
        {
            warning = "settings.json is not valid JSON; defaults are used.";
            return ExistingFileDefaults;
        }

        PrivacyLevel privacy = PrivacyLevel.Protected;
        string? level = file?.PrivacyLevel?.Trim().ToUpperInvariant();
        switch (level)
        {
            case null:
            case "PROTECTED":
                privacy = PrivacyLevel.Protected;
                break;
            case "STRICT":
                privacy = PrivacyLevel.Strict;
                break;
            case "OPEN" when file!.OpenConfirmed == true:
                privacy = PrivacyLevel.Open;
                break;
            case "OPEN":
                warning = "privacyLevel 'open' requires \"openConfirmed\": true; protected is used.";
                privacy = PrivacyLevel.Protected;
                break;
            default:
                warning = "privacyLevel is not one of protected, strict, open; protected is used.";
                privacy = PrivacyLevel.Protected;
                break;
        }

        WriteThresholds thresholds = WriteThresholds.Default;
        if (file?.Thresholds is { } rawThresholds)
        {
            int maxDelete = rawThresholds.MaxDeleteWithoutConfirm ?? WriteThresholds.DefaultMaxDeleteWithoutConfirm;
            int maxModify = rawThresholds.MaxModifyWithoutConfirm ?? WriteThresholds.DefaultMaxModifyWithoutConfirm;
            int windowMinutes = rawThresholds.CumulativeWindowMinutes ?? WriteThresholds.DefaultCumulativeWindowMinutes;
            if (WriteThresholds.TryCreate(maxDelete, maxModify, out WriteThresholds? parsed, windowMinutes))
            {
                thresholds = parsed!;
            }
            else
            {
                warning = warning is null
                    ? "thresholds must be positive integers; defaults are used."
                    : warning + " thresholds must be positive integers; defaults are used.";
            }
        }

        CircuitBreakerSettings circuitBreaker = CircuitBreakerSettings.Default;
        if (file?.CircuitBreaker is { } rawBreaker)
        {
            int maxIdentical = rawBreaker.MaxIdenticalCallsInWindow ?? CircuitBreakerSettings.DefaultMaxIdenticalCallsInWindow;
            int maxFailures = rawBreaker.MaxConsecutiveFailures ?? CircuitBreakerSettings.DefaultMaxConsecutiveFailures;
            int maxPerMinute = rawBreaker.MaxCallsPerMinute ?? CircuitBreakerSettings.DefaultMaxCallsPerMinute;
            int cooldownSeconds = rawBreaker.CooldownSeconds ?? CircuitBreakerSettings.DefaultCooldownSeconds;
            if (CircuitBreakerSettings.TryCreate(maxIdentical, maxFailures, maxPerMinute, cooldownSeconds, out CircuitBreakerSettings? parsedBreaker))
            {
                circuitBreaker = parsedBreaker!;
            }
            else
            {
                warning = warning is null
                    ? "circuitBreaker thresholds are invalid; defaults are used."
                    : warning + " circuitBreaker thresholds are invalid; defaults are used.";
            }
        }

        bool liveViewEnabled = file?.LiveViewEnabled ?? true;
        ApprovalModeSettings approvalMode = file?.ApprovalMode is { } rawApproval
            ? new ApprovalModeSettings(
                Enabled: rawApproval.Enabled ?? false,
                Write: rawApproval.Write ?? true,
                Destructive: rawApproval.Destructive ?? true,
                Script: rawApproval.Script ?? true,
                // Written before the scope existed: every destructive call, as then.
                DestructiveScope: string.Equals(rawApproval.DestructiveScope, "needsHuman", StringComparison.Ordinal)
                    ? ApprovalDestructiveScope.NeedsHuman
                    : ApprovalDestructiveScope.All)
            : ApprovalModeSettings.Legacy;

        FilesSettings files = FilesSettings.Empty;
        if (file?.Files?.AllowedFolders is { } rawFolders)
        {
            var valid = new System.Collections.Generic.List<AllowedFolder>();
            foreach (AllowedFolderFile raw in rawFolders)
            {
                if (raw.Alias is null || raw.Path is null
                    || !FilesSettings.TryCreate(valid.Concat(new[] { new AllowedFolder(raw.Alias.Trim(), raw.Path, raw.Write ?? false) }), out _, out _))
                {
                    warning = warning is null
                        ? "a folder of files.allowedFolders is invalid (alias, absolute path or duplicate) and was ignored."
                        : warning + " a folder of files.allowedFolders is invalid and was ignored.";
                    continue;
                }

                valid.Add(new AllowedFolder(raw.Alias.Trim(), raw.Path.Trim(), raw.Write ?? false));
            }

            if (FilesSettings.TryCreate(valid, out FilesSettings? parsedFiles, out _))
            {
                files = parsedFiles!;
            }
        }

        ExpertSettings expert = ParseExpert(file?.Expert, ref warning);

        return new BimproxySettings(privacy, thresholds, circuitBreaker, liveViewEnabled, approvalMode, files, expert, file?.DefaultFolderOffered ?? false, file?.CentralActionsEnabled ?? false);
    }

    private static ExpertSettings ParseExpert(ExpertFile? raw, ref string? warning)
    {
        if (raw is null)
        {
            return ExpertSettings.Default;
        }

        // Unknown value never turns anything on: safe fallback, and says so.
        ExpertMode mode = ExpertMode.Off;
        switch (raw.Mode?.Trim().ToLowerInvariant())
        {
            case null:
            case "off":
                break;
            case "ask":
                mode = ExpertMode.AskEachTime;
                break;
            case "trust":
                mode = ExpertMode.TrustUntilRevitCloses;
                break;
            default:
                warning = AppendWarning(warning, "expert.mode is not one of off, ask, trust; off is used.");
                break;
        }

        DialogAnswerMode dialogs = DialogAnswerMode.Never;
        switch (raw.DialogAnswers?.Trim().ToLowerInvariant())
        {
            case null:
            case "never":
                break;
            case "rules":
                dialogs = DialogAnswerMode.WithMyRules;
                break;
            case "ai":
                dialogs = DialogAnswerMode.AsTheAiDecides;
                break;
            default:
                warning = AppendWarning(warning, "expert.dialogAnswers is not one of never, rules, ai; never is used.");
                break;
        }

        var rules = new System.Collections.Generic.List<DialogRule>();
        if (raw.DialogRules is not null)
        {
            foreach (DialogRuleFile rule in raw.DialogRules)
            {
                var candidate = new DialogRule(rule.Pattern?.Trim() ?? string.Empty, rule.Button?.Trim().ToLowerInvariant() ?? string.Empty);
                if (ExpertSettings.IsValidRule(candidate) && rules.Count < ExpertSettings.MaxRules)
                {
                    rules.Add(candidate);
                }
                else
                {
                    warning = AppendWarning(warning, "a rule of expert.dialogRules is invalid and was ignored.");
                }
            }
        }

        return new ExpertSettings(mode, raw.AllowFilesAndNetwork ?? false, raw.AllowPrograms ?? false, dialogs, rules);
    }

    private static string AppendWarning(string? existing, string added) => existing is null ? added : existing + " " + added;

    private static ExpertFile ToExpertFile(ExpertSettings expert, string? signature) =>
        new(
            expert.Mode switch
            {
                ExpertMode.AskEachTime => "ask",
                ExpertMode.TrustUntilRevitCloses => "trust",
                _ => "off",
            },
            expert.AllowFilesAndNetwork,
            expert.AllowPrograms,
            expert.DialogAnswers switch
            {
                DialogAnswerMode.WithMyRules => "rules",
                DialogAnswerMode.AsTheAiDecides => "ai",
                _ => "never",
            },
            expert.DialogRules.Count == 0 ? null : expert.DialogRules.Select(r => new DialogRuleFile(r.Pattern, r.Button)).ToList(),
            signature);

    /// <summary>Persists these settings to <paramref name="path"/>; returns false on I/O failure.</summary>
    public bool TrySave(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        try
        {
            string? directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
            {
                _ = Directory.CreateDirectory(directory!);
            }

            string privacyText = PrivacyLevel switch
            {
                PrivacyLevel.Strict => "strict",
                PrivacyLevel.Open => "open",
                _ => "protected",
            };
            if (EffectiveExpert.Equals(ExpertSettings.Default))
            {
                // Expert off: advance the counter so an older, more permissive section cannot be put back (best effort).
                _ = ExpertSettingsSigner.Revoke(path);
            }

            WriteThresholds effective = EffectiveThresholds;
            CircuitBreakerSettings effectiveBreaker = EffectiveCircuitBreaker;
            ApprovalModeSettings effectiveApproval = EffectiveApprovalMode;
            var file = new SettingsFile(
                privacyText,
                PrivacyLevel == PrivacyLevel.Open ? true : null,
                new ThresholdsFile(effective.MaxDeleteWithoutConfirm, effective.MaxModifyWithoutConfirm, effective.CumulativeWindowMinutes),
                new CircuitBreakerFile(
                    effectiveBreaker.MaxIdenticalCallsInWindow,
                    effectiveBreaker.MaxConsecutiveFailures,
                    effectiveBreaker.MaxCallsPerMinute,
                    effectiveBreaker.CooldownSeconds),
                LiveViewEnabled,
                new ApprovalModeFile(
                    effectiveApproval.Enabled,
                    effectiveApproval.Write,
                    effectiveApproval.Destructive,
                    effectiveApproval.Script,
                    effectiveApproval.DestructiveScope == ApprovalDestructiveScope.NeedsHuman ? "needsHuman" : "all"),
                EffectiveFiles.Folders.Count == 0
                    ? null
                    : new FilesFile(EffectiveFiles.Folders.Select(f => new AllowedFolderFile(f.Alias, f.Path, f.Write)).ToList()),
                EffectiveExpert.Equals(ExpertSettings.Default) ? null : ToExpertFile(EffectiveExpert, ExpertSettingsSigner.Sign(path, EffectiveExpert)),
                DefaultFolderOffered ? true : null,
                CentralActionsEnabled ? true : null);
            string json = JsonSerializer.Serialize(file, SettingsJsonContext.Default.SettingsFile);
            File.WriteAllText(path, json + "\n", new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}

/// <summary>Thread-safe live holder of <see cref="BimproxySettings"/> shared between the UI and write handlers.</summary>
public sealed class BimproxySettingsStore
{
    private readonly object _gate = new();
    private readonly string _path;
    private BimproxySettings _current;
    private PrivacyLevel _requestedLevel;

    /// <summary>Initializes a new instance.</summary>
    public BimproxySettingsStore(BimproxySettings initial, string? path = null)
    {
        _current = initial ?? throw new ArgumentNullException(nameof(initial));
        _requestedLevel = initial.PrivacyLevel;
        _path = path ?? BimproxySettings.DefaultPath;
    }

    /// <summary>Raised when the user chose another privacy level in the panel (it applies at the next Revit start, ADR 0016).</summary>
    public event EventHandler<PrivacyLevelChange>? PrivacyLevelChanged;

    /// <summary>Gets the privacy level written in the settings file: the one the next Revit start applies.</summary>
    public PrivacyLevel RequestedPrivacyLevel
    {
        get
        {
            lock (_gate)
            {
                return _requestedLevel;
            }
        }
    }

    // Save the level the user asked for, not the session's.
    private bool Persist(BimproxySettings settings)
    {
        PrivacyLevel requested;
        lock (_gate)
        {
            requested = _requestedLevel;
        }

        return (settings.PrivacyLevel == requested ? settings : settings with { PrivacyLevel = requested }).TrySave(_path);
    }

    /// <summary>Raised whenever settings change.</summary>
    public event EventHandler<BimproxySettings>? Changed;

    /// <summary>
    /// Adds the default folder (<c>Documents\BIMproxy</c>, alias <c>BIMproxy</c>, write allowed) when the user has no
    /// allowed folder and it was never offered.
    /// </summary>
    public bool EnsureDefaultFolder(string? documentsFolder = null)
    {
        BimproxySettings updated;
        bool added = false;
        lock (_gate)
        {
            if (_current.DefaultFolderOffered)
            {
                return false;
            }

            updated = _current with { DefaultFolderOffered = true };
            if (_current.EffectiveFiles.Folders.Count == 0)
            {
                string documents = documentsFolder ?? Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
                if (string.IsNullOrWhiteSpace(documents))
                {
                    return false;
                }

                string folder = Path.Combine(documents, BimproxySettings.DefaultFolderAlias);
                if (!FilesSettings.TryCreate(new[] { new AllowedFolder(BimproxySettings.DefaultFolderAlias, folder, true) }, out FilesSettings? files, out _))
                {
                    return false;
                }

                try
                {
                    _ = Directory.CreateDirectory(folder);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    return false;
                }

                updated = updated with { Files = files };
                added = true;
            }

            _current = updated;
        }

        _ = Persist(updated);
        Changed?.Invoke(this, updated);
        return added;
    }

    /// <summary>Gets the current settings snapshot.</summary>
    public BimproxySettings Current
    {
        get
        {
            lock (_gate)
            {
                return _current;
            }
        }
    }

    /// <summary>Updates the active thresholds and persists the settings file.</summary>
    /// <param name="thresholds">Validated positive thresholds</param>
    /// <returns>True when persisted successfully</returns>
    public bool UpdateThresholds(WriteThresholds thresholds)
    {
        if (thresholds is null)
        {
            throw new ArgumentNullException(nameof(thresholds));
        }

        if (thresholds.MaxDeleteWithoutConfirm < 1 || thresholds.MaxModifyWithoutConfirm < 1 || thresholds.CumulativeWindowMinutes < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(thresholds), "Thresholds must be positive integers.");
        }

        BimproxySettings updated;
        lock (_gate)
        {
            updated = _current with { Thresholds = thresholds };
            _current = updated;
        }

        bool saved = Persist(updated);
        Changed?.Invoke(this, updated);
        return saved;
    }

    /// <summary>Updates the active circuit breaker thresholds and persists the settings file.</summary>
    public bool UpdateCircuitBreaker(CircuitBreakerSettings circuitBreaker)
    {
        if (circuitBreaker is null)
        {
            throw new ArgumentNullException(nameof(circuitBreaker));
        }

        if (!CircuitBreakerSettings.TryCreate(
                circuitBreaker.MaxIdenticalCallsInWindow,
                circuitBreaker.MaxConsecutiveFailures,
                circuitBreaker.MaxCallsPerMinute,
                circuitBreaker.CooldownSeconds,
                out _))
        {
            throw new ArgumentOutOfRangeException(nameof(circuitBreaker), "Circuit breaker settings contain invalid thresholds.");
        }

        BimproxySettings updated;
        lock (_gate)
        {
            updated = _current with { CircuitBreaker = circuitBreaker };
            _current = updated;
        }

        bool saved = Persist(updated);
        Changed?.Invoke(this, updated);
        return saved;
    }

    /// <summary>Updates whether live view highlighting in Revit is enabled and persists the settings file.</summary>
    public bool UpdateLiveViewEnabled(bool enabled)
    {
        BimproxySettings updated;
        lock (_gate)
        {
            if (_current.LiveViewEnabled == enabled)
            {
                return true;
            }

            updated = _current with { LiveViewEnabled = enabled };
            _current = updated;
        }

        bool saved = Persist(updated);
        Changed?.Invoke(this, updated);
        return saved;
    }

    /// <summary>Updates whether the AI may relinquish and synchronize with the central model (ADR 0038) and persists the settings file.</summary>
    public bool UpdateCentralActionsEnabled(bool enabled)
    {
        BimproxySettings updated;
        lock (_gate)
        {
            if (_current.CentralActionsEnabled == enabled)
            {
                return true;
            }

            updated = _current with { CentralActionsEnabled = enabled };
            _current = updated;
        }

        bool saved = Persist(updated);
        Changed?.Invoke(this, updated);
        return saved;
    }

    /// <summary>Updates the folders allowed for family files and exports and persists the settings file.</summary>
    public bool UpdateFiles(FilesSettings files)
    {
        if (files is null)
        {
            throw new ArgumentNullException(nameof(files));
        }

        BimproxySettings updated;
        lock (_gate)
        {
            updated = _current with { Files = files };
            _current = updated;
        }

        bool saved = Persist(updated);
        Changed?.Invoke(this, updated);
        return saved;
    }

    /// <summary>Raised after the expert settings changed, with the settings before and after (the audit journal records it).</summary>
    public event EventHandler<ExpertSettingsChange>? ExpertChanged;

    /// <summary>
    /// Raised when expert mode could not be turned on because the section could not be signed (the key file is not
    /// writable): it stays off.
    /// </summary>
    public event EventHandler? ExpertSigningFailed;

    /// <summary>Updates the expert mode settings and persists the settings file. Never called by a tool (ADR 0027).</summary>
    public bool UpdateExpert(ExpertSettings expert)
    {
        if (expert is null)
        {
            throw new ArgumentNullException(nameof(expert));
        }

        ExpertSettings clean = expert.Sanitized();
        if (!clean.Equals(ExpertSettings.Default) && !clean.Equals(Current.EffectiveExpert) && ExpertSettingsSigner.Sign(_path, clean) is null)
        {
            // Unsigned, it would read as Off at next start: do not pretend it is on.
            ExpertSigningFailed?.Invoke(this, EventArgs.Empty);
            return false;
        }

        BimproxySettings updated;
        ExpertSettings before;
        lock (_gate)
        {
            before = _current.EffectiveExpert;
            if (before.Equals(clean))
            {
                return true;
            }

            updated = _current with { Expert = clean };
            _current = updated;
        }

        bool saved = Persist(updated);
        ExpertChanged?.Invoke(this, new ExpertSettingsChange(before, clean));
        Changed?.Invoke(this, updated);
        return saved;
    }

    /// <summary>Updates the "Approve in Revit" mode settings and persists the settings file.</summary>
    public bool UpdateApprovalMode(ApprovalModeSettings approvalMode)
    {
        if (approvalMode is null)
        {
            throw new ArgumentNullException(nameof(approvalMode));
        }

        BimproxySettings updated;
        lock (_gate)
        {
            if (_current.EffectiveApprovalMode == approvalMode)
            {
                return true;
            }

            updated = _current with { ApprovalMode = approvalMode };
            _current = updated;
        }

        bool saved = Persist(updated);
        Changed?.Invoke(this, updated);
        return saved;
    }

    /// <summary>Chooses the privacy level the next Revit start applies and persists it.</summary>
    /// <param name="level">The level to apply at the next start.</param>
    /// <returns>True when persisted (also when nothing changed); false when the file could not be written.</returns>
    public bool RequestPrivacyLevel(PrivacyLevel level)
    {
        PrivacyLevel before;
        BimproxySettings snapshot;
        lock (_gate)
        {
            before = _requestedLevel;
            if (before == level)
            {
                return true;
            }

            _requestedLevel = level;
            snapshot = _current;
        }

        if (!Persist(snapshot))
        {
            lock (_gate)
            {
                _requestedLevel = before;
            }

            return false;
        }

        PrivacyLevelChanged?.Invoke(this, new PrivacyLevelChange(before, level, Environment.UserName, DateTimeOffset.UtcNow));
        Changed?.Invoke(this, snapshot);
        return true;
    }

    /// <summary>Puts the level of the session (and the level to apply at the next start) back.</summary>
    public bool RestorePrivacyLevel(PrivacyLevel level)
    {
        BimproxySettings updated;
        lock (_gate)
        {
            if (_current.PrivacyLevel == level && _requestedLevel == level)
            {
                return true;
            }

            updated = _current with { PrivacyLevel = level };
            _current = updated;
            _requestedLevel = level;
        }

        bool saved = Persist(updated);
        Changed?.Invoke(this, updated);
        return saved;
    }

    /// <summary>Puts only the level to apply at the next start back.</summary>
    public bool RestoreRequestedPrivacyLevel(PrivacyLevel level)
    {
        BimproxySettings snapshot;
        lock (_gate)
        {
            if (_requestedLevel == level)
            {
                return true;
            }

            _requestedLevel = level;
            snapshot = _current;
        }

        bool saved = Persist(snapshot);
        Changed?.Invoke(this, snapshot);
        return saved;
    }
}

/// <summary>A change of the privacy level to apply at the next start, with who made it (the Windows user).</summary>
/// <param name="From">Level written before</param>
/// <param name="To">Level written now</param>
/// <param name="WindowsUser">Name of the Windows user who chose it in the panel</param>
/// <param name="At">UTC time of the choice</param>
public sealed record PrivacyLevelChange(PrivacyLevel From, PrivacyLevel To, string WindowsUser, DateTimeOffset At);

internal sealed record ThresholdsFile(int? MaxDeleteWithoutConfirm, int? MaxModifyWithoutConfirm, int? CumulativeWindowMinutes = null);

internal sealed record CircuitBreakerFile(
    int? MaxIdenticalCallsInWindow,
    int? MaxConsecutiveFailures,
    int? MaxCallsPerMinute,
    int? CooldownSeconds);

internal sealed record ApprovalModeFile(
    bool? Enabled,
    bool? Write,
    bool? Destructive,
    bool? Script,
    string? DestructiveScope = null);

internal sealed record SettingsFile(
    string? PrivacyLevel,
    bool? OpenConfirmed,
    ThresholdsFile? Thresholds = null,
    CircuitBreakerFile? CircuitBreaker = null,
    bool? LiveViewEnabled = null,
    ApprovalModeFile? ApprovalMode = null,
    FilesFile? Files = null,
    ExpertFile? Expert = null,
    bool? DefaultFolderOffered = null,
    bool? CentralActionsEnabled = null);

internal sealed record DialogRuleFile(string? Pattern, string? Button);

internal sealed record ExpertFile(
    string? Mode,
    bool? AllowFilesAndNetwork,
    bool? AllowPrograms,
    string? DialogAnswers,
    System.Collections.Generic.List<DialogRuleFile>? DialogRules,
    string? Signature = null);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = true,
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true)]
[JsonSerializable(typeof(SettingsFile))]
internal sealed partial class SettingsJsonContext : JsonSerializerContext;
