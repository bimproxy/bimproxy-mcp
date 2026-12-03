// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;

namespace BIMproxy.Contracts.Ipc;

/// <summary>
/// Content of a session file written by a host (Revit add-in) in the per-user sessions folder.
/// The file is readable by the current user only; it is how a server discovers instances and their token.
/// See docs/adr/0004-ipc-transport.md.
/// </summary>
/// <param name="SchemaVersion">Schema version of this file.</param>
/// <param name="InstanceId">Random identifier of the host instance.</param>
/// <param name="PipeName">Name of the named pipe to connect to.</param>
/// <param name="Token">Session token (base64url, 256 bits). Secret.</param>
/// <param name="ProcessId">Host process id.</param>
/// <param name="ProcessStartTimeUtc">Host process start time, used to detect stale files after PID reuse.</param>
/// <param name="HostKind">Kind of host, e.g. "revit".</param>
/// <param name="HostVersion">Host application version, e.g. "2027".</param>
/// <param name="ProtocolVersion">IPC protocol version spoken by the host.</param>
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
