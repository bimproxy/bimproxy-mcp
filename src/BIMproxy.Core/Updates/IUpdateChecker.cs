// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Threading;
using System.Threading.Tasks;

namespace BIMproxy.Core.Updates;

/// <summary>Result of one update check.</summary>
public enum UpdateCheckOutcome
{
    /// <summary>Nothing was asked: the notice is off (by the user or an administrator).</summary>
    Off,

    /// <summary>The installed version is the latest.</summary>
    UpToDate,

    /// <summary>A newer version is available.</summary>
    NewerAvailable,

    /// <summary>The answer could not be obtained (offline, proxy, GitHub unavailable); the next check tries again.</summary>
    Unavailable,
}

/// <summary>Asks for the latest release, once, when the user asked or a check is due (ADR 0029).</summary>
public interface IUpdateChecker
{
    /// <summary>Checks now (never on Revit's main thread). Does nothing when the notice is off.</summary>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>The outcome; never throws for a network problem.</returns>
    Task<UpdateCheckOutcome> CheckNowAsync(CancellationToken cancellationToken);
}
