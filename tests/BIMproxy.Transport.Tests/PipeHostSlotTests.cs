// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO.Pipes;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Transport.Framing;
using BIMproxy.Transport.Hosting;
using BIMproxy.Transport.Rpc;
using BIMproxy.Transport.Security;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace BIMproxy.Transport.Tests;

/// <summary>
/// Connection slots of <see cref="PipeHost"/>: lingering clients must never lock the add-in out. A full host makes
/// room by closing the connection idle the longest, never one with a call in flight; a dead peer frees its slot at once.
/// </summary>
public sealed class PipeHostSlotTests
{
    private const int MaxMessageBytes = 1024 * 1024;
    private const string ClientNameCanary = "CANARY-CLIENT-NAME";
    private const int SlotsExhaustedEventId = 1104;
    private const int IdleEvictedEventId = 1105;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void Defaults_leave_room_for_several_clients_and_protect_a_fresh_connection()
    {
        var options = new PipeHostOptions
        {
            PipeName = "test-pipe",
            Token = "test-token",
            Hello = new HelloResult(IpcProtocol.Version, "test", "0", "0", "instance"),
        };

        options.MaxConnections.Should().Be(16);
        options.MinIdleBeforeEviction.Should().Be(TimeSpan.FromMilliseconds(500));
    }

    [Fact]
    public async Task A_newcomer_beyond_the_limit_connects_within_a_second_and_the_oldest_idle_client_is_closed()
    {
        const int Max = 3;
        await using var host = new TestHost(Max);
        var idle = new List<ClientSession>();
        try
        {
            for (int i = 0; i < Max; i++)
            {
                ClientSession session = await host.ConnectAsync();
                idle.Add(session);
                await EchoAsync(session, i);
            }

            await host.WaitForConnectionCountAsync(Max);

            // Every client is now idle past the grace period that protects a freshly authenticated one.
            await Task.Delay(TimeSpan.FromMilliseconds(700), Ct);

            var watch = Stopwatch.StartNew();
            using ClientSession newcomer = await host.ConnectAsync();
            await EchoAsync(newcomer, 100);
            watch.Stop();
            watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(1), "a full host makes room at once instead of waiting for a client to leave");

            await WaitClosedAsync(idle[0]);
            idle[1].IsConnected.Should().BeTrue();
            idle[2].IsConnected.Should().BeTrue();

            // A second newcomer in the same exhaustion episode closes the next idle client and logs no second warning.
            await Task.Delay(TimeSpan.FromMilliseconds(700), Ct);
            using ClientSession second = await host.ConnectAsync();
            await EchoAsync(second, 101);
            await WaitClosedAsync(idle[1]);

            host.Logger.Count(SlotsExhaustedEventId, LogLevel.Warning).Should().Be(1);
            host.Logger.Count(IdleEvictedEventId, LogLevel.Information).Should().Be(2);
            host.Logger.Entries.Where(e => e.EventId.Id is SlotsExhaustedEventId or IdleEvictedEventId)
                .Should().NotContain(e => e.Message.Contains(ClientNameCanary, StringComparison.Ordinal), "slot logs carry counts only, no client text");
        }
        finally
        {
            idle.ForEach(s => s.Dispose());
        }
    }

    [Fact]
    public async Task A_connection_with_a_call_in_flight_is_never_evicted()
    {
        await using var host = new TestHost(maxConnections: 1);
        using ClientSession busy = await host.ConnectAsync();
        await host.WaitForConnectionCountAsync(1);

        using JsonDocument empty = JsonDocument.Parse("{}");
        Task<JsonElement> blockedCall = busy.Connection.SendRequestAsync("block", empty.RootElement.Clone(), Ct);
        await host.Handler.BlockEntered.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);

        // The newcomer authenticates (no slot needed for that) and then waits: the only connection has a call in flight.
        await Task.Delay(TimeSpan.FromMilliseconds(700), Ct);
        using ClientSession newcomer = await host.ConnectAsync();
        Task<JsonElement> newcomerCall = newcomer.Connection.SendRequestAsync("echo", Payload(7), Ct);

        await Task.Delay(TimeSpan.FromSeconds(2), Ct);
        busy.IsConnected.Should().BeTrue("a connection with a call in flight is never evicted");
        blockedCall.IsCompleted.Should().BeFalse();
        newcomerCall.IsCompleted.Should().BeFalse("the newcomer waits while every connection is busy");
        host.Logger.Count(IdleEvictedEventId, LogLevel.Information).Should().Be(0);
        host.Logger.Count(SlotsExhaustedEventId, LogLevel.Warning).Should().Be(1);

        // Once the call has finished and its response is delivered, the busy client becomes idle and the newcomer gets the slot.
        host.Handler.ReleaseBlock();
        JsonElement result = await blockedCall.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        result.GetProperty("released").GetBoolean().Should().BeTrue();

        JsonElement echo = await newcomerCall.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        echo.GetProperty("n").GetInt32().Should().Be(7);
        await WaitClosedAsync(busy);
        host.Logger.Count(IdleEvictedEventId, LogLevel.Information).Should().Be(1);
    }

    [Fact]
    public async Task An_unauthenticated_peer_never_evicts_an_authenticated_client()
    {
        await using var host = new TestHost(maxConnections: 1, handshakeTimeout: TimeSpan.FromSeconds(1));
        using ClientSession client = await host.ConnectAsync();
        await host.WaitForConnectionCountAsync(1);
        await Task.Delay(TimeSpan.FromMilliseconds(700), Ct);

        // A silent peer, then a peer with a wrong token: neither may close the idle authenticated client.
        using (var silent = new NamedPipeClientStream(".", host.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly))
        {
            await silent.ConnectAsync(Ct);
            await Task.Delay(TimeSpan.FromMilliseconds(1500), Ct);
        }

        Func<Task> wrongToken = () => host.ConnectAsync(SessionTokens.GenerateToken());
        await wrongToken.Should().ThrowAsync<JsonRpcException>();

        client.IsConnected.Should().BeTrue();
        await EchoAsync(client, 3);
        host.Logger.Count(IdleEvictedEventId, LogLevel.Information).Should().Be(0);
    }

    [Fact]
    public async Task A_client_process_killed_mid_session_frees_its_slot()
    {
        await using var host = new TestHost(maxConnections: 1);

        // A real separate process authenticates and is then killed without closing anything.
        using Process child = StartAuthenticatedChild(host.PipeName, host.Token);
        try
        {
            string? ready = await child.StandardOutput.ReadLineAsync(Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(60), Ct);
            ready.Should().Be("READY", "the child process authenticates; stderr: " + (child.HasExited ? child.StandardError.ReadToEnd() : string.Empty));
            await host.WaitForConnectionCountAsync(1);
        }
        catch
        {
            child.Kill(entireProcessTree: true);
            throw;
        }

        child.Kill(entireProcessTree: true);
        await child.WaitForExitAsync(Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct);

        // The host sees the broken pipe at once: the slot is free before any newcomer has to make room.
        var watch = Stopwatch.StartNew();
        await host.WaitForConnectionCountAsync(0, TimeSpan.FromSeconds(2));
        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(2));

        using ClientSession newcomer = await host.ConnectAsync();
        await EchoAsync(newcomer, 9);
        host.Logger.Count(IdleEvictedEventId, LogLevel.Information).Should().Be(0, "the dead peer freed its slot itself");
        host.Logger.Count(SlotsExhaustedEventId, LogLevel.Warning).Should().Be(0);
    }

    [Fact]
    public async Task A_client_that_disposes_its_pipe_frees_its_slot_at_once()
    {
        await using var host = new TestHost(maxConnections: 1);
        ClientSession first = await host.ConnectAsync();
        await host.WaitForConnectionCountAsync(1);
        first.Dispose();

        await host.WaitForConnectionCountAsync(0, TimeSpan.FromSeconds(2));
        using ClientSession second = await host.ConnectAsync();
        await EchoAsync(second, 1);
        host.Logger.Count(SlotsExhaustedEventId, LogLevel.Warning).Should().Be(0);
    }

    private static JsonElement Payload(int n)
    {
        using JsonDocument document = JsonDocument.Parse("{\"n\":" + n.ToString(System.Globalization.CultureInfo.InvariantCulture) + "}");
        return document.RootElement.Clone();
    }

    private static async Task EchoAsync(ClientSession session, int n)
    {
        JsonElement echo = await session.Connection.SendRequestAsync("echo", Payload(n), Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct);
        echo.GetProperty("n").GetInt32().Should().Be(n);
    }

    private static async Task WaitClosedAsync(ClientSession session)
    {
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using CancellationTokenRegistration registration = session.Connection.Closed.Register(() => closed.TrySetResult());
        await closed.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        session.IsConnected.Should().BeFalse();
    }

    // powershell.exe (Windows PowerShell, always present) connects, sends the hello frame built by the test, reads the reply,
    // prints READY and sleeps until it is killed.
    private static Process StartAuthenticatedChild(string pipeName, string token)
    {
        var hello = new HelloParams(IpcProtocol.Version, token, ClientNameCanary, "0");
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(
            new JsonRpcMessage { Id = Handshake.HelloRequestId, Method = IpcProtocol.HelloMethod, Params = JsonSerializer.SerializeToElement(hello, ContractsJsonContext.Default.HelloParams) },
            ContractsJsonContext.Default.JsonRpcMessage);
        byte[] frame = new byte[FrameCodec.HeaderSize + payload.Length];
        FrameCodec.WriteHeader(frame, payload.Length);
        Buffer.BlockCopy(payload, 0, frame, FrameCodec.HeaderSize, payload.Length);

        string script =
            "$ErrorActionPreference = 'Stop'\n" +
            "$pipe = New-Object System.IO.Pipes.NamedPipeClientStream('.', '" + pipeName + "', [System.IO.Pipes.PipeDirection]::InOut)\n" +
            "$pipe.Connect(20000)\n" +
            "$frame = [Convert]::FromBase64String('" + Convert.ToBase64String(frame) + "')\n" +
            "$pipe.Write($frame, 0, $frame.Length); $pipe.Flush()\n" +
            "function Read-Exactly([int]$count) { $buffer = New-Object byte[] $count; $read = 0; while ($read -lt $count) { $n = $pipe.Read($buffer, $read, $count - $read); if ($n -le 0) { throw 'closed' }; $read += $n }; return ,$buffer }\n" +
            "$header = Read-Exactly 4\n" +
            "$body = Read-Exactly ([BitConverter]::ToInt32($header, 0))\n" +
            "if (-not [Text.Encoding]::UTF8.GetString($body).Contains('\"result\"')) { throw 'rejected' }\n" +
            "[Console]::Out.WriteLine('READY'); [Console]::Out.Flush()\n" +
            "Start-Sleep -Seconds 600\n";

        var info = new ProcessStartInfo("powershell.exe", "-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand " + Convert.ToBase64String(Encoding.Unicode.GetBytes(script)))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        return Process.Start(info) ?? throw new InvalidOperationException("Cannot start powershell.exe.");
    }

    private sealed class TestHost : IAsyncDisposable
    {
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _run;
        private readonly ConcurrentQueue<int> _counts = new();
        private readonly SemaphoreSlim _countChanged = new(0);
        private int _currentCount;

        public TestHost(int maxConnections, TimeSpan? handshakeTimeout = null)
        {
            var host = new PipeHost(
                new PipeHostOptions
                {
                    PipeName = PipeName,
                    Token = Token,
                    Hello = new HelloResult(IpcProtocol.Version, "slot-test", "0", "0", "slot-instance"),
                    MaxConnections = maxConnections,
                    MaxMessageBytes = MaxMessageBytes,
                    HandshakeTimeout = handshakeTimeout ?? TimeSpan.FromSeconds(5),
                },
                Handler,
                Logger);
            host.ConnectionCountChanged += (_, count) =>
            {
                Volatile.Write(ref _currentCount, count);
                _counts.Enqueue(count);
                _countChanged.Release();
            };
            _run = host.RunAsync(_stop.Token);
        }

        public string PipeName { get; } = SessionTokens.GeneratePipeName(Environment.ProcessId);

        public string Token { get; } = SessionTokens.GenerateToken();

        public SlotTestHandler Handler { get; } = new();

        public RecordingLogger Logger { get; } = new();

        public Task<ClientSession> ConnectAsync(string? token = null)
        {
            var session = new SessionInfo(
                SessionInfo.CurrentSchemaVersion,
                "slot-instance",
                PipeName,
                token ?? Token,
                Environment.ProcessId,
                DateTime.UtcNow,
                "slot-test",
                "0",
                IpcProtocol.Version);
            return PipeClient.ConnectAsync(session, ClientNameCanary, "0", MaxMessageBytes, TimeSpan.FromSeconds(15), NullLogger.Instance, Ct);
        }

        public async Task WaitForConnectionCountAsync(int expected, TimeSpan? timeout = null)
        {
            DateTime deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(10));
            while (Volatile.Read(ref _currentCount) != expected)
            {
                TimeSpan left = deadline - DateTime.UtcNow;
                if (left <= TimeSpan.Zero || !await _countChanged.WaitAsync(left, Ct))
                {
                    throw new TimeoutException("Connection count did not reach " + expected + "; seen: " + string.Join(",", _counts));
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            Handler.ReleaseBlock();
            await _stop.CancelAsync();
            await _run;
            _stop.Dispose();
            _countChanged.Dispose();
        }
    }

    private sealed class SlotTestHandler : IJsonRpcRequestHandler
    {
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource BlockEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void ReleaseBlock() => _release.TrySetResult();

        public async Task<JsonElement> HandleAsync(string method, JsonElement? parameters, CancellationToken cancellationToken)
        {
            switch (method)
            {
                case "echo":
                    return parameters!.Value;
                case "block":
                    BlockEntered.TrySetResult();
                    await _release.Task.WaitAsync(cancellationToken);
                    using (JsonDocument document = JsonDocument.Parse("{\"released\":true}"))
                    {
                        return document.RootElement.Clone();
                    }

                default:
                    throw new InvalidOperationException("Unknown method.");
            }
        }
    }

    private sealed class RecordingLogger : ILogger
    {
        public ConcurrentQueue<(LogLevel Level, EventId EventId, string Message)> Entries { get; } = new();

        public int Count(int eventId, LogLevel level) => Entries.Count(e => e.EventId.Id == eventId && e.Level == level);

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Enqueue((logLevel, eventId, formatter(state, exception)));
    }
}
