// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Transport.Framing;

namespace BIMproxy.Transport.Hosting;

/// <summary>Reads and writes the raw frames of the handshake, before the JSON-RPC connection starts.</summary>
internal static class Handshake
{
    public const long HelloRequestId = 0;

    /// <summary>Size limit of the frames exchanged before authentication: a hello is a few hundred bytes.</summary>
    public const int MaxHandshakeBytes = 4 * 1024;

    public static async Task<JsonRpcMessage> ReadMessageAsync(Stream stream, int maxMessageBytes, CancellationToken cancellationToken)
    {
        using RentedFrame? frame = await FrameCodec.ReadAsync(stream, maxMessageBytes, cancellationToken).ConfigureAwait(false)
            ?? throw new TransportException("Connection closed during the handshake.");
        try
        {
            return JsonSerializer.Deserialize(frame.Span, ContractsJsonContext.Default.JsonRpcMessage)
                ?? throw new TransportException("Empty handshake message.");
        }
        catch (JsonException ex)
        {
            throw new TransportException("Malformed handshake message.", ex);
        }
    }

    public static Task WriteMessageAsync(Stream stream, JsonRpcMessage message, int maxMessageBytes, CancellationToken cancellationToken)
    {
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(message, ContractsJsonContext.Default.JsonRpcMessage);
        return FrameCodec.WriteAsync(stream, new ArraySegment<byte>(payload), maxMessageBytes, cancellationToken);
    }
}
