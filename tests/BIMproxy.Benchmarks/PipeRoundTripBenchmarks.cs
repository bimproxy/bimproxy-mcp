// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BenchmarkDotNet.Attributes;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Transport.Hosting;
using BIMproxy.Transport.Rpc;
using BIMproxy.Transport.Security;
using Microsoft.Extensions.Logging.Abstractions;

namespace BIMproxy.Benchmarks;

/// <summary>
/// Measures an end-to-end JSON-RPC round trip over a local Windows named pipe (<see cref="PipeClient"/> to <see cref="PipeHost"/>).
/// </summary>
[MemoryDiagnoser]
[SuppressMessage("Design", "CA1515:Consider making public types internal", Justification = "BenchmarkDotNet requires public benchmark classes.")]
public class PipeRoundTripBenchmarks : IDisposable
{
    private const int MaxMessageBytes = 16 * 1024 * 1024;

    private CancellationTokenSource? _stop;
    private Task? _hostTask;
    private ClientSession? _session;
    private JsonElement _payload;

    /// <summary>Starts the in-process <see cref="PipeHost"/> and opens an authenticated <see cref="ClientSession"/>.</summary>
    /// <returns>A task completed when the pipe session is ready.</returns>
    [GlobalSetup]
    public async Task GlobalSetupAsync()
    {
        string pipeName = SessionTokens.GeneratePipeName(Environment.ProcessId);
        string token = SessionTokens.GenerateToken();
        _stop = new CancellationTokenSource();

        var host = new PipeHost(
            new PipeHostOptions
            {
                PipeName = pipeName,
                Token = token,
                Hello = new HelloResult(IpcProtocol.Version, "bench", "0", "0", "bench-instance"),
                MaxMessageBytes = MaxMessageBytes,
                HandshakeTimeout = TimeSpan.FromSeconds(5),
            },
            new EchoHandler(),
            NullLogger.Instance);

        _hostTask = host.RunAsync(_stop.Token);

        var sessionInfo = new SessionInfo(
            SessionInfo.CurrentSchemaVersion,
            "bench-instance",
            pipeName,
            token,
            Environment.ProcessId,
            DateTime.UtcNow,
            "bench",
            "0",
            IpcProtocol.Version);

        _session = await PipeClient.ConnectAsync(
            sessionInfo,
            "benchmarks",
            "0",
            MaxMessageBytes,
            TimeSpan.FromSeconds(5),
            NullLogger.Instance,
            CancellationToken.None).ConfigureAwait(false);

        // {"data":"..."} sized to exactly 1024 UTF-8 bytes (11 bytes overhead + 1013 ASCII chars).
        string json = "{\"data\":\"" + new string('x', 1024 - 11) + "\"}";
        using JsonDocument doc = JsonDocument.Parse(json);
        _payload = doc.RootElement.Clone();
    }

    /// <summary>Closes the client session and stops the host.</summary>
    /// <returns>A task completed when the host stops.</returns>
    [GlobalCleanup]
    public async Task GlobalCleanupAsync()
    {
        _session?.Dispose();
        _session = null;

        if (_stop is not null)
        {
            await _stop.CancelAsync().ConfigureAwait(false);
        }

        if (_hostTask is not null)
        {
            await _hostTask.ConfigureAwait(false);
            _hostTask = null;
        }

        _stop?.Dispose();
        _stop = null;
    }

    /// <summary>Sends a 1 KiB JSON-RPC echo request over the named pipe and awaits the echoed response.</summary>
    /// <returns>The echoed JSON element.</returns>
    [Benchmark]
    public Task<JsonElement> RoundTrip1KiBAsync() =>
        _session!.Connection.SendRequestAsync("echo", _payload, CancellationToken.None);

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
            _session?.Dispose();
            _stop?.Dispose();
        }
    }

    private sealed class EchoHandler : IJsonRpcRequestHandler
    {
        public Task<JsonElement> HandleAsync(string method, JsonElement? parameters, CancellationToken cancellationToken) =>
            Task.FromResult(parameters!.Value);
    }
}
