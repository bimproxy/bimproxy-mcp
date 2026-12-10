// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Reflection;
using System.Security;
using BIMproxy.Core.Updates;
using Microsoft.Win32;

namespace BIMproxy.Revit.Updates;

/// <summary>What the add-in needs to know before the update notice starts.</summary>
public static class UpdatePolicy
{
    /// <summary>The policy key an administrator sets (Group Policy or a registry script)</summary>
    public const string PolicyKey = @"SOFTWARE\Policies\BIMproxy";

    /// <summary>The policy value name.</summary>
    public const string PolicyValue = "UpdateNotice";

    /// <summary>Gets the installed version from the informational version of the add-in.</summary>
    public static ReleaseVersion InstalledVersion()
    {
        string? informational = typeof(UpdatePolicy).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (ReleaseVersion.TryParseInstalled(informational, out ReleaseVersion? version))
        {
            return version!;
        }

        _ = ReleaseVersion.TryParseInstalled("0.0.0-unknown", out ReleaseVersion? unknown);
        return unknown!;
    }

    /// <summary>
    /// Gets a value indicating whether an administrator turned the notice off for this computer or this user (<c>HKLM</c> or
    /// <c>HKCU\SOFTWARE\Policies\BIMproxy</c>, <c>UpdateNotice</c> = 0).
    /// </summary>
    public static bool IsTurnedOffByAdministrator() =>
        IsOff(Registry.LocalMachine) || IsOff(Registry.CurrentUser);

    private static bool IsOff(RegistryKey hive)
    {
        try
        {
            using RegistryKey? key = hive.OpenSubKey(PolicyKey, writable: false);
            return key?.GetValue(PolicyValue) is int value && value == 0;
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or System.IO.IOException)
        {
            // An unreadable policy key is treated as "no policy": the user's own choice applies.
            return false;
        }
    }
}
