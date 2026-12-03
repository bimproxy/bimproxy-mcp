// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Transport.Hosting;
using BIMproxy.Transport.Rpc;
using BIMproxy.Transport.Security;
using CsCheck;
using Microsoft.Extensions.Logging.Abstractions;

namespace BIMproxy.Transport.Tests.Fuzzing;

/// <summary>
/// End-to-end fuzz tests for <see cref="JsonRpcConnection"/> and <see cref="PipeHost"/> over a real named pipe
/// (threat model D1/D2).
/// Iteration counts: 30 iterations per frame category and 50 mixed iterations so every test finishes well under 5 s
/// and the entire suite runs well within the 30 s CI budget.
/// </summary>
public sealed class PipeConnectionFuzzTests : IAsyncLifetime
{
    private const int MaxMessageBytes = 1024 * 1024;
    private const long MaxMemoryGrowthBytes = 200L * 1024 * 1024;
    private const int CategoryIterations = 30;
    private const int MixedIterations = 50;

    private readonly string _pipeName = SessionTokens.GeneratePipeName(Environment.ProcessId);
    private readonly string _token = SessionTokens.GenerateToken();
    private readonly CancellationTokenSource _stop = new();
    private readonly EchoHandler _handler = new();
    private Task? _host;

    public ValueTask InitializeAsync()
    {
        var host = new PipeHost(
            new PipeHostOptions
            {
                PipeName = _pipeName,
                Token = _token,
                Hello = new HelloResult(IpcProtocol.Version, "fuzz-test", "0", "0", "fuzz-instance"),
                MaxMessageBytes = MaxMessageBytes,
                HandshakeTimeout = TimeSpan.FromSeconds(2),
            },
            _handler,
            NullLogger.Instance);
        _host = host.RunAsync(_stop.Token);
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        if (_host is not null)
        {
            await _host;
        }

        _stop.Dispose();
    }

    [Fact]
    public async Task Host_survives_random_payload_frames_and_accepts_new_connection()
    {
        await RunFuzzScenarioAsync(FuzzGenerators.RandomPayloadFrames(2048), CategoryIterations);
    }

    [Fact]
    public async Task Host_survives_valid_frames_with_garbage_json_and_accepts_new_connection()
    {
        await RunFuzzScenarioAsync(FuzzGenerators.ValidFramesWithGarbageJson(), CategoryIterations);
    }

    [Fact]
    public async Task Host_survives_oversized_and_zero_length_headers_and_accepts_new_connection()
    {
        await RunFuzzScenarioAsync(FuzzGenerators.OversizedOrZeroLengthFrames(MaxMessageBytes), CategoryIterations);
    }

    [Fact]
    public async Task Host_survives_half_frames_then_disconnect_and_accepts_new_connection()
    {
        await RunFuzzScenarioAsync(FuzzGenerators.HalfFrames(), CategoryIterations);
    }

    [Fact]
    public async Task Host_survives_mixed_generated_frames_within_memory_budget()
    {
        await RunFuzzScenarioAsync(FuzzGenerators.MixedHostilePipeFrames(MaxMessageBytes), MixedIterations);
    }

    private async Task RunFuzzScenarioAsync(Gen<byte[]> frameGenerator, int iterations)
    {
        using Process current = Process.GetCurrentProcess();
        current.Refresh();
        long baselinePrivateBytes = current.PrivateMemorySize64;
        long peakGrowthBytes = 0;

        var stopwatch = Stopwatch.StartNew();
        int sampleIndex = 0;
        await frameGenerator.SampleAsync(
            async rawFrame =>
            {
                _host!.IsFaulted.Should().BeFalse($"PipeHost.RunAsync faulted: {_host.Exception}");
                using var perCall = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
                perCall.CancelAfter(TimeSpan.FromSeconds(5));
                await SendRawAfterHandshakeAsync(_pipeName, _token, rawFrame, MaxMessageBytes, perCall.Token);
                _host!.IsFaulted.Should().BeFalse($"PipeHost.RunAsync faulted: {_host.Exception}");

                sampleIndex++;
                if ((sampleIndex & 7) == 0)
                {
                    current.Refresh();
                    long growth = current.PrivateMemorySize64 - baselinePrivateBytes;
                    if (growth > peakGrowthBytes)
                    {
                        peakGrowthBytes = growth;
                    }

                    growth.Should().BeLessThan(MaxMemoryGrowthBytes, "process memory growth must stay bounded below +200 MB");
                }
            },
            iter: iterations,
            threads: 1);

        using var verifyDeadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        verifyDeadline.CancelAfter(TimeSpan.FromSeconds(5));
        await VerifyHealthyConnectionAsync(_pipeName, _token, MaxMessageBytes, verifyDeadline.Token);

        current.Refresh();
        long finalGrowth = current.PrivateMemorySize64 - baselinePrivateBytes;
        if (finalGrowth > peakGrowthBytes)
        {
            peakGrowthBytes = finalGrowth;
        }

        _host!.IsFaulted.Should().BeFalse("PipeHost.RunAsync must remain healthy after fuzzing");
        stopwatch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5), "each fuzz test must complete within 5 s");
        peakGrowthBytes.Should().BeLessThan(MaxMemoryGrowthBytes, "process memory growth must stay bounded below +200 MB");
    }

    internal static async Task SendRawAfterHandshakeAsync(
        string pipeName,
        string token,
        byte[] rawBytes,
        int maxMessageBytes,
        CancellationToken cancellationToken)
    {
        using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await pipe.ConnectAsync(cancellationToken);

        var hello = new HelloParams(IpcProtocol.Version, token, "fuzz-client", "0");
        JsonElement parameters = JsonSerializer.SerializeToElement(hello, ContractsJsonContext.Default.HelloParams);
        await Handshake.WriteMessageAsync(
            pipe,
            new JsonRpcMessage { Id = Handshake.HelloRequestId, Method = IpcProtocol.HelloMethod, Params = parameters },
            maxMessageBytes,
            cancellationToken);
        JsonRpcMessage response = await Handshake.ReadMessageAsync(pipe, maxMessageBytes, cancellationToken);
        response.Error.Should().BeNull("handshake must succeed before sending fuzzed frames");

        try
        {
            if (rawBytes.Length > 0)
            {
                await pipe.WriteAsync(rawBytes, cancellationToken);
                await pipe.FlushAsync(cancellationToken);
            }
        }
        catch (IOException)
        {
            // Expected when the host detects a protocol violation and closes the pipe immediately.
        }
    }

    internal static async Task VerifyHealthyConnectionAsync(
        string pipeName,
        string token,
        int maxMessageBytes,
        CancellationToken cancellationToken)
    {
        var sessionInfo = new SessionInfo(
            SessionInfo.CurrentSchemaVersion,
            "fuzz-instance",
            pipeName,
            token,
            Environment.ProcessId,
            DateTime.UtcNow,
            "fuzz-test",
            "0",
            IpcProtocol.Version);

        using ClientSession session = await PipeClient.ConnectAsync(
            sessionInfo,
            "fuzz-verifier",
            "0",
            maxMessageBytes,
            TimeSpan.FromSeconds(4),
            NullLogger.Instance,
            cancellationToken);

        using JsonDocument payload = JsonDocument.Parse("{\"ping\":true}");
        JsonElement echo = await session.Connection.SendRequestAsync("echo", payload.RootElement.Clone(), cancellationToken);
        echo.GetProperty("ping").GetBoolean().Should().BeTrue();
    }

    internal sealed class EchoHandler : IJsonRpcRequestHandler
    {
        public Task<JsonElement> HandleAsync(string method, JsonElement? parameters, CancellationToken cancellationToken)
        {
            if (string.Equals(method, "echo", StringComparison.Ordinal) && parameters is { } value)
            {
                return Task.FromResult(value);
            }

            throw new InvalidOperationException("Unsupported method or missing parameters.");
        }
    }
}
