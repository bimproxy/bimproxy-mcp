// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.IO.Pipes;

namespace BIMproxy.Transport.Security;

/// <summary>Creates pipe streams with the APIs of the current runtime (.NET Framework or .NET).</summary>
internal static class PlatformPipes
{
    /// <summary>
    /// Explicit kernel buffer size (in and out) for server named pipes.
    /// Zero-sized buffers force synchronous kernel rendezvous on Windows NPFS, where a write IRP cannot complete
    /// until the peer reads every byte; 64 KiB absorbs pipelined frames and typical responses while keeping
    /// worst-case kernel pool usage small (32 instances x 2 directions x 64 KiB = 4 MiB with the default 16 connections).
    /// </summary>
    internal const int PipeBufferSize = 64 * 1024;

    /// <summary>Creates one server instance of the pipe.</summary>
    /// <param name="pipeName">Pipe name.</param>
    /// <param name="maxInstances">Maximum number of instances.</param>
    /// <param name="security">Pipe security.</param>
    /// <param name="firstInstance">True for the first instance: creation then fails if another process already owns the name.</param>
    /// <returns>The server stream.</returns>
    public static NamedPipeServerStream CreateServer(string pipeName, int maxInstances, PipeSecurity security, bool firstInstance = false)
    {
#if NETFRAMEWORK
        // .NET Framework has no FirstPipeInstance: squatting is caught by the client-side owner check instead.
        _ = firstInstance;
        PipeOptions options = PipeOptions.Asynchronous;
        return new NamedPipeServerStream(pipeName, PipeDirection.InOut, maxInstances, PipeTransmissionMode.Byte, options, PipeBufferSize, PipeBufferSize, security);
#else
        PipeOptions options = firstInstance ? PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance : PipeOptions.Asynchronous;
        return NamedPipeServerStreamAcl.Create(pipeName, PipeDirection.InOut, maxInstances, PipeTransmissionMode.Byte, options, PipeBufferSize, PipeBufferSize, security);
#endif
    }

    /// <summary>
    /// Checks that the connected server end is owned by the current user. On .NET the client already does it
    /// (<c>CurrentUserOnly</c>); .NET Framework has no such option, so it is checked explicitly.
    /// </summary>
    /// <param name="pipe">A connected client stream.</param>
    /// <exception cref="TransportException">When the owner is not the current user.</exception>
    public static void VerifyServerOwner(NamedPipeClientStream pipe)
    {
#if NETFRAMEWORK
        System.Security.Principal.IdentityReference? owner = pipe.GetAccessControl().GetOwner(typeof(System.Security.Principal.SecurityIdentifier));
        if (owner is null || (!owner.Equals(CurrentUserAcl.CurrentOwner) && !owner.Equals(CurrentUserAcl.CurrentUser)))
        {
            throw new TransportException("The pipe is not owned by the current user; refusing to send the session token.");
        }
#else
        _ = pipe;
#endif
    }

    public static NamedPipeClientStream CreateClient(string pipeName)
    {
#if NETFRAMEWORK
        return new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
#else
        // CurrentUserOnly makes the client verify that the pipe is owned by the current user (anti-squatting).
        return new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
#endif
    }
}
