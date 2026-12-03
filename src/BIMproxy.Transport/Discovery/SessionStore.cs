// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Transport.Security;

namespace BIMproxy.Transport.Discovery;

/// <summary>
/// Per-user folder of session files (<c>%LOCALAPPDATA%\BIMproxy\sessions</c>), readable by the current user only.
/// Hosts publish one file per process; servers list them to discover instances. Stale files (dead process,
/// reused PID) are ignored and removed.
/// </summary>
public sealed class SessionStore
{
    /// <summary>Environment variable overriding the sessions folder (tests and side-by-side development only).</summary>
    public const string DirectoryOverrideVariable = "BIMPROXY_SESSIONS_DIR";

    private static readonly TimeSpan StartTimeTolerance = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan StaleTemporaryAge = TimeSpan.FromMinutes(1);

    private readonly bool _isDefaultDirectory;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="directory">Sessions folder; null for the default (or the override variable).</param>
    public SessionStore(string? directory = null)
    {
        string? overridden = directory ?? Environment.GetEnvironmentVariable(DirectoryOverrideVariable);
        _isDefaultDirectory = overridden is null;
        Directory = overridden
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BIMproxy", "sessions");
    }

    /// <summary>Gets the sessions folder.</summary>
    public string Directory { get; }

    /// <summary>Writes the session file of the current host, readable by the current user only.</summary>
    /// <param name="session">The session.</param>
    /// <returns>The path of the file.</returns>
    public string Publish(SessionInfo session)
    {
        if (session is null)
        {
            throw new ArgumentNullException(nameof(session));
        }

        // The user-only ACL is applied to the default folder, or to a folder this call creates. An overridden folder
        // that already exists (a variable pointing at a shared or personal folder) is never re-secured.
        bool existed = System.IO.Directory.Exists(Directory);
        DirectoryInfo directory = System.IO.Directory.CreateDirectory(Directory);
        if (_isDefaultDirectory || !existed)
        {
            CurrentUserAcl.ApplyToDirectory(directory);
        }

        string path = GetPath(session.InstanceId);
        string temporary = path + ".tmp";
        byte[] content = JsonSerializer.SerializeToUtf8Bytes(session, ContractsJsonContext.Default.SessionInfo);

        // The file holds the session token: it is created with its user-only ACL, never written first and secured after.
        File.Delete(temporary);
        using (FileStream stream = CurrentUserAcl.CreateUserOnlyFile(temporary))
        {
            stream.Write(content, 0, content.Length);
        }

        if (File.Exists(path))
        {
            // Atomic: readers never see a missing or half-written file.
            File.Replace(temporary, path, destinationBackupFileName: null);
        }
        else
        {
            File.Move(temporary, path);
        }

        return path;
    }

    /// <summary>Removes the session file of an instance, if present.</summary>
    /// <param name="instanceId">Instance id.</param>
    public void Remove(string instanceId)
    {
        string path = GetPath(instanceId);
        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }

    /// <summary>Lists the sessions of running hosts. Unreadable or stale files are skipped.</summary>
    /// <returns>Live sessions, most recently started first.</returns>
    public IReadOnlyList<SessionInfo> ListLive()
    {
        var result = new List<SessionInfo>();
        if (!System.IO.Directory.Exists(Directory))
        {
            return result;
        }

        foreach (string temporary in System.IO.Directory.GetFiles(Directory, "*.tmp"))
        {
            // A publish that crashed between write and move leaves a temporary file; a recent one may be in flight.
            if (DateTime.UtcNow - File.GetLastWriteTimeUtc(temporary) > StaleTemporaryAge)
            {
                TryDelete(temporary);
            }
        }

        foreach (string file in System.IO.Directory.GetFiles(Directory, "*.json"))
        {
            SessionInfo? session = TryRead(file);
            if (session is null)
            {
                continue;
            }

            switch (GetLiveness(session))
            {
                case Liveness.Alive:
                    result.Add(session);
                    break;
                case Liveness.Dead:
                    TryDelete(file);
                    break;
                case Liveness.Unknown:
                    break;
            }
        }

        result.Sort((a, b) => b.ProcessStartTimeUtc.CompareTo(a.ProcessStartTimeUtc));
        return result;
    }

    private string GetPath(string instanceId)
    {
        foreach (char c in instanceId)
        {
            if (!(char.IsLetterOrDigit(c) || c == '-'))
            {
                throw new ArgumentException("Invalid instance id.", nameof(instanceId));
            }
        }

        return Path.Combine(Directory, instanceId + ".json");
    }

    private static SessionInfo? TryRead(string file)
    {
        try
        {
            SessionInfo? session = JsonSerializer.Deserialize(File.ReadAllBytes(file), ContractsJsonContext.Default.SessionInfo);
            return session is { SchemaVersion: SessionInfo.CurrentSchemaVersion } ? session : null;
        }
        catch (JsonException)
        {
            return null;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static Liveness GetLiveness(SessionInfo session)
    {
        try
        {
            using Process process = Process.GetProcessById(session.ProcessId);
            TimeSpan delta = process.StartTime.ToUniversalTime() - session.ProcessStartTimeUtc;
            return delta.Duration() <= StartTimeTolerance ? Liveness.Alive : Liveness.Dead;
        }
        catch (ArgumentException)
        {
            return Liveness.Dead;
        }
        catch (InvalidOperationException)
        {
            return Liveness.Dead;
        }
        catch (Win32Exception)
        {
            return Liveness.Unknown;
        }
    }

    private static void TryDelete(string file)
    {
        try
        {
            File.Delete(file);
        }
        catch (IOException)
        {
            // Another server removed it concurrently, or it is locked: harmless, it will be retried.
        }
        catch (UnauthorizedAccessException)
        {
            // Not ours to delete: ignored.
        }
    }

    private enum Liveness
    {
        Alive,
        Dead,
        Unknown,
    }
}
