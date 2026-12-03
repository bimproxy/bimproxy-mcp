// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Diagnostics;

namespace BIMproxy.Revit.Hosting;

/// <summary>Identity of this Revit session for BIMproxy: instance id, process, Revit and add-in versions.</summary>
public sealed class HostIdentity
{
    /// <summary>Initializes a new instance.</summary>
    /// <param name="revitVersion">Revit version number, e.g. "2027".</param>
    public HostIdentity(string revitVersion)
    {
        InstanceId = Guid.NewGuid().ToString("N");
        using Process process = Process.GetCurrentProcess();
        ProcessId = process.Id;
        ProcessStartTimeUtc = process.StartTime.ToUniversalTime();
        RevitVersion = revitVersion;
        BimproxyVersion = typeof(HostIdentity).Assembly.GetName().Version?.ToString() ?? "0.0.0";
    }

    /// <summary>Gets the random instance id (also the model version epoch).</summary>
    public string InstanceId { get; }

    /// <summary>Gets the Revit process id.</summary>
    public int ProcessId { get; }

    /// <summary>Gets the Revit process start time.</summary>
    public DateTime ProcessStartTimeUtc { get; }

    /// <summary>Gets the Revit version number.</summary>
    public string RevitVersion { get; }

    /// <summary>Gets the BIMproxy add-in version.</summary>
    public string BimproxyVersion { get; }
}
