// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.IO;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;

namespace BIMproxy.Transport.Security;

/// <summary>
/// Access control lists restricted to the current Windows user. Network logons are explicitly denied,
/// so the pipe cannot be reached from another machine even with the same account.
/// This file and <see cref="PlatformPipes"/> are the only places with runtime-specific code (docs/adr/0004-ipc-transport.md).
/// </summary>
public static class CurrentUserAcl
{
    /// <summary>Gets the SID of the current user.</summary>
    public static SecurityIdentifier CurrentUser
    {
        get
        {
            using WindowsIdentity identity = WindowsIdentity.GetCurrent();
            return identity.User ?? throw new TransportException("Cannot determine the current Windows user.");
        }
    }

    /// <summary>
    /// Gets the default owner SID of the current token: the user, or BUILTIN\Administrators for an elevated
    /// administrator. It is what a <c>CurrentUserOnly</c> client compares the pipe owner with.
    /// </summary>
    public static SecurityIdentifier CurrentOwner
    {
        get
        {
            using WindowsIdentity identity = WindowsIdentity.GetCurrent();
            return identity.Owner ?? identity.User ?? throw new TransportException("Cannot determine the current Windows user.");
        }
    }

    /// <summary>
    /// Creates the ACL of a BIMproxy pipe. Access is granted to the current user only. The owner is the token's
    /// default owner (not always the user SID): with an elevated token, the client's ownership check expects
    /// BUILTIN\Administrators. Server and client must therefore run at the same elevation level.
    /// </summary>
    /// <returns>The pipe security.</returns>
    public static PipeSecurity ForPipe()
    {
        var security = new PipeSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.SetOwner(CurrentOwner);
        security.AddAccessRule(new PipeAccessRule(CurrentUser, PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
        return security;
    }

    /// <summary>Restricts a directory to the current user, without inheritance from the parent.</summary>
    /// <param name="directory">The directory.</param>
    public static void ApplyToDirectory(DirectoryInfo directory)
    {
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(
            CurrentUser,
            FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None,
            AccessControlType.Allow));
        directory.SetAccessControl(security);
    }

    /// <summary>Restricts a file to the current user, without inheritance from the parent.</summary>
    /// <param name="file">The file.</param>
    public static void ApplyToFile(FileInfo file)
    {
        var security = new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(CurrentUser, FileSystemRights.FullControl, AccessControlType.Allow));
        file.SetAccessControl(security);
    }

    /// <summary>
    /// Creates a new file that only the current user can access: the ACL is part of the creation, so the content is never
    /// readable by anyone else, not even for an instant. Fails when the file already exists.
    /// </summary>
    /// <param name="path">Path of the new file.</param>
    /// <returns>The writable stream (the caller disposes it).</returns>
    public static FileStream CreateUserOnlyFile(string path)
    {
        var security = new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(CurrentUser, FileSystemRights.FullControl, AccessControlType.Allow));
#if NETFRAMEWORK
        return new FileStream(path, FileMode.CreateNew, FileSystemRights.FullControl, FileShare.None, 4096, FileOptions.None, security);
#else
        return new FileInfo(path).Create(FileMode.CreateNew, FileSystemRights.FullControl, FileShare.None, 4096, FileOptions.None, security);
#endif
    }
}
