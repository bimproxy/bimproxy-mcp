// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.IO;

namespace BIMproxy.Contracts;

/// <summary>
/// The per-user data folder of BIMproxy: <c>%LOCALAPPDATA%\BIMproxy</c>, or <c>BIMPROXY_DATA_DIR</c> when set (tests,
/// side-by-side runs). Every file BIMproxy keeps is below it. The add-in and the server read the same variable, so the
/// processes of one setup agree; it lives here because Transport (session discovery) does not reference Core.
/// </summary>
public static class BimproxyPaths
{
    /// <summary>Environment variable that moves the whole data folder.</summary>
    public const string DataRootVariable = "BIMPROXY_DATA_DIR";

    /// <summary>Gets the data folder of a normal setup: <c>%LOCALAPPDATA%\BIMproxy</c>.</summary>
    public static string DefaultDataRoot =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BIMproxy");

    /// <summary>Gets the data folder: <c>BIMPROXY_DATA_DIR</c> when set, else <see cref="DefaultDataRoot"/>.</summary>
    public static string DataRoot => Override() ?? DefaultDataRoot;

    /// <summary>Gets whether <c>BIMPROXY_DATA_DIR</c> moves the data folder.</summary>
    public static bool IsDataRootOverridden => Override() is not null;

    /// <summary>Gets a path below the data folder.</summary>
    /// <param name="parts">Folder and file names below the data folder</param>
    public static string Combine(params string[] parts)
    {
        if (parts is null)
        {
            throw new ArgumentNullException(nameof(parts));
        }

        string path = DataRoot;
        foreach (string part in parts)
        {
            path = Path.Combine(path, part);
        }

        return path;
    }

    /// <summary>Gets the value of a specific override variable when set, else the path below the data folder.</summary>
    /// <param name="variable">Variable that overrides this one path (it wins over the data folder)</param>
    /// <param name="parts">Folder and file names below the data folder</param>
    public static string Resolve(string variable, params string[] parts)
    {
        string? specific = Environment.GetEnvironmentVariable(variable);
        return string.IsNullOrWhiteSpace(specific) ? Combine(parts) : specific!.Trim();
    }

    private static string? Override()
    {
        string? value = Environment.GetEnvironmentVariable(DataRootVariable);
        return string.IsNullOrWhiteSpace(value) ? null : value!.Trim();
    }
}
