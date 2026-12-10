// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Concurrent;
using System.IO;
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

public sealed class PipeHostDoSTests
{
    private const int MaxMessageBytes = 1024 * 1024;
    private const string SecretCanary = "CANARY-SECRET-PAYLOAD-NEVER-LOG";

    [Fact]
    public void Default_limits_match_security_baseline()
    {
        JsonRpcConnection.MaxProtocolErrors.Should().Be(8);
        JsonRpcConnection.DefaultWriteTimeout.Should().Be(TimeSpan.FromSeconds(5));

        var options = new PipeHostOptions
        {
            PipeName = "test-pipe",
            Token = "test-token",
            Hello = new HelloResult(IpcProtocol.Version, "test", "0", "0", "instance"),
        };

        options.WriteTimeout.Should().Be(TimeSpan.FromSeconds(5));
        options.HandshakeTimeout.Should().Be(TimeSpan.FromSeconds(5));
        options.MaxConnections.Should().Be(16);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void JsonRpcConnection_rejects_non_positive_write_timeout(int milliseconds)
    {
        using var stream = new MemoryStream();
        Action act = () => _ = new JsonRpcConnection(stream, MaxMessageBytes, null, NullLogger.Instance, TimeSpan.FromMilliseconds(milliseconds));

        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public async Task Read_loop_is_not_blocked_by_stalled_error_write_and_closes_on_write_timeout()
    {
        byte[] frame1 = WrapFrame(Encoding.UTF8.GetBytes("not-json-" + SecretCanary));
        byte[] frame2 = WrapFrame(Encoding.UTF8.GetBytes("also-not-json-" + SecretCanary));
        using var stream = new BlockingWriteStream([frame1, frame2]);
        var logger = new RecordingLogger();

        using var connection = new JsonRpcConnection(stream, MaxMessageBytes, null, logger, TimeSpan.FromMilliseconds(200));
        Task runTask = connection.RunAsync(TestContext.Current.CancellationToken);

        // Both frames must be read even while the first error reply is stuck in WriteAsync.
        await stream.SecondFrameRead.Task.WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);
        await stream.WriteStarted.Task.WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);

        await runTask.WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);

        connection.Closed.IsCancellationRequested.Should().BeTrue();
        logger.Entries.Should().Contain(e => e.Level == LogLevel.Warning && e.EventId.Id == 1004);
        logger.Entries.Should().NotContain(e => e.Message.Contains(SecretCanary, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Client_that_never_reads_while_server_sends_errors_is_closed_within_timeout_and_frees_slot()
    {
        string pipeName = SessionTokens.GeneratePipeName(Environment.ProcessId);
        string token = SessionTokens.GenerateToken();
        var logger = new RecordingLogger();
        using var stop = new CancellationTokenSource();

        var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int sawConnected = 0;

        var host = new PipeHost(
            new PipeHostOptions
            {
                PipeName = pipeName,
                Token = token,
                Hello = new HelloResult(IpcProtocol.Version, "dos-test", "0", "0", "dos-instance"),
                MaxConnections = 1,
                MaxMessageBytes = MaxMessageBytes,
                HandshakeTimeout = TimeSpan.FromSeconds(2),
                WriteTimeout = TimeSpan.FromMilliseconds(300),
            },
            new DoSTestHandler(),
            logger);

        host.ConnectionCountChanged += (_, count) =>
        {
            if (count == 1 && Interlocked.Exchange(ref sawConnected, 1) == 0)
            {
                connected.TrySetResult();
            }
            else if (count == 0 && Volatile.Read(ref sawConnected) == 1)
            {
                disconnected.TrySetResult();
            }
        };

        Task hostTask = host.RunAsync(stop.Token);
        try
        {
            // Keep the stalled client handle open throughout the test while never reading responses.
            using NamedPipeClientStream stalledClient = await ConnectAndAuthenticateRawAsync(pipeName, token, TestContext.Current.CancellationToken);
            await connected.Task.WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);

            // Send 10 valid requests that each trigger a ~24 KiB error response (~240 KiB > 64 KiB kernel pipe buffer) without reading.
            await WriteRequestsWithoutReadingAsync(stalledClient, "big_error", count: 10, TestContext.Current.CancellationToken);

            await disconnected.Task.WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);

            // The single slot must now be free for a fresh valid client even while stalledClient is still open.
            await VerifyValidEchoAsync(pipeName, token, TestContext.Current.CancellationToken);

            logger.Entries.Should().Contain(e => e.Level == LogLevel.Warning && e.EventId.Id == 1004);
            logger.Entries.Should().NotContain(e => e.Message.Contains(SecretCanary, StringComparison.Ordinal));
        }
        finally
        {
            await stop.CancelAsync();
            await hostTask;
        }
    }

    [Fact]
    public async Task Connection_stays_open_below_protocol_error_limit_and_closes_at_limit()
    {
        string pipeName = SessionTokens.GeneratePipeName(Environment.ProcessId);
        string token = SessionTokens.GenerateToken();
        var logger = new RecordingLogger();
        using var stop = new CancellationTokenSource();

        var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int sawConnected = 0;

        var host = new PipeHost(
            new PipeHostOptions
            {
                PipeName = pipeName,
                Token = token,
                Hello = new HelloResult(IpcProtocol.Version, "dos-test", "0", "0", "dos-instance"),
                MaxConnections = 1,
                MaxMessageBytes = MaxMessageBytes,
                HandshakeTimeout = TimeSpan.FromSeconds(2),
            },
            new DoSTestHandler(),
            logger);

        host.ConnectionCountChanged += (_, count) =>
        {
            if (count == 1)
            {
                Interlocked.Exchange(ref sawConnected, 1);
            }
            else if (count == 0 && Volatile.Read(ref sawConnected) == 1)
            {
                disconnected.TrySetResult();
            }
        };

        Task hostTask = host.RunAsync(stop.Token);
        try
        {
            using NamedPipeClientStream pipe = await ConnectAndAuthenticateRawAsync(pipeName, token, TestContext.Current.CancellationToken);
            byte[] badFrame = WrapFrame(Encoding.UTF8.GetBytes("not-json-" + SecretCanary));

            // 7 protocol errors (MaxProtocolErrors - 1): each yields ParseError and keeps the connection open.
            for (int i = 0; i < JsonRpcConnection.MaxProtocolErrors - 1; i++)
            {
                await pipe.WriteAsync(badFrame, TestContext.Current.CancellationToken);
                JsonRpcMessage errorReply = await Handshake.ReadMessageAsync(pipe, MaxMessageBytes, TestContext.Current.CancellationToken)
                    .WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);
                errorReply.Error.Should().NotBeNull();
                errorReply.Error!.Code.Should().Be(JsonRpcErrorCodes.ParseError);
            }

            // Connection is still usable after 7 protocol errors.
            await Handshake.WriteMessageAsync(
                pipe,
                new JsonRpcMessage { Id = 42, Method = "echo", Params = JsonDocument.Parse("{\"stillAlive\":true}").RootElement.Clone() },
                MaxMessageBytes,
                TestContext.Current.CancellationToken);
            JsonRpcMessage echoReply = await Handshake.ReadMessageAsync(pipe, MaxMessageBytes, TestContext.Current.CancellationToken)
                .WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);
            echoReply.Result.Should().NotBeNull();
            echoReply.Result!.Value.GetProperty("stillAlive").GetBoolean().Should().BeTrue();

            // The 8th protocol error closes the connection.
            await pipe.WriteAsync(badFrame, TestContext.Current.CancellationToken);

            byte[] buffer = new byte[16];
            int read = await pipe.ReadAsync(buffer, TestContext.Current.CancellationToken)
                .AsTask()
                .WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);
            read.Should().Be(0, "the host must close the connection once MaxProtocolErrors is reached");

            await disconnected.Task.WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);
            await VerifyValidEchoAsync(pipeName, token, TestContext.Current.CancellationToken);

            logger.Entries.Should().Contain(e => e.Level == LogLevel.Warning && e.EventId.Id == 1001);
            logger.Entries.Should().NotContain(e => e.Message.Contains(SecretCanary, StringComparison.Ordinal));
        }
        finally
        {
            await stop.CancelAsync();
            await hostTask;
        }
    }

    [Fact]
    public async Task Pipelined_burst_exceeding_protocol_error_limit_closes_connection_without_reading()
    {
        string pipeName = SessionTokens.GeneratePipeName(Environment.ProcessId);
        string token = SessionTokens.GenerateToken();
        using var stop = new CancellationTokenSource();

        var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int sawConnected = 0;

        var host = new PipeHost(
            new PipeHostOptions
            {
                PipeName = pipeName,
                Token = token,
                Hello = new HelloResult(IpcProtocol.Version, "dos-test", "0", "0", "dos-instance"),
                MaxConnections = 1,
                MaxMessageBytes = MaxMessageBytes,
                HandshakeTimeout = TimeSpan.FromSeconds(2),
            },
            new DoSTestHandler(),
            NullLogger.Instance);

        host.ConnectionCountChanged += (_, count) =>
        {
            if (count == 1)
            {
                Interlocked.Exchange(ref sawConnected, 1);
            }
            else if (count == 0 && Volatile.Read(ref sawConnected) == 1)
            {
                disconnected.TrySetResult();
            }
        };

        Task hostTask = host.RunAsync(stop.Token);
        try
        {
            using NamedPipeClientStream pipe = await ConnectAndAuthenticateRawAsync(pipeName, token, TestContext.Current.CancellationToken);
            byte[] oneBad = WrapFrame("x"u8.ToArray());
            byte[] burst = new byte[oneBad.Length * (JsonRpcConnection.MaxProtocolErrors + 2)];
            for (int i = 0; i < JsonRpcConnection.MaxProtocolErrors + 2; i++)
            {
                Buffer.BlockCopy(oneBad, 0, burst, i * oneBad.Length, oneBad.Length);
            }

            try
            {
                await pipe.WriteAsync(burst, TestContext.Current.CancellationToken);
            }
            catch (IOException)
            {
                // Acceptable if the host closes the pipe before the client finishes flushing.
            }

            await disconnected.Task.WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);
            await VerifyValidEchoAsync(pipeName, token, TestContext.Current.CancellationToken);
        }
        finally
        {
            await stop.CancelAsync();
            await hostTask;
        }
    }

    [Fact]
    public async Task Four_hostile_clients_cannot_block_a_fifth_valid_client()
    {
        string pipeName = SessionTokens.GeneratePipeName(Environment.ProcessId);
        string token = SessionTokens.GenerateToken();
        using var stop = new CancellationTokenSource();

        var host = new PipeHost(
            new PipeHostOptions
            {
                PipeName = pipeName,
                Token = token,
                Hello = new HelloResult(IpcProtocol.Version, "dos-test", "0", "0", "dos-instance"),
                MaxConnections = 4,
                MaxMessageBytes = MaxMessageBytes,
                HandshakeTimeout = TimeSpan.FromSeconds(2),
                WriteTimeout = TimeSpan.FromSeconds(1),
            },
            new DoSTestHandler(),
            NullLogger.Instance);

        Task hostTask = host.RunAsync(stop.Token);
        try
        {
            // Keep all 4 hostile clients open without disposing them to prove they cannot hold slots.
            using var silentUnauthenticated = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await silentUnauthenticated.ConnectAsync(TestContext.Current.CancellationToken);

            using NamedPipeClientStream garbageBurstClient = await ConnectAndAuthenticateRawAsync(pipeName, token, TestContext.Current.CancellationToken);
            using NamedPipeClientStream stalledReaderClient = await ConnectAndAuthenticateRawAsync(pipeName, token, TestContext.Current.CancellationToken);
            using NamedPipeClientStream oversizedFrameClient = await ConnectAndAuthenticateRawAsync(pipeName, token, TestContext.Current.CancellationToken);

            // Trigger all 3 authenticated hostile behaviors in parallel while silentUnauthenticated sits idle.
            byte[] badFrame = WrapFrame("x"u8.ToArray());
            byte[] burst = Enumerable.Repeat(badFrame, JsonRpcConnection.MaxProtocolErrors).SelectMany(static b => b).ToArray();
            Task t1 = IgnoreIoExceptionAsync(() => garbageBurstClient.WriteAsync(burst, TestContext.Current.CancellationToken).AsTask());
            Task t2 = WriteRequestsWithoutReadingAsync(stalledReaderClient, "big_error", count: 10, TestContext.Current.CancellationToken);
            Task t3 = IgnoreIoExceptionAsync(() => oversizedFrameClient.WriteAsync(new byte[] { 0xFF, 0xFF, 0xFF, 0xFF }, TestContext.Current.CancellationToken).AsTask());
            await Task.WhenAll(t1, t2, t3);

            // A fifth valid client must connect and complete a round trip cleanly.
            await VerifyValidEchoAsync(pipeName, token, TestContext.Current.CancellationToken);
        }
        finally
        {
            await stop.CancelAsync();
            await hostTask;
        }
    }

    [Fact]
    public async Task Four_stalled_readers_cannot_block_a_fifth_valid_client()
    {
        string pipeName = SessionTokens.GeneratePipeName(Environment.ProcessId);
        string token = SessionTokens.GenerateToken();
        using var stop = new CancellationTokenSource();

        var allFourConnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var host = new PipeHost(
            new PipeHostOptions
            {
                PipeName = pipeName,
                Token = token,
                Hello = new HelloResult(IpcProtocol.Version, "dos-test", "0", "0", "dos-instance"),
                MaxConnections = 4,
                MaxMessageBytes = MaxMessageBytes,
                HandshakeTimeout = TimeSpan.FromSeconds(2),
                WriteTimeout = TimeSpan.FromMilliseconds(350),
            },
            new DoSTestHandler(),
            NullLogger.Instance);

        host.ConnectionCountChanged += (_, count) =>
        {
            if (count == 4)
            {
                allFourConnected.TrySetResult();
            }
        };

        Task hostTask = host.RunAsync(stop.Token);
        NamedPipeClientStream[] hostileClients = new NamedPipeClientStream[4];
        try
        {
            for (int i = 0; i < hostileClients.Length; i++)
            {
                hostileClients[i] = await ConnectAndAuthenticateRawAsync(pipeName, token, TestContext.Current.CancellationToken);
            }

            await allFourConnected.Task.WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);

            // All 4 slots are saturated by authenticated clients that trigger large errors and never read.
            await Task.WhenAll(hostileClients.Select(c => WriteRequestsWithoutReadingAsync(c, "big_error", count: 10, TestContext.Current.CancellationToken)));

            // All 4 handles remain open; a fifth valid client must still connect and succeed once write timeouts release slots.
            await VerifyValidEchoAsync(pipeName, token, TestContext.Current.CancellationToken);
        }
        finally
        {
            foreach (NamedPipeClientStream? client in hostileClients)
            {
                client?.Dispose();
            }

            await stop.CancelAsync();
            await hostTask;
        }
    }

    private static async Task<NamedPipeClientStream> ConnectAndAuthenticateRawAsync(string pipeName, string token, CancellationToken cancellationToken)
    {
        var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try
        {
            await pipe.ConnectAsync(cancellationToken);
            var hello = new HelloParams(IpcProtocol.Version, token, "dos-client", "0");
            JsonElement parameters = JsonSerializer.SerializeToElement(hello, ContractsJsonContext.Default.HelloParams);
            await Handshake.WriteMessageAsync(
                pipe,
                new JsonRpcMessage { Id = Handshake.HelloRequestId, Method = IpcProtocol.HelloMethod, Params = parameters },
                MaxMessageBytes,
                cancellationToken);
            JsonRpcMessage response = await Handshake.ReadMessageAsync(pipe, MaxMessageBytes, cancellationToken);
            response.Error.Should().BeNull();
            return pipe;
        }
        catch
        {
            pipe.Dispose();
            throw;
        }
    }

    private static async Task WriteRequestsWithoutReadingAsync(NamedPipeClientStream pipe, string method, int count, CancellationToken cancellationToken)
    {
        JsonElement empty = JsonDocument.Parse("{}").RootElement.Clone();
        for (int i = 1; i <= count; i++)
        {
            try
            {
                await Handshake.WriteMessageAsync(
                    pipe,
                    new JsonRpcMessage { Id = i, Method = method, Params = empty },
                    MaxMessageBytes,
                    cancellationToken);
            }
            catch (IOException)
            {
                // Host already closed the pipe.
                break;
            }
        }
    }

    private static async Task IgnoreIoExceptionAsync(Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (IOException)
        {
            // Expected when the host closes the pipe immediately.
        }
    }

    private static async Task VerifyValidEchoAsync(string pipeName, string token, CancellationToken cancellationToken)
    {
        var sessionInfo = new SessionInfo(
            SessionInfo.CurrentSchemaVersion,
            "dos-instance",
            pipeName,
            token,
            Environment.ProcessId,
            DateTime.UtcNow,
            "dos-test",
            "0",
            IpcProtocol.Version);

        using ClientSession session = await PipeClient.ConnectAsync(
            sessionInfo,
            "valid-client",
            "0",
            MaxMessageBytes,
            TimeSpan.FromSeconds(15),
            NullLogger.Instance,
            cancellationToken);

        using JsonDocument payload = JsonDocument.Parse("{\"healthy\":true}");
        JsonElement echo = await session.Connection.SendRequestAsync("echo", payload.RootElement.Clone(), cancellationToken)
            .WaitAsync(TimeSpan.FromSeconds(15), cancellationToken);
        echo.GetProperty("healthy").GetBoolean().Should().BeTrue();
    }

    private static byte[] WrapFrame(byte[] payload)
    {
        byte[] frame = new byte[FrameCodec.HeaderSize + payload.Length];
        FrameCodec.WriteHeader(frame, payload.Length);
        Buffer.BlockCopy(payload, 0, frame, FrameCodec.HeaderSize, payload.Length);
        return frame;
    }

    private sealed class DoSTestHandler : IJsonRpcRequestHandler
    {
        private static readonly string LargeErrorMessage = SecretCanary + ":" + new string('E', 24 * 1024);

        public Task<JsonElement> HandleAsync(string method, JsonElement? parameters, CancellationToken cancellationToken) =>
            method switch
            {
                "echo" => Task.FromResult(parameters!.Value),
                "big_error" => throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, LargeErrorMessage),
                _ => throw new InvalidOperationException("Unknown method."),
            };
    }

    private sealed class BlockingWriteStream : Stream
    {
        private readonly byte[][] _frames;
        private int _frameIndex;
        private int _frameOffset;

        public BlockingWriteStream(byte[][] frames)
        {
            _frames = frames;
        }

        public TaskCompletionSource SecondFrameRead { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource WriteStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_frameIndex >= _frames.Length)
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
                return 0;
            }

            byte[] current = _frames[_frameIndex];
            int toCopy = Math.Min(buffer.Length, current.Length - _frameOffset);
            current.AsMemory(_frameOffset, toCopy).CopyTo(buffer);
            _frameOffset += toCopy;
            if (_frameOffset >= current.Length)
            {
                _frameIndex++;
                _frameOffset = 0;
                if (_frameIndex >= 2)
                {
                    SecondFrameRead.TrySetResult();
                }
            }

            return toCopy;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            WriteStarted.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class RecordingLogger : ILogger
    {
        public ConcurrentQueue<(LogLevel Level, EventId EventId, string Message)> Entries { get; } = new();

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Enqueue((logLevel, eventId, formatter(state, exception)));
    }
}
