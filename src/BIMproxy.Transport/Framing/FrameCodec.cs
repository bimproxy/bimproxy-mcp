// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Buffers;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace BIMproxy.Transport.Framing;

/// <summary>
/// Length-prefixed framing: a 4-byte little-endian unsigned length, then that many bytes of UTF-8 JSON.
/// The length is validated before any allocation, so a hostile peer cannot make us allocate more than the limit.
/// </summary>
public static class FrameCodec
{
    /// <summary>Size of the length header, in bytes.</summary>
    public const int HeaderSize = 4;

    /// <summary>Writes one frame. Callers serialize concurrent writes.</summary>
    /// <param name="stream">Destination stream.</param>
    /// <param name="payload">Frame payload.</param>
    /// <param name="maxMessageBytes">Maximum payload size.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task completed when the frame is written and flushed.</returns>
    public static async Task WriteAsync(Stream stream, ArraySegment<byte> payload, int maxMessageBytes, CancellationToken cancellationToken)
    {
        if (stream is null)
        {
            throw new ArgumentNullException(nameof(stream));
        }

        if (payload.Count == 0 || payload.Count > maxMessageBytes)
        {
            throw new TransportException(string.Format(CultureInfo.InvariantCulture, "Outgoing message size {0} is outside 1..{1} bytes.", payload.Count, maxMessageBytes));
        }

        byte[] buffer = ArrayPool<byte>.Shared.Rent(HeaderSize + payload.Count);
        try
        {
            WriteHeader(buffer, payload.Count);
            Buffer.BlockCopy(payload.Array!, payload.Offset, buffer, HeaderSize, payload.Count);
            await stream.WriteAsync(buffer, 0, HeaderSize + payload.Count, cancellationToken).ConfigureAwait(false);
            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>Reads one frame.</summary>
    /// <param name="stream">Source stream.</param>
    /// <param name="maxMessageBytes">Maximum accepted payload size.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The frame, or null when the peer closed the stream cleanly between two frames.</returns>
    /// <exception cref="TransportException">On a truncated frame, a zero length or a length above the limit.</exception>
    public static async Task<RentedFrame?> ReadAsync(Stream stream, int maxMessageBytes, CancellationToken cancellationToken)
    {
        if (stream is null)
        {
            throw new ArgumentNullException(nameof(stream));
        }

        byte[] header = new byte[HeaderSize];
        int headerRead = await ReadAtLeastAsync(stream, header, HeaderSize, cancellationToken).ConfigureAwait(false);
        if (headerRead == 0)
        {
            return null;
        }

        if (headerRead < HeaderSize)
        {
            throw new TransportException("Connection closed in the middle of a frame header.");
        }

        uint length = ReadHeader(header);
        if (length == 0 || length > (uint)maxMessageBytes)
        {
            throw new TransportException(string.Format(CultureInfo.InvariantCulture, "Incoming message size {0} is outside 1..{1} bytes.", length, maxMessageBytes));
        }

        int size = (int)length;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(size);
        try
        {
            int read = await ReadAtLeastAsync(stream, buffer, size, cancellationToken).ConfigureAwait(false);
            if (read < size)
            {
                throw new TransportException("Connection closed in the middle of a frame.");
            }

            return new RentedFrame(buffer, size);
        }
        catch
        {
            ArrayPool<byte>.Shared.Return(buffer);
            throw;
        }
    }

    internal static void WriteHeader(byte[] buffer, int length)
    {
        buffer[0] = (byte)length;
        buffer[1] = (byte)(length >> 8);
        buffer[2] = (byte)(length >> 16);
        buffer[3] = (byte)(length >> 24);
    }

    internal static uint ReadHeader(byte[] header) =>
        header[0] | ((uint)header[1] << 8) | ((uint)header[2] << 16) | ((uint)header[3] << 24);

    private static async Task<int> ReadAtLeastAsync(Stream stream, byte[] buffer, int count, CancellationToken cancellationToken)
    {
        int total = 0;
        while (total < count)
        {
            int read = await stream.ReadAsync(buffer, total, count - total, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            total += read;
        }

        return total;
    }
}

/// <summary>A frame payload in a pooled buffer. Dispose it as soon as it is deserialized.</summary>
public sealed class RentedFrame : IDisposable
{
    private byte[]? _buffer;

    internal RentedFrame(byte[] buffer, int length)
    {
        _buffer = buffer;
        Length = length;
    }

    /// <summary>Gets the payload length.</summary>
    public int Length { get; }

    /// <summary>Gets the payload.</summary>
    public ReadOnlySpan<byte> Span => new(_buffer ?? throw new ObjectDisposedException(nameof(RentedFrame)), 0, Length);

    /// <inheritdoc />
    public void Dispose()
    {
        byte[]? buffer = Interlocked.Exchange(ref _buffer, null);
        if (buffer is not null)
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
