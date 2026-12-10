// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;

namespace BIMproxy.Contracts.Ipc;

/// <summary>
/// Content of a session file written by a host (Revit add-in) in the per-user sessions folder. The file is
/// readable by the current user only; it is how a server discovers instances and their token. See
/// docs/adr/0004-ipc-transport.md.
/// </summary>
public sealed record SessionInfo(
    int SchemaVersion,
    string InstanceId,
    string PipeName,
    string Token,
    int ProcessId,
    DateTime ProcessStartTimeUtc,
    string HostKind,
    string HostVersion,
    int ProtocolVersion)
{
    /// <summary>Current schema version of session files.</summary>
    public const int CurrentSchemaVersion = 1;
}
