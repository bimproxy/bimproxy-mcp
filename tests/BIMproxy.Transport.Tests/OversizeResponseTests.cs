// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Contracts.Responses;
using BIMproxy.Transport.Hosting;
using BIMproxy.Transport.Rpc;
using BIMproxy.Transport.Security;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace BIMproxy.Transport.Tests;

/// <summary>
/// Verifies that outgoing IPC responses exceeding <c>MaxMessageBytes</c> are replaced by a structured
/// <c>limit_exceeded</c> JSON-RPC error instead of being silently dropped and leaving the client waiting until timeout.
/// </summary>
public sealed class OversizeResponseTests
{
    private const int SmallMaxMessageBytes = 512;
    private const string SecretCanary = "CANARY-OVERSIZE-SECRET-NEVER-LOG";

    [Fact]
    public async Task Oversize_handler_result_returns_limit_exceeded_immediately_and_keeps_connection_usable()
    {
        string pipeName = SessionTokens.GeneratePipeName(Environment.ProcessId);
        string token = SessionTokens.GenerateToken();
        var logger = new RecordingLogger();
        using var stop = new CancellationTokenSource();

        var host = new PipeHost(
            new PipeHostOptions
            {
                PipeName = pipeName,
                Token = token,
                Hello = new HelloResult(IpcProtocol.Version, "oversize-test", "0", "0", "oversize-instance"),
                MaxMessageBytes = SmallMaxMessageBytes,
                HandshakeTimeout = TimeSpan.FromSeconds(2),
            },
            new OversizeHandler(),
            logger);

        Task hostTask = host.RunAsync(stop.Token);
        try
        {
            using ClientSession session = await ConnectAsync(pipeName, token, TestContext.Current.CancellationToken);

            Func<Task> oversizeCall = () => session.Connection
                .SendRequestAsync("oversize_result", Json("{}"), TestContext.Current.CancellationToken)
                .WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);

            JsonRpcException ex = (await oversizeCall.Should().ThrowAsync<JsonRpcException>()).Which;
            ex.Code.Should().Be(JsonRpcErrorCodes.InternalError);
            ex.BimproxyCode.Should().Be(ErrorCodes.LimitExceeded);
            ex.Message.Should().Be("The response is too large.");

            // Connection stays alive and serves subsequent normal requests.
            JsonElement echo = await session.Connection
                .SendRequestAsync("echo", Json("{\"ok\":true}"), TestContext.Current.CancellationToken)
                .WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);
            echo.GetProperty("ok").GetBoolean().Should().BeTrue();

            logger.Entries.Should().Contain(e => e.Level == LogLevel.Warning && e.EventId.Id == 1006);
            logger.Entries.Should().NotContain(e => e.Message.Contains(SecretCanary, StringComparison.Ordinal));
        }
        finally
        {
            await stop.CancelAsync();
            await hostTask;
        }
    }

    [Fact]
    public async Task Oversize_handler_error_returns_limit_exceeded_immediately_and_keeps_connection_usable()
    {
        string pipeName = SessionTokens.GeneratePipeName(Environment.ProcessId);
        string token = SessionTokens.GenerateToken();
        var logger = new RecordingLogger();
        using var stop = new CancellationTokenSource();

        var host = new PipeHost(
            new PipeHostOptions
            {
                PipeName = pipeName,
                Token = token,
                Hello = new HelloResult(IpcProtocol.Version, "oversize-test", "0", "0", "oversize-instance"),
                MaxMessageBytes = SmallMaxMessageBytes,
                HandshakeTimeout = TimeSpan.FromSeconds(2),
            },
            new OversizeHandler(),
            logger);

        Task hostTask = host.RunAsync(stop.Token);
        try
        {
            using ClientSession session = await ConnectAsync(pipeName, token, TestContext.Current.CancellationToken);

            Func<Task> oversizeErrorCall = () => session.Connection
                .SendRequestAsync("oversize_error", Json("{}"), TestContext.Current.CancellationToken)
                .WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);

            JsonRpcException ex = (await oversizeErrorCall.Should().ThrowAsync<JsonRpcException>()).Which;
            ex.Code.Should().Be(JsonRpcErrorCodes.InternalError);
            ex.BimproxyCode.Should().Be(ErrorCodes.LimitExceeded);
            ex.Message.Should().Be("The response is too large.");

            JsonElement echo = await session.Connection
                .SendRequestAsync("echo", Json("{\"stillAlive\":true}"), TestContext.Current.CancellationToken)
                .WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);
            echo.GetProperty("stillAlive").GetBoolean().Should().BeTrue();

            logger.Entries.Should().Contain(e => e.Level == LogLevel.Warning && e.EventId.Id == 1006);
            logger.Entries.Should().NotContain(e => e.Message.Contains(SecretCanary, StringComparison.Ordinal));
        }
        finally
        {
            await stop.CancelAsync();
            await hostTask;
        }
    }

    private static Task<ClientSession> ConnectAsync(string pipeName, string token, CancellationToken cancellationToken)
    {
        var session = new SessionInfo(
            SessionInfo.CurrentSchemaVersion,
            "oversize-instance",
            pipeName,
            token,
            Environment.ProcessId,
            DateTime.UtcNow,
            "oversize-test",
            "0",
            IpcProtocol.Version);
        return PipeClient.ConnectAsync(session, "tests", "0", SmallMaxMessageBytes, TimeSpan.FromSeconds(2), NullLogger.Instance, cancellationToken);
    }

    private static JsonElement Json(string text)
    {
        using JsonDocument document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    private sealed class OversizeHandler : IJsonRpcRequestHandler
    {
        private static readonly JsonElement LargePayload = Json("{\"payload\":\"" + SecretCanary + ":" + new string('A', 2048) + "\"}");
        private static readonly string LargeErrorMessage = SecretCanary + ":" + new string('E', 2048);

        public Task<JsonElement> HandleAsync(string method, JsonElement? parameters, CancellationToken cancellationToken) =>
            method switch
            {
                "echo" => Task.FromResult(parameters!.Value),
                "oversize_result" => Task.FromResult(LargePayload),
                "oversize_error" => throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, LargeErrorMessage),
                _ => throw new JsonRpcException(JsonRpcErrorCodes.MethodNotFound, "Unknown method."),
            };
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
