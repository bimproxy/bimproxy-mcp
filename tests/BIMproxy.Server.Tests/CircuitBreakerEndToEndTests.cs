// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Tools.Meta;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Execution;
using BIMproxy.Core.Privacy;
using BIMproxy.Core.Settings;
using BIMproxy.Server.Tools;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace BIMproxy.Server.Tests;

/// <summary>
/// Full MCP client → BIMproxy.Server → FakeRevitHost end-to-end tests for circuit breaker:
/// identical call loop, consecutive failures, rate limit from settings, <c>describe_capabilities</c> exemption,
/// trip notification to host, and host-initiated one-click re-arm over the real IPC pipe.
/// </summary>
public sealed class CircuitBreakerEndToEndTests : IAsyncLifetime
{
    private readonly string _sessions = FakeRevitHost.NewSessionsDirectory();
    private readonly string _logs = FakeRevitHost.NewSessionsDirectory();
    private readonly string _settingsDir = FakeRevitHost.NewSessionsDirectory();

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public ValueTask DisposeAsync()
    {
        foreach (string dir in new[] { _sessions, _logs, _settingsDir })
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }

        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task Five_identical_calls_trip_circuit_open_keep_describe_capabilities_allowed_notify_host_and_rearm_over_ipc()
    {
        var hostSawTrip = new TaskCompletionSource<CircuitBreakerStateNotification>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var revit = new FakeRevitHost(
            _sessions,
            onCircuitState: n =>
            {
                if (n.IsOpen)
                {
                    _ = hostSawTrip.TrySetResult(n);
                }
            });
        await using McpClient client = await StartServerAsync();

        var args = new Dictionary<string, object?> { ["limit"] = 5 };
        for (int i = 0; i < 4; i++)
        {
            CallToolResult ok = await client.CallToolAsync("list_levels", args, cancellationToken: TestContext.Current.CancellationToken);
            ok.IsError.Should().NotBe(true);
        }

        revit.Calls.Should().HaveCount(4);

        // 5th identical call trips the breaker before hitting Revit.
        CallToolResult tripped = await client.CallToolAsync("list_levels", args, cancellationToken: TestContext.Current.CancellationToken);
        tripped.IsError.Should().BeTrue();
        using (JsonDocument doc = Parse(tripped))
        {
            JsonElement error = doc.RootElement.GetProperty("error");
            error.GetProperty("code").GetString().Should().Be(ErrorCodes.CircuitOpen);
            error.GetProperty("message").GetString().Should().Contain("5 identical calls to list_levels in 60 s").And.Contain("stop and ask the user for help");
            error.GetProperty("hint").GetString().Should().Contain("Re-arm").And.Contain(DescribeCapabilitiesTool.Name);
        }

        revit.Calls.Should().HaveCount(4, "5th call must be stopped in the server before reaching Revit");

        // Host received the trip notification for the BIMproxy window.
        CircuitBreakerStateNotification notification = await hostSawTrip.Task.WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);
        notification.IsOpen.Should().BeTrue();
        notification.Tool.Should().Be("list_levels");
        notification.Reason.Should().Be(CircuitBreakerTrip.RepeatedIdenticalCallsCode);
        notification.ObservedCount.Should().Be(5);

        // describe_capabilities stays allowed while circuit is open.
        CallToolResult caps = await client.CallToolAsync(DescribeCapabilitiesTool.Name, new Dictionary<string, object?>(), cancellationToken: TestContext.Current.CancellationToken);
        caps.IsError.Should().NotBe(true);

        // Other tools remain refused while open.
        CallToolResult otherRefused = await client.CallToolAsync("list_grids", new Dictionary<string, object?>(), cancellationToken: TestContext.Current.CancellationToken);
        otherRefused.IsError.Should().BeTrue();
        Parse(otherRefused).RootElement.GetProperty("error").GetProperty("code").GetString().Should().Be(ErrorCodes.CircuitOpen);

        // Host sends one-click Re-arm over the bidirectional IPC pipe.
        int rearmedClients = await revit.SendCircuitRearmAsync(TestContext.Current.CancellationToken);
        rearmedClients.Should().Be(1);

        // Calls work again immediately.
        CallToolResult afterRearm = await client.CallToolAsync("list_levels", args, cancellationToken: TestContext.Current.CancellationToken);
        afterRearm.IsError.Should().NotBe(true);
        revit.Calls.Should().HaveCount(5);
    }

    [Fact]
    public async Task Consecutive_failures_on_one_tool_trip_circuit_open_with_spec_message_and_rearm_restores_access()
    {
        var egress = new EgressFilter(PrivacyLevel.Protected, new AliasTable());
        bool shouldFail = true;
        var hostSawTrip = new TaskCompletionSource<CircuitBreakerStateNotification>(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var revit = new FakeRevitHost(
            _sessions,
            responder: call => shouldFail
                ? egress.Failure(new BimproxyException(ErrorCodes.RevitFailure, "Simulated failure.", "Try again."), call.CallId)
                : FakeRevitHost.CannedResult(),
            onCircuitState: n =>
            {
                if (n.IsOpen)
                {
                    _ = hostSawTrip.TrySetResult(n);
                }
            });
        await using McpClient client = await StartServerAsync();

        for (int i = 0; i < 10; i++)
        {
            CallToolResult failed = await client.CallToolAsync(
                "list_levels",
                new Dictionary<string, object?> { ["limit"] = i + 1 },
                cancellationToken: TestContext.Current.CancellationToken);
            failed.IsError.Should().BeTrue();
            Parse(failed).RootElement.GetProperty("error").GetProperty("code").GetString().Should().Be(ErrorCodes.RevitFailure);
        }

        CircuitBreakerStateNotification notification = await hostSawTrip.Task.WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);
        notification.Reason.Should().Be(CircuitBreakerTrip.ConsecutiveFailuresCode);
        notification.Tool.Should().Be("list_levels");
        notification.ObservedCount.Should().Be(10);

        // 11th call is refused with circuit_open.
        shouldFail = false;
        CallToolResult blocked = await client.CallToolAsync(
            "list_levels",
            new Dictionary<string, object?> { ["limit"] = 99 },
            cancellationToken: TestContext.Current.CancellationToken);
        blocked.IsError.Should().BeTrue();
        using (JsonDocument doc = Parse(blocked))
        {
            JsonElement error = doc.RootElement.GetProperty("error");
            error.GetProperty("code").GetString().Should().Be(ErrorCodes.CircuitOpen);
            error.GetProperty("message").GetString().Should().Be("10 consecutive failures on list_levels: stop and ask the user for help.");
        }

        // Re-arm from host restores calls immediately.
        (await revit.SendCircuitRearmAsync(TestContext.Current.CancellationToken)).Should().Be(1);
        CallToolResult recovered = await client.CallToolAsync(
            "list_levels",
            new Dictionary<string, object?> { ["limit"] = 99 },
            cancellationToken: TestContext.Current.CancellationToken);
        recovered.IsError.Should().NotBe(true);
    }

    [Fact]
    public async Task Rate_limit_exceeded_trips_circuit_open_using_settings_file_thresholds()
    {
        string settingsPath = Path.Combine(_settingsDir, "settings.json");
        var customSettings = new BimproxySettings(
            PrivacyLevel.Protected,
            CircuitBreaker: new CircuitBreakerSettings(
                MaxIdenticalCallsInWindow: 20,
                MaxConsecutiveFailures: 20,
                MaxCallsPerMinute: 4,
                CooldownSeconds: 120));
        customSettings.TrySave(settingsPath).Should().BeTrue();

        await using var revit = new FakeRevitHost(_sessions);
        await using McpClient client = await StartServerAsync(settingsPath);

        for (int i = 0; i < 4; i++)
        {
            CallToolResult ok = await client.CallToolAsync(
                "list_levels",
                new Dictionary<string, object?> { ["limit"] = i + 1 },
                cancellationToken: TestContext.Current.CancellationToken);
            ok.IsError.Should().NotBe(true);
        }

        // 5th call exceeds maxCallsPerMinute = 4.
        CallToolResult tripped = await client.CallToolAsync(
            "list_levels",
            new Dictionary<string, object?> { ["limit"] = 5 },
            cancellationToken: TestContext.Current.CancellationToken);
        tripped.IsError.Should().BeTrue();
        using JsonDocument doc = Parse(tripped);
        JsonElement error = doc.RootElement.GetProperty("error");
        error.GetProperty("code").GetString().Should().Be(ErrorCodes.CircuitOpen);
        error.GetProperty("message").GetString().Should().Contain("More than 4 calls per minute (5 in 60 s)");
        error.GetProperty("details").GetProperty("reason").GetString().Should().Be(CircuitBreakerTrip.RateLimitExceededCode);
    }

    [Fact]
    public async Task Live_settings_reload_applies_updated_thresholds_without_restarting_server()
    {
        string settingsPath = Path.Combine(_settingsDir, "settings.json");
        new BimproxySettings(
            PrivacyLevel.Protected,
            CircuitBreaker: new CircuitBreakerSettings(
                MaxIdenticalCallsInWindow: 5,
                MaxConsecutiveFailures: 10,
                MaxCallsPerMinute: 120,
                CooldownSeconds: 120)).TrySave(settingsPath).Should().BeTrue();

        await using var revit = new FakeRevitHost(_sessions);
        await using McpClient client = await StartServerAsync(settingsPath);

        // Two identical calls succeed under initial threshold (5).
        var args = new Dictionary<string, object?> { ["limit"] = 3 };
        (await client.CallToolAsync("list_levels", args, cancellationToken: TestContext.Current.CancellationToken)).IsError.Should().NotBe(true);
        (await client.CallToolAsync("list_levels", args, cancellationToken: TestContext.Current.CancellationToken)).IsError.Should().NotBe(true);

        // Lower identical-calls threshold to 3 on disk (ensure mtime advances).
        var updated = new BimproxySettings(
            PrivacyLevel.Protected,
            CircuitBreaker: new CircuitBreakerSettings(
                MaxIdenticalCallsInWindow: 3,
                MaxConsecutiveFailures: 10,
                MaxCallsPerMinute: 120,
                CooldownSeconds: 120));
        updated.TrySave(settingsPath).Should().BeTrue();
        File.SetLastWriteTimeUtc(settingsPath, File.GetLastWriteTimeUtc(settingsPath).AddSeconds(2));

        // 3rd identical call now trips immediately without restarting the server.
        CallToolResult tripped = await client.CallToolAsync("list_levels", args, cancellationToken: TestContext.Current.CancellationToken);
        tripped.IsError.Should().BeTrue();
        Parse(tripped).RootElement.GetProperty("error").GetProperty("code").GetString().Should().Be(ErrorCodes.CircuitOpen);
    }

    private static JsonDocument Parse(CallToolResult result) =>
        JsonDocument.Parse(result.Content.OfType<TextContentBlock>().Single().Text);

    private Task<McpClient> StartServerAsync(string? settingsPath = null)
    {
        string effectiveSettings = settingsPath ?? Path.Combine(_settingsDir, "default-missing-settings.json");
        string serverDll = Path.Combine(AppContext.BaseDirectory, "BIMproxy.Server.dll");
        var transport = new StdioClientTransport(new StdioClientTransportOptions
        {
            Name = "bimproxy-cb-test",
            Command = "dotnet",
            Arguments = [serverDll],
            EnvironmentVariables = new Dictionary<string, string?>
            {
                ["BIMPROXY_SESSIONS_DIR"] = _sessions,
                ["BIMPROXY_LOG_DIR"] = _logs,
                [LiveCircuitBreakerSettings.SettingsPathVariable] = effectiveSettings,
            },
        });
        return McpClient.CreateAsync(transport, cancellationToken: TestContext.Current.CancellationToken);
    }
}
