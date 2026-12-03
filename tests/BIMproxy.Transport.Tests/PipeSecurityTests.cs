// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO.Pipes;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Transport.Hosting;
using BIMproxy.Transport.Rpc;
using BIMproxy.Transport.Security;
using Microsoft.Extensions.Logging.Abstractions;

namespace BIMproxy.Transport.Tests;

/// <summary>Threat model S1, S2 and D2: who may open the pipe, who may own it, how tokens are compared, how many requests may be in flight.</summary>
public sealed class PipeSecurityTests
{
    [Fact]
    public void The_pipe_acl_allows_the_current_user_only_and_denies_the_network()
    {
        PipeSecurity security = CurrentUserAcl.ForPipe();

        security.AreAccessRulesProtected.Should().BeTrue("nothing is inherited from a default pipe ACL");
        security.GetOwner(typeof(SecurityIdentifier)).Should().Be(CurrentUserAcl.CurrentOwner);

        List<PipeAccessRule> rules = security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier))
            .Cast<PipeAccessRule>()
            .ToList();
        PipeAccessRule[] allows = rules.Where(r => r.AccessControlType == AccessControlType.Allow).ToArray();
        PipeAccessRule[] denies = rules.Where(r => r.AccessControlType == AccessControlType.Deny).ToArray();

        allows.Should().ContainSingle("only one identity may open the pipe");
        allows[0].IdentityReference.Should().Be(CurrentUserAcl.CurrentUser);
        allows[0].PipeAccessRights.Should().Be(PipeAccessRights.FullControl);
        denies.Should().ContainSingle();
        denies[0].IdentityReference.Should().Be(new SecurityIdentifier(WellKnownSidType.NetworkSid, null));
    }

    [Fact]
    public void A_second_server_cannot_take_the_name_of_a_pipe_that_is_already_served()
    {
        string name = SessionTokens.GeneratePipeName(System.Environment.ProcessId);
        using NamedPipeServerStream first = PlatformPipes.CreateServer(name, 4, CurrentUserAcl.ForPipe(), firstInstance: true);

        System.Action squat = () => PlatformPipes.CreateServer(name, 4, CurrentUserAcl.ForPipe(), firstInstance: true).Dispose();

        Exception thrown = squat.Should().Throw<Exception>("FirstPipeInstance refuses a name that already exists").Which;
        (thrown is UnauthorizedAccessException or System.IO.IOException).Should().BeTrue("the name is taken: " + thrown.GetType().Name);
    }

    [Fact]
    public async Task A_client_refuses_a_pipe_owned_by_someone_else_before_sending_the_token()
    {
        string name = SessionTokens.GeneratePipeName(System.Environment.ProcessId);
        var foreignOwner = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var security = new PipeSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new PipeAccessRule(CurrentUserAcl.CurrentUser, PipeAccessRights.FullControl, AccessControlType.Allow));
        try
        {
            security.SetOwner(foreignOwner);
        }
        catch (System.Exception ex) when (ex is System.UnauthorizedAccessException or System.InvalidOperationException)
        {
            Assert.Skip("This account cannot give a pipe to another owner, so a foreign-owned pipe cannot be built here.");
        }

        NamedPipeServerStream? server = null;
        try
        {
            try
            {
                server = PlatformPipes.CreateServer(name, 1, security, firstInstance: true);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or System.IO.IOException)
            {
                Assert.Skip("The system refused to create a pipe owned by another account (needs the restore privilege).");
            }

            var session = new SessionInfo(SessionInfo.CurrentSchemaVersion, "instance", name, SessionTokens.GenerateToken(), System.Environment.ProcessId, System.DateTime.UtcNow, "test", "0", IpcProtocol.Version);
            Func<Task> connect = () => PipeClient.ConnectAsync(session, "tests", "0", 1024 * 1024, System.TimeSpan.FromSeconds(2), NullLogger.Instance, TestContext.Current.CancellationToken);

            await connect.Should().ThrowAsync<System.Exception>("the owner check must stop the client before it sends the token");
        }
        finally
        {
            server?.Dispose();
        }
    }

    [Theory]
    [InlineData("abc", "abc", true)]
    [InlineData("abc", "abd", false)]
    [InlineData("abc", "ab", false)]
    [InlineData("abc", "abcd", false)]
    [InlineData("abc", "", false)]
    [InlineData("abc", null, false)]
    [InlineData("", "", true)]
    public void Tokens_are_compared_for_equality_whatever_their_length_or_prefix(string expected, string? actual, bool equal)
    {
        SessionTokens.FixedTimeEquals(expected, actual).Should().Be(equal);
    }

    [Fact]
    public void A_generated_token_only_equals_itself()
    {
        string token = SessionTokens.GenerateToken();

        SessionTokens.FixedTimeEquals(token, token).Should().BeTrue();
        SessionTokens.FixedTimeEquals(token, SessionTokens.GenerateToken()).Should().BeFalse();
        SessionTokens.FixedTimeEquals(token, token + "x").Should().BeFalse();
        SessionTokens.FixedTimeEquals(token, token.Substring(0, token.Length - 1)).Should().BeFalse();
    }

    [Fact]
    public async Task The_thirty_third_request_in_flight_is_refused_and_the_first_thirty_two_still_finish()
    {
        JsonRpcConnection.MaxConcurrentIncomingRequests.Should().Be(32);

        string pipeName = SessionTokens.GeneratePipeName(System.Environment.ProcessId);
        string token = SessionTokens.GenerateToken();
        var handler = new BlockingHandler();
        using var stop = new CancellationTokenSource();
        var host = new PipeHost(
            new PipeHostOptions
            {
                PipeName = pipeName,
                Token = token,
                Hello = new HelloResult(IpcProtocol.Version, "test", "0", "0", "instance"),
                HandshakeTimeout = System.TimeSpan.FromSeconds(2),
            },
            handler,
            NullLogger.Instance);
        Task run = host.RunAsync(stop.Token);
        try
        {
            var info = new SessionInfo(SessionInfo.CurrentSchemaVersion, "instance", pipeName, token, System.Environment.ProcessId, System.DateTime.UtcNow, "test", "0", IpcProtocol.Version);
            using ClientSession session = await PipeClient.ConnectAsync(info, "tests", "0", 1024 * 1024, System.TimeSpan.FromSeconds(5), NullLogger.Instance, TestContext.Current.CancellationToken);

            JsonElement empty = JsonSerializer.SerializeToElement(new { });
            var pending = new List<Task<JsonElement>>();
            for (int i = 0; i < JsonRpcConnection.MaxConcurrentIncomingRequests; i++)
            {
                pending.Add(session.Connection.SendRequestAsync("block", empty, TestContext.Current.CancellationToken));
            }

            await handler.AllStarted.Task.WaitAsync(System.TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

            Func<Task> flood = () => session.Connection.SendRequestAsync("block", empty, TestContext.Current.CancellationToken);
            (await flood.Should().ThrowAsync<JsonRpcException>()).Which.Code.Should().Be(JsonRpcErrorCodes.InvalidRequest);

            handler.Release();
            JsonElement[] results = await Task.WhenAll(pending).WaitAsync(System.TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            results.Should().HaveCount(32);
        }
        finally
        {
            handler.Release();
            await stop.CancelAsync();
            await run;
        }
    }

    private sealed class BlockingHandler : IJsonRpcRequestHandler
    {
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _started;

        public TaskCompletionSource AllStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Release() => _release.TrySetResult();

        public async Task<JsonElement> HandleAsync(string method, JsonElement? parameters, CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref _started) == JsonRpcConnection.MaxConcurrentIncomingRequests)
            {
                AllStarted.TrySetResult();
            }

            await _release.Task.WaitAsync(cancellationToken);
            return JsonSerializer.SerializeToElement(new { done = true });
        }
    }
}
