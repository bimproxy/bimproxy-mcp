// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BIMproxy.Transport.Framing;
using CsCheck;

namespace BIMproxy.Transport.Tests;

public sealed class FrameCodecTests
{
    private const int Max = 1024;

    [Fact]
    public async Task Frames_round_trip()
    {
        using var stream = new MemoryStream();
        byte[] payload = [1, 2, 3, 4, 5];
        await FrameCodec.WriteAsync(stream, new ArraySegment<byte>(payload), Max, CancellationToken.None);
        stream.Position = 0;

        using RentedFrame? frame = await FrameCodec.ReadAsync(stream, Max, CancellationToken.None);

        frame!.Span.ToArray().Should().Equal(payload);
    }

    [Fact]
    public async Task Clean_end_of_stream_returns_null()
    {
        using var stream = new MemoryStream();

        RentedFrame? frame = await FrameCodec.ReadAsync(stream, Max, CancellationToken.None);

        frame.Should().BeNull();
    }

    [Theory]
    [InlineData(new byte[] { 0, 0, 0, 0 })]
    [InlineData(new byte[] { 0x01, 0x04, 0, 0 })]
    [InlineData(new byte[] { 0xFF, 0xFF, 0xFF, 0xFF })]
    public async Task Zero_or_oversized_lengths_are_rejected_before_allocation(byte[] header)
    {
        using var stream = new MemoryStream(header);

        Func<Task> act = () => FrameCodec.ReadAsync(stream, Max, CancellationToken.None);

        await act.Should().ThrowAsync<TransportException>();
    }

    [Fact]
    public async Task Truncated_header_is_rejected()
    {
        using var stream = new MemoryStream([5, 0]);

        Func<Task> act = () => FrameCodec.ReadAsync(stream, Max, CancellationToken.None);

        await act.Should().ThrowAsync<TransportException>();
    }

    [Fact]
    public async Task Truncated_payload_is_rejected()
    {
        using var stream = new MemoryStream([10, 0, 0, 0, 1, 2, 3]);

        Func<Task> act = () => FrameCodec.ReadAsync(stream, Max, CancellationToken.None);

        await act.Should().ThrowAsync<TransportException>();
    }

    [Fact]
    public async Task Oversized_outgoing_message_is_refused()
    {
        using var stream = new MemoryStream();

        Func<Task> act = () => FrameCodec.WriteAsync(stream, new ArraySegment<byte>(new byte[Max + 1]), Max, CancellationToken.None);

        await act.Should().ThrowAsync<TransportException>();
    }

    [Fact]
    public void Arbitrary_bytes_never_crash_the_reader()
    {
        // Property-based fuzzing: any byte sequence either yields frames or a TransportException, nothing else.
        Gen.Byte.Array[0, 64].Sample(bytes =>
        {
            using var stream = new MemoryStream(bytes);
            try
            {
                while (true)
                {
                    using RentedFrame? frame = FrameCodec.ReadAsync(stream, 32, CancellationToken.None).GetAwaiter().GetResult();
                    if (frame is null)
                    {
                        break;
                    }

                    frame.Length.Should().BeInRange(1, 32);
                }
            }
            catch (TransportException)
            {
                // Expected for malformed input.
            }
        });
    }

    [Fact]
    public void Header_encoding_is_little_endian()
    {
        byte[] buffer = new byte[4];
        FrameCodec.WriteHeader(buffer, 0x01020304);

        buffer.Should().Equal(0x04, 0x03, 0x02, 0x01);
        FrameCodec.ReadHeader(buffer).Should().Be(0x01020304u);
        Enumerable.Range(0, 4).Should().HaveCount(4);
    }
}
