// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;

namespace BIMproxy.Audit.Sqlite;

/// <summary>
/// Restricts the audit folder to the current Windows user and SYSTEM (protected DACL, no inheritance from the parent, the user's SID
/// granted explicitly), like the pipe and the session file. Only a folder that is new or owned by the current user is changed. Done with the Windows security API directly: the project targets netstandard2.0, which has
/// no file ACL types. Does nothing on other systems.
/// </summary>
internal static class AuditFolderAcl
{
    private const int SeFileObject = 1;
    private const uint OwnerSecurityInformation = 0x1;
    private const uint TokenQuery = 0x8;
    private const int TokenUser = 1;
    private const int TokenOwner = 4;
    private const uint DaclSecurityInformation = 0x4;
    private const uint ProtectedDaclSecurityInformation = 0x80000000;

    /// <summary>Restricts <paramref name="directory"/> and what it contains to the current user and SYSTEM.</summary>
    /// <param name="directory">An existing folder.</param>
    /// <param name="folderIsNew">True when the folder was created just now by the journal; a folder that already existed is changed only when the current user owns it.</param>
    /// <returns>Null when done (or not Windows), otherwise a short description of the problem (never a model value).</returns>
    internal static string? TryRestrictToCurrentUser(string directory, bool folderIsNew)
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            return null;
        }

        IntPtr descriptor = IntPtr.Zero;
        try
        {
            string? user = CurrentTokenSid(TokenUser);
            if (user is null)
            {
                return "The current user could not be identified.";
            }

            if (!folderIsNew && !IsOwnedBy(directory, user, CurrentTokenSid(TokenOwner)))
            {
                return "The audit folder already existed and belongs to another account: its access list was left unchanged.";
            }

            // The user's own SID, never OWNER RIGHTS: a folder owned by Administrators must not lock its user out. SY = SYSTEM.
            string sddl = "D:PAI(A;OICI;FA;;;" + user + ")(A;OICI;FA;;;SY)";
            if (!NativeMethods.ConvertStringSecurityDescriptorToSecurityDescriptorW(sddl, 1, out descriptor, out _))
            {
                return "Security descriptor could not be built (error " + Marshal.GetLastWin32Error().ToString(CultureInfo.InvariantCulture) + ").";
            }

            if (!NativeMethods.GetSecurityDescriptorDacl(descriptor, out bool present, out IntPtr dacl, out _) || !present)
            {
                return "Security descriptor has no access list.";
            }

            uint result = NativeMethods.SetNamedSecurityInfoW(
                directory,
                SeFileObject,
                DaclSecurityInformation | ProtectedDaclSecurityInformation,
                IntPtr.Zero,
                IntPtr.Zero,
                dacl,
                IntPtr.Zero);
            return result == 0 ? null : "The folder access list could not be set (error " + result.ToString(CultureInfo.InvariantCulture) + ").";
        }
        catch (Win32Exception ex)
        {
            return "The folder access list could not be set (error " + ex.NativeErrorCode.ToString(CultureInfo.InvariantCulture) + ").";
        }
        catch (DllNotFoundException)
        {
            return "The Windows security library is not available.";
        }
        catch (EntryPointNotFoundException)
        {
            return "The Windows security library is not available.";
        }
        finally
        {
            if (descriptor != IntPtr.Zero)
            {
                _ = NativeMethods.LocalFree(descriptor);
            }
        }
    }

    // The owner of the folder is the user, or the default owner of the user's token (Administrators for an elevated user).
    private static bool IsOwnedBy(string directory, string user, string? defaultOwner)
    {
        IntPtr ownerSid = IntPtr.Zero;
        IntPtr securityDescriptor = IntPtr.Zero;
        try
        {
            if (NativeMethods.GetNamedSecurityInfoW(directory, SeFileObject, OwnerSecurityInformation, out ownerSid, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, out securityDescriptor) != 0
                || ownerSid == IntPtr.Zero)
            {
                return false;
            }

            string? owner = SidToString(ownerSid);
            return owner is not null && (string.Equals(owner, user, StringComparison.OrdinalIgnoreCase) || string.Equals(owner, defaultOwner, StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            if (securityDescriptor != IntPtr.Zero)
            {
                _ = NativeMethods.LocalFree(securityDescriptor);
            }
        }
    }

    // The SID (text form) of the user or the default owner in the token of this process. Both TOKEN_USER and TOKEN_OWNER start with a pointer to the SID.
    private static string? CurrentTokenSid(int informationClass)
    {
        IntPtr token = IntPtr.Zero;
        IntPtr buffer = IntPtr.Zero;
        try
        {
            if (!NativeMethods.OpenProcessToken(NativeMethods.GetCurrentProcess(), TokenQuery, out token))
            {
                return null;
            }

            _ = NativeMethods.GetTokenInformation(token, informationClass, IntPtr.Zero, 0, out int needed);
            if (needed <= 0)
            {
                return null;
            }

            buffer = Marshal.AllocHGlobal(needed);
            if (!NativeMethods.GetTokenInformation(token, informationClass, buffer, needed, out _))
            {
                return null;
            }

            return SidToString(Marshal.ReadIntPtr(buffer));
        }
        finally
        {
            if (buffer != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(buffer);
            }

            if (token != IntPtr.Zero)
            {
                _ = NativeMethods.CloseHandle(token);
            }
        }
    }

    private static string? SidToString(IntPtr sid)
    {
        IntPtr text = IntPtr.Zero;
        try
        {
            return NativeMethods.ConvertSidToStringSidW(sid, out text) ? Marshal.PtrToStringUni(text) : null;
        }
        finally
        {
            if (text != IntPtr.Zero)
            {
                _ = NativeMethods.LocalFree(text);
            }
        }
    }

    private static class NativeMethods
    {
        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool GetTokenInformation(IntPtr token, int informationClass, IntPtr information, int length, out int returnLength);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool ConvertSidToStringSidW(IntPtr sid, out IntPtr stringSid);

        [DllImport("kernel32.dll")]
        internal static extern IntPtr GetCurrentProcess();

        [DllImport("kernel32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool CloseHandle(IntPtr handle);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
        internal static extern uint GetNamedSecurityInfoW(
            string objectName, int objectType, uint securityInfo, out IntPtr owner, IntPtr group, IntPtr dacl, IntPtr sacl, out IntPtr securityDescriptor);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(
            string stringSecurityDescriptor, uint stringSdRevision, out IntPtr securityDescriptor, out uint securityDescriptorSize);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool GetSecurityDescriptorDacl(
            IntPtr securityDescriptor, [MarshalAs(UnmanagedType.Bool)] out bool daclPresent, out IntPtr dacl, [MarshalAs(UnmanagedType.Bool)] out bool daclDefaulted);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
        internal static extern uint SetNamedSecurityInfoW(
            string objectName, int objectType, uint securityInfo, IntPtr owner, IntPtr group, IntPtr dacl, IntPtr sacl);

        [DllImport("kernel32.dll")]
        internal static extern IntPtr LocalFree(IntPtr handle);
    }
}
