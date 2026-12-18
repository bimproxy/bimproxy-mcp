// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using BenchmarkDotNet.Attributes;
using BIMproxy.Transport.Framing;

namespace BIMproxy.Benchmarks;

/// <summary>
/// Measures <see cref="FrameCodec"/> write and read round-trip throughput and allocations over a <see cref="MemoryStream"/>.
/// </summary>
[MemoryDiagnoser]
[SuppressMessage("Design", "CA1515:Consider making public types internal", Justification = "BenchmarkDotNet requires public benchmark classes.")]
public class FrameCodecBenchmarks : IDisposable
{
    private const int MaxMessageBytes = 16 * 1024 * 1024;

    private byte[] _payload = [];
    private MemoryStream _stream = new();

    /// <summary>Gets or sets the payload size in bytes (1 KiB, 64 KiB, 1 MiB).</summary>
    [Params(1024, 64 * 1024, 1024 * 1024)]
    public int PayloadBytes { get; set; }

    /// <summary>Allocates the deterministic payload and pre-sized backing stream.</summary>
    [GlobalSetup]
    public void GlobalSetup()
    {
        _payload = new byte[PayloadBytes];
        for (int i = 0; i < _payload.Length; i++)
        {
            _payload[i] = (byte)(i & 0xFF);
        }

        _stream.Dispose();
        _stream = new MemoryStream(FrameCodec.HeaderSize + PayloadBytes);
    }

    /// <summary>Releases benchmark resources.</summary>
    [GlobalCleanup]
    public void GlobalCleanup() => Dispose();

    /// <summary>Writes one frame to the stream and reads it back.</summary>
    /// <returns>The payload length read back.</returns>
    [Benchmark]
    public async Task<int> RoundTripAsync()
    {
        _stream.Position = 0;
        _stream.SetLength(0);

        await FrameCodec.WriteAsync(_stream, new ArraySegment<byte>(_payload), MaxMessageBytes, CancellationToken.None).ConfigureAwait(false);
        _stream.Position = 0;

        using RentedFrame? frame = await FrameCodec.ReadAsync(_stream, MaxMessageBytes, CancellationToken.None).ConfigureAwait(false);
        return frame?.Length ?? 0;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }

    /// <summary>Disposes managed resources.</summary>
    /// <param name="disposing">True when called from <see cref="Dispose()"/>.</param>
    protected virtual void Dispose(bool disposing)
    {
        if (disposing)
        {
            _stream.Dispose();
        }
    }
}
