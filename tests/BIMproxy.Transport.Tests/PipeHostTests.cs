// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Transport.Discovery;
using BIMproxy.Transport.Hosting;
using BIMproxy.Transport.Rpc;
using BIMproxy.Transport.Security;
using Microsoft.Extensions.Logging.Abstractions;

namespace BIMproxy.Transport.Tests;

public sealed class PipeHostTests : IAsyncLifetime
{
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
                Hello = new HelloResult(IpcProtocol.Version, "test", "0", "0", "instance"),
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
    public async Task Valid_token_connects_and_calls_round_trip()
    {
        using ClientSession session = await ConnectAsync(_token);

        JsonElement result = await session.Connection.SendRequestAsync("echo", Json("{\"x\":42}"), TestContext.Current.CancellationToken);

        session.Hello.HostKind.Should().Be("test");
        result.GetProperty("x").GetInt32().Should().Be(42);
    }

    [Fact]
    public async Task Invalid_token_is_rejected()
    {
        Func<Task> act = () => ConnectAsync("wrong-token");

        (await act.Should().ThrowAsync<JsonRpcException>()).Which.Code.Should().Be(JsonRpcErrorCodes.Unauthorized);
    }

    [Fact]
    public async Task Protocol_mismatch_is_rejected_explicitly()
    {
        using var pipe = new NamedPipeClientStream(".", _pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await pipe.ConnectAsync(TestContext.Current.CancellationToken);
        var hello = new HelloParams(IpcProtocol.Version + 1, _token, "test", "0");
        JsonElement parameters = JsonSerializer.SerializeToElement(hello, Contracts.Serialization.ContractsJsonContext.Default.HelloParams);

        await Handshake.WriteMessageAsync(pipe, new JsonRpcMessage { Id = 0, Method = IpcProtocol.HelloMethod, Params = parameters }, 1024, TestContext.Current.CancellationToken);
        JsonRpcMessage response = await Handshake.ReadMessageAsync(pipe, 1024 * 1024, TestContext.Current.CancellationToken);

        response.Error!.Code.Should().Be(JsonRpcErrorCodes.ProtocolMismatch);
    }

    [Fact]
    public async Task Client_that_never_authenticates_is_disconnected()
    {
        using var pipe = new NamedPipeClientStream(".", _pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        await pipe.ConnectAsync(TestContext.Current.CancellationToken);

        byte[] buffer = new byte[16];
        int read = await pipe.ReadAsync(buffer, TestContext.Current.CancellationToken).AsTask().WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);

        read.Should().Be(0, "the host closes unauthenticated connections after the handshake timeout");
    }

    [Fact]
    public async Task Garbage_instead_of_hello_is_rejected()
    {
        using var pipe = new NamedPipeClientStream(".", _pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        await pipe.ConnectAsync(TestContext.Current.CancellationToken);
        await pipe.WriteAsync(new byte[] { 3, 0, 0, 0, (byte)'{', (byte)'x', (byte)'}' }, TestContext.Current.CancellationToken);

        byte[] buffer = new byte[16];
        int read = await pipe.ReadAsync(buffer, TestContext.Current.CancellationToken).AsTask().WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);

        read.Should().Be(0);
    }

    [Fact]
    public async Task Handler_errors_become_json_rpc_errors_without_closing_the_connection()
    {
        using ClientSession session = await ConnectAsync(_token);

        Func<Task> fail = () => session.Connection.SendRequestAsync("fail", Json("{}"), TestContext.Current.CancellationToken);
        (await fail.Should().ThrowAsync<JsonRpcException>()).Which.Code.Should().Be(JsonRpcErrorCodes.InternalError);

        JsonElement after = await session.Connection.SendRequestAsync("echo", Json("{\"ok\":true}"), TestContext.Current.CancellationToken);
        after.GetProperty("ok").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task Client_cancellation_is_propagated_to_the_handler()
    {
        using ClientSession session = await ConnectAsync(_token);
        using var cancel = new CancellationTokenSource();

        Task<JsonElement> call = session.Connection.SendRequestAsync("wait", Json("{}"), cancel.Token);
        await _handler.WaitStarted.Task.WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);
        await cancel.CancelAsync();

        Func<Task> act = () => call;
        await act.Should().ThrowAsync<OperationCanceledException>();
        (await _handler.WaitCancelled.Task.WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken)).Should().BeTrue();
    }

    [Fact]
    public async Task Pending_calls_fail_when_the_connection_closes()
    {
        ClientSession session = await ConnectAsync(_token);
        Task<JsonElement> call = session.Connection.SendRequestAsync("wait", Json("{}"), TestContext.Current.CancellationToken);
        await _handler.WaitStarted.Task.WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);

        session.Dispose();

        Func<Task> act = () => call;
        await act.Should().ThrowAsync<TransportException>();
    }

    [Fact]
    public async Task Host_progress_notifications_arrive_in_order_before_response()
    {
        using ClientSession session = await ConnectAsync(_token);
        var received = new List<ProgressParams>();
        session.Connection.NotificationReceived += (_, e) =>
        {
            if (e.Method == IpcProtocol.ProgressMethod && e.Parameters is { } p)
            {
                ProgressParams? item = p.Deserialize(ContractsJsonContext.Default.ProgressParams);
                if (item is not null)
                {
                    lock (received)
                    {
                        received.Add(item);
                    }
                }
            }
        };

        JsonElement result = await session.Connection.SendRequestAsync("progress", Json("{\"callId\":\"c-99\"}"), TestContext.Current.CancellationToken);

        result.GetProperty("done").GetBoolean().Should().BeTrue();
        received.Should().Equal(
            new ProgressParams("c-99", 100, 300),
            new ProgressParams("c-99", 200, 300),
            new ProgressParams("c-99", 300, 300));
    }

    private Task<ClientSession> ConnectAsync(string token)
    {
        var session = new SessionInfo(SessionInfo.CurrentSchemaVersion, "instance", _pipeName, token, Environment.ProcessId, DateTime.UtcNow, "test", "0", IpcProtocol.Version);
        return PipeClient.ConnectAsync(session, "tests", "0", 1024 * 1024, TimeSpan.FromSeconds(5), NullLogger.Instance, TestContext.Current.CancellationToken);
    }

    private static JsonElement Json(string text)
    {
        using JsonDocument document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    private sealed class EchoHandler : IJsonRpcContextualRequestHandler
    {
        public TaskCompletionSource WaitStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<bool> WaitCancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<JsonElement> HandleAsync(string method, JsonElement? parameters, CancellationToken cancellationToken) =>
            HandleAsync(method, parameters, null!, cancellationToken);

        public async Task<JsonElement> HandleAsync(
            string method,
            JsonElement? parameters,
            IJsonRpcNotificationSender notifications,
            CancellationToken cancellationToken)
        {
            switch (method)
            {
                case "echo":
                    return parameters!.Value;
                case "progress":
                    string callId = parameters!.Value.GetProperty("callId").GetString()!;
                    foreach (int done in new[] { 100, 200, 300 })
                    {
                        JsonElement payload = JsonSerializer.SerializeToElement(
                            new ProgressParams(callId, done, 300),
                            ContractsJsonContext.Default.ProgressParams);
                        notifications.TrySendNotification(IpcProtocol.ProgressMethod, payload);
                    }

                    return Json("{\"done\":true}");
                case "wait":
                    WaitStarted.TrySetResult();
                    try
                    {
                        await Task.Delay(Timeout.Infinite, cancellationToken);
                    }
                    catch (OperationCanceledException)
                    {
                        WaitCancelled.TrySetResult(true);
                        throw;
                    }

                    return parameters!.Value;
                default:
                    throw new InvalidOperationException("boom");
            }
        }
    }
}

public sealed class SessionStoreTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "bimproxy-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    [Fact]
    public void Published_session_of_a_live_process_is_listed_then_removed()
    {
        var store = new SessionStore(_directory);
        using var self = System.Diagnostics.Process.GetCurrentProcess();
        var session = new SessionInfo(SessionInfo.CurrentSchemaVersion, "abc123", "pipe", "secret", self.Id, self.StartTime.ToUniversalTime(), "test", "0", IpcProtocol.Version);

        store.Publish(session);
        store.ListLive().Should().ContainSingle().Which.Should().Be(session);

        store.Remove("abc123");
        store.ListLive().Should().BeEmpty();
    }

    [Fact]
    public void Session_of_a_dead_or_reused_process_is_ignored_and_deleted()
    {
        var store = new SessionStore(_directory);
        using var self = System.Diagnostics.Process.GetCurrentProcess();
        store.Publish(new SessionInfo(SessionInfo.CurrentSchemaVersion, "stale", "pipe", "secret", self.Id, self.StartTime.ToUniversalTime().AddHours(-1), "test", "0", IpcProtocol.Version));

        store.ListLive().Should().BeEmpty();
        File.Exists(Path.Combine(_directory, "stale.json")).Should().BeFalse();
    }

    [Fact]
    public void Session_file_is_readable_by_the_current_user_only()
    {
        var store = new SessionStore(_directory);
        string path = store.Publish(new SessionInfo(SessionInfo.CurrentSchemaVersion, "acl", "pipe", "secret", 1, DateTime.UtcNow, "test", "0", IpcProtocol.Version));

        System.Security.AccessControl.FileSecurity security = new FileInfo(path).GetAccessControl();
        var rules = security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(System.Security.Principal.SecurityIdentifier));

        security.AreAccessRulesProtected.Should().BeTrue();
        rules.Count.Should().BeGreaterThan(0);
        foreach (System.Security.AccessControl.FileSystemAccessRule rule in rules)
        {
            rule.IdentityReference.Should().Be(CurrentUserAcl.CurrentUser);
        }
    }

    [Fact]
    public void Malformed_session_files_are_skipped()
    {
        Directory.CreateDirectory(_directory);
        File.WriteAllText(Path.Combine(_directory, "broken.json"), "{not json");

        new SessionStore(_directory).ListLive().Should().BeEmpty();
    }

    [Fact]
    public void Instance_ids_cannot_escape_the_folder()
    {
        Action act = () => new SessionStore(_directory).Remove("..\\..\\evil");

        act.Should().Throw<ArgumentException>();
    }
}

public sealed class SessionTokensTests
{
    [Fact]
    public void Tokens_are_256_bit_and_unique()
    {
        string a = SessionTokens.GenerateToken();
        string b = SessionTokens.GenerateToken();

        a.Should().HaveLength(43).And.NotBe(b).And.MatchRegex("^[A-Za-z0-9_-]+$");
    }

    [Theory]
    [InlineData("abc", "abc", true)]
    [InlineData("abc", "abd", false)]
    [InlineData("abc", "ab", false)]
    [InlineData("abc", "abcd", false)]
    [InlineData("abc", null, false)]
    public void Fixed_time_comparison(string expected, string? actual, bool equal)
    {
        SessionTokens.FixedTimeEquals(expected, actual).Should().Be(equal);
    }
}
