// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;

namespace BIMproxy.Core.Updates;

/// <summary>
/// Thread-safe live holder of <see cref="UpdateNoticeState"/>, shared by the update check (background thread) and the UI.
/// Every change is written to the file at once. Decides when a check is due and what the user sees (ADR 0029).
/// </summary>
public sealed class UpdateNoticeStore
{
    /// <summary>Time between two automatic checks.</summary>
    public static readonly TimeSpan CheckInterval = TimeSpan.FromHours(24);

    private readonly object _gate = new();
    private readonly string _path;
    private readonly Func<DateTimeOffset> _clock;
    private UpdateNoticeState _current;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="installed">The installed BIMproxy version.</param>
    /// <param name="managedOff">True when an administrator turned the notice off for this computer (policy): nothing is ever checked.</param>
    /// <param name="path">The state file; defaults to <see cref="UpdateNoticeState.DefaultPath"/>.</param>
    /// <param name="clock">The UTC clock (tests).</param>
    public UpdateNoticeStore(ReleaseVersion installed, bool managedOff = false, string? path = null, Func<DateTimeOffset>? clock = null)
    {
        Installed = installed ?? throw new ArgumentNullException(nameof(installed));
        ManagedOff = managedOff;
        _path = path ?? UpdateNoticeState.DefaultPath;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _current = UpdateNoticeState.Load(_path);
    }

    /// <summary>Raised after any change (on the thread that made it).</summary>
    public event EventHandler? Changed;

    /// <summary>Gets the installed version.</summary>
    public ReleaseVersion Installed { get; }

    /// <summary>Gets a value indicating whether an administrator turned the notice off for this computer.</summary>
    public bool ManagedOff { get; }

    /// <summary>Gets the current state.</summary>
    public UpdateNoticeState Current
    {
        get
        {
            lock (_gate)
            {
                return _current;
            }
        }
    }

    /// <summary>Gets a value indicating whether the notice is on (chosen by the user and not turned off by an administrator).</summary>
    public bool IsOn => !ManagedOff && Current.IsOn;

    /// <summary>Gets the newer version found by the last check, or null (also null while the notice is off).</summary>
    public ReleaseVersion? Available
    {
        get
        {
            if (!IsOn)
            {
                return null;
            }

            ReleaseVersion? latest = Current.Latest;
            return latest is not null && latest.IsNewerThan(Installed) ? latest : null;
        }
    }

    /// <summary>Gets a value indicating whether the menu shows the notice (a newer version the user did not close).</summary>
    public bool ShowsNotice
    {
        get
        {
            ReleaseVersion? available = Available;
            return available is not null && !string.Equals(Current.DismissedVersion, available.ToString(), StringComparison.Ordinal);
        }
    }

    /// <summary>Gets a value indicating whether an automatic check is due: on, and no answer for <see cref="CheckInterval"/>.</summary>
    public bool IsDue
    {
        get
        {
            if (!IsOn)
            {
                return false;
            }

            DateTimeOffset now = _clock();
            DateTimeOffset? last = Current.LastCheckUtc;

            // A clock put back by more than an hour must not stop the checks for days.
            return last is null || now - last.Value >= CheckInterval || last.Value - now > TimeSpan.FromHours(1);
        }
    }

    /// <summary>Records the user's choice. Turning it on makes a check due at once.</summary>
    /// <param name="notify">True to be told about new versions.</param>
    /// <returns>True when saved.</returns>
    public bool SetNotify(bool notify) =>
        Update(s => s.Notify == notify ? s : s with { Notify = notify, LastCheckUtc = notify ? null : s.LastCheckUtc });

    /// <summary>Records a successful answer: the latest release and its entity tag.</summary>
    /// <param name="latest">The latest release version.</param>
    /// <param name="etag">The entity tag of the answer, when valid.</param>
    /// <returns>True when saved.</returns>
    public bool RecordAnswer(ReleaseVersion latest, string? etag)
    {
        if (latest is null)
        {
            throw new ArgumentNullException(nameof(latest));
        }

        DateTimeOffset now = _clock();
        return Update(s => s with
        {
            LastCheckUtc = now,
            LatestVersion = latest.ToString(),
            ETag = UpdateNoticeState.IsValidETag(etag) ? etag : null,
        });
    }

    /// <summary>Records an "unchanged" answer (HTTP 304): only the time of the check moves.</summary>
    /// <returns>True when saved.</returns>
    public bool RecordUnchanged()
    {
        DateTimeOffset now = _clock();
        return Update(s => s with { LastCheckUtc = now });
    }

    /// <summary>Closes the notice of the available version ("Later"); a newer version shows it again.</summary>
    /// <returns>True when saved.</returns>
    public bool DismissAvailable()
    {
        ReleaseVersion? available = Available;
        return available is null || Update(s => s with { DismissedVersion = available.ToString() });
    }

    private bool Update(Func<UpdateNoticeState, UpdateNoticeState> change)
    {
        UpdateNoticeState updated;
        lock (_gate)
        {
            updated = change(_current);
            if (updated == _current)
            {
                return true;
            }

            _current = updated;
        }

        bool saved = updated.TrySave(_path);
        Changed?.Invoke(this, EventArgs.Empty);
        return saved;
    }
}
