// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.IO;
using System.IO.Pipes;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Transport.Rpc;
using BIMproxy.Transport.Security;
using Microsoft.Extensions.Logging;

namespace BIMproxy.Transport.Hosting;

/// <summary>An authenticated client connection to a host.</summary>
public sealed class ClientSession : IDisposable
{
    private readonly Task _readLoop;

    internal ClientSession(JsonRpcConnection connection, HelloResult hello, SessionInfo session)
    {
        Connection = connection;
        Hello = hello;
        Session = session;
        _readLoop = connection.RunAsync(CancellationToken.None);
    }

    /// <summary>Gets the JSON-RPC connection.</summary>
    public JsonRpcConnection Connection { get; }

    /// <summary>Gets the host description returned by the handshake.</summary>
    public HelloResult Hello { get; }

    /// <summary>Gets the session the client connected to.</summary>
    public SessionInfo Session { get; }

    /// <summary>Gets a value indicating whether the connection is still open.</summary>
    public bool IsConnected => !Connection.Closed.IsCancellationRequested && !_readLoop.IsCompleted;

    /// <inheritdoc />
    public void Dispose() => Connection.Dispose();
}

/// <summary>Client side of the IPC, used by the MCP server.</summary>
public static class PipeClient
{
    /// <summary>Connects to a host and authenticates.</summary>
    /// <param name="session">Session file of the host.</param>
    /// <param name="clientName">Client name, recorded in the audit journal.</param>
    /// <param name="clientVersion">Client version.</param>
    /// <param name="maxMessageBytes">Maximum message size.</param>
    /// <param name="timeout">Connection and handshake timeout.</param>
    /// <param name="logger">Logger.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The authenticated session.</returns>
    /// <exception cref="TransportException">When the host cannot be reached.</exception>
    /// <exception cref="JsonRpcException">When the host rejects the client (token, protocol version).</exception>
    public static Task<ClientSession> ConnectAsync(
        SessionInfo session,
        string clientName,
        string clientVersion,
        int maxMessageBytes,
        TimeSpan timeout,
        ILogger logger,
        CancellationToken cancellationToken) =>
        ConnectAsync(session, clientName, clientVersion, maxMessageBytes, timeout, logger, incomingHandler: null, cancellationToken);

    /// <summary>Connects to a host, authenticates, and optionally handles incoming host-to-client JSON-RPC requests.</summary>
    /// <param name="session">Session file of the host.</param>
    /// <param name="clientName">Client name, recorded in the audit journal.</param>
    /// <param name="clientVersion">Client version.</param>
    /// <param name="maxMessageBytes">Maximum message size.</param>
    /// <param name="timeout">Connection and handshake timeout.</param>
    /// <param name="logger">Logger.</param>
    /// <param name="incomingHandler">Optional handler for requests initiated by the host; null for a pure client.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The authenticated session.</returns>
    /// <exception cref="TransportException">When the host cannot be reached.</exception>
    /// <exception cref="JsonRpcException">When the host rejects the client (token, protocol version).</exception>
    public static async Task<ClientSession> ConnectAsync(
        SessionInfo session,
        string clientName,
        string clientVersion,
        int maxMessageBytes,
        TimeSpan timeout,
        ILogger logger,
        IJsonRpcRequestHandler? incomingHandler,
        CancellationToken cancellationToken)
    {
        if (session is null)
        {
            throw new ArgumentNullException(nameof(session));
        }

        NamedPipeClientStream pipe = PlatformPipes.CreateClient(session.PipeName);
        try
        {
            using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(timeout);

            try
            {
                await pipe.ConnectAsync(deadline.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TransportException("The BIMproxy add-in did not accept the connection in time.", ex);
            }

            // Before the token leaves this process: the pipe must be owned by the current user (anti-squatting).
            PlatformPipes.VerifyServerOwner(pipe);

            var hello = new HelloParams(IpcProtocol.Version, session.Token, clientName, clientVersion);
            JsonElement parameters = JsonSerializer.SerializeToElement(hello, ContractsJsonContext.Default.HelloParams);
            JsonRpcMessage response;
            try
            {
                await Handshake.WriteMessageAsync(pipe, new JsonRpcMessage { Id = Handshake.HelloRequestId, Method = IpcProtocol.HelloMethod, Params = parameters }, Handshake.MaxHandshakeBytes, deadline.Token).ConfigureAwait(false);
                response = await Handshake.ReadMessageAsync(pipe, Handshake.MaxHandshakeBytes, deadline.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
            {
                // The host accepted the pipe but did not answer the handshake in time (busy host, or a host that is
                // shutting down): same meaning for the caller as an unreachable host.
                throw new TransportException("The BIMproxy add-in did not answer the handshake in time.", ex);
            }
            catch (IOException ex)
            {
                // The host closed the pipe during the handshake (Revit closing, or a second client won the instance).
                throw new TransportException("The BIMproxy add-in closed the connection during the handshake.", ex);
            }

            if (response.Error is { } error)
            {
                throw new JsonRpcException(error.Code, error.Message, error.BimproxyCode);
            }

            HelloResult result = response.Result?.Deserialize(ContractsJsonContext.Default.HelloResult)
                ?? throw new TransportException("The host returned an empty handshake response.");

            return new ClientSession(new JsonRpcConnection(pipe, maxMessageBytes, incomingHandler, logger), result, session);
        }
        catch
        {
            pipe.Dispose();
            throw;
        }
    }
}
