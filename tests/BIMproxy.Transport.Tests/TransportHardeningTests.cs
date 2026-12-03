// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.IO;
using System.IO.Pipes;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Transport.Discovery;
using BIMproxy.Transport.Hosting;
using BIMproxy.Transport.Rpc;
using BIMproxy.Transport.Security;
using Microsoft.Extensions.Logging.Abstractions;

namespace BIMproxy.Transport.Tests;

public sealed class TransportHardeningTests
{
    [Fact]
    public void Handshake_limit_is_small()
    {
        Handshake.MaxHandshakeBytes.Should().BeLessThanOrEqualTo(4096);
    }

    [Fact]
    public async Task Peers_that_connect_and_close_or_send_garbage_do_not_exhaust_a_single_slot_host()
    {
        string pipeName = SessionTokens.GeneratePipeName(Environment.ProcessId);
        string token = SessionTokens.GenerateToken();
        using var stop = new CancellationTokenSource();
        Task host = StartHost(pipeName, token, stop.Token);
        try
        {
            for (int i = 0; i < 12; i++)
            {
                using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.ConnectAsync(TestContext.Current.CancellationToken);
                if (i % 2 == 1)
                {
                    await pipe.WriteAsync(new byte[] { 3, 0, 0, 0, (byte)'{', (byte)'x', (byte)'}' }, TestContext.Current.CancellationToken);
                }
            }

            await ConnectValidAsync(pipeName, token);
        }
        finally
        {
            await stop.CancelAsync();
            await host;
        }
    }

    [Fact]
    public async Task Oversize_handshake_frame_is_refused_and_the_host_keeps_serving()
    {
        string pipeName = SessionTokens.GeneratePipeName(Environment.ProcessId);
        string token = SessionTokens.GenerateToken();
        using var stop = new CancellationTokenSource();
        Task host = StartHost(pipeName, token, stop.Token);
        try
        {
            using (var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly))
            {
                await pipe.ConnectAsync(TestContext.Current.CancellationToken);

                // Header announcing 1 MiB, far above the handshake limit, while the host max is 16 MiB.
                await pipe.WriteAsync(new byte[] { 0, 0, 16, 0 }, TestContext.Current.CancellationToken);
                byte[] buffer = new byte[16];
                int read = await pipe.ReadAsync(buffer, TestContext.Current.CancellationToken).AsTask().WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);
                read.Should().Be(0, "the host closes the pipe without waiting for the announced bytes");
            }

            await ConnectValidAsync(pipeName, token);
        }
        finally
        {
            await stop.CancelAsync();
            await host;
        }
    }

    [Fact]
    public void Publish_replaces_an_existing_session_file_and_leaves_no_temporary_file()
    {
        string dir = Path.Combine(Path.GetTempPath(), "bimproxy-sessions-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new SessionStore(dir);
            store.Publish(Session("aaaa-1", "pipe-one"));
            string path = store.Publish(Session("aaaa-1", "pipe-two"));

            File.ReadAllText(path).Should().Contain("pipe-two");
            Directory.GetFiles(dir, "*.tmp").Should().BeEmpty();
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void ListLive_removes_stale_temporary_files_and_keeps_recent_ones()
    {
        string dir = Path.Combine(Path.GetTempPath(), "bimproxy-sessions-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new SessionStore(dir);
            store.Publish(Session("bbbb-1", "pipe"));
            string stale = Path.Combine(dir, "old.json.tmp");
            string recent = Path.Combine(dir, "new.json.tmp");
            File.WriteAllText(stale, "x");
            File.WriteAllText(recent, "x");
            File.SetLastWriteTimeUtc(stale, DateTime.UtcNow.AddMinutes(-10));

            store.ListLive();

            File.Exists(stale).Should().BeFalse();
            File.Exists(recent).Should().BeTrue();
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private static SessionInfo Session(string instanceId, string pipeName) =>
        new(SessionInfo.CurrentSchemaVersion, instanceId, pipeName, "token", Environment.ProcessId, DateTime.UtcNow, "test", "0", IpcProtocol.Version);

    private static Task StartHost(string pipeName, string token, CancellationToken cancellationToken)
    {
        var host = new PipeHost(
            new PipeHostOptions
            {
                PipeName = pipeName,
                Token = token,
                Hello = new HelloResult(IpcProtocol.Version, "test", "0", "0", "instance"),
                MaxConnections = 1,
                HandshakeTimeout = TimeSpan.FromSeconds(2),
            },
            new NoopHandler(),
            NullLogger.Instance);
        return host.RunAsync(cancellationToken);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_host_that_accepts_but_never_completes_the_handshake_is_a_transport_error(bool closeAfterAccept)
    {
        // A busy or closing Revit accepts the pipe and then stays silent or drops it: the caller (instance listing,
        // reconnection) must see a TransportException, never a bare OperationCanceledException or IOException.
        string pipeName = SessionTokens.GeneratePipeName(Environment.ProcessId);
        using NamedPipeServerStream server = PlatformPipes.CreateServer(pipeName, 1, CurrentUserAcl.ForPipe(), firstInstance: true);
        Task accept = Task.Run(
            async () =>
            {
                await server.WaitForConnectionAsync(TestContext.Current.CancellationToken);
                if (closeAfterAccept)
                {
                    server.Disconnect();
                }
            },
            TestContext.Current.CancellationToken);

        SessionInfo info = new(SessionInfo.CurrentSchemaVersion, "instance", pipeName, SessionTokens.GenerateToken(), Environment.ProcessId, DateTime.UtcNow, "test", "0", IpcProtocol.Version);
        Func<Task> act = () => PipeClient.ConnectAsync(info, "test", "0", 1024 * 1024, TimeSpan.FromMilliseconds(500), NullLogger.Instance, TestContext.Current.CancellationToken);

        await act.Should().ThrowExactlyAsync<TransportException>();
        await accept;
    }

    private static async Task ConnectValidAsync(string pipeName, string token)
    {
        SessionInfo info = new(SessionInfo.CurrentSchemaVersion, "instance", pipeName, token, Environment.ProcessId, DateTime.UtcNow, "test", "0", IpcProtocol.Version);
        using ClientSession session = await PipeClient.ConnectAsync(info, "test", "0", 1024 * 1024, TimeSpan.FromSeconds(5), NullLogger.Instance, TestContext.Current.CancellationToken);
        session.Hello.HostKind.Should().Be("test");
    }

    private sealed class NoopHandler : IJsonRpcRequestHandler
    {
        public Task<JsonElement> HandleAsync(string method, JsonElement? parameters, CancellationToken cancellationToken) =>
            Task.FromResult(default(JsonElement));
    }
}
