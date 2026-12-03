// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Tools.Meta;
using BIMproxy.Transport.Discovery;
using BIMproxy.Transport.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace BIMproxy.Revit.IntegrationTests;

/// <summary>
/// End-to-end Revit 2027 integration tests for circuit breaker:
/// trips on repeated identical calls, reports the event to the BIMproxy window, keeps <c>describe_capabilities</c>
/// allowed while open, renders the window alert card without error, and re-arms in one click via IPC.
/// </summary>
public sealed class CircuitBreakerInRevitTests
{
    private const string CircuitBreakerMethod = IpcProtocol.DevMethodPrefix + "circuitBreaker";
    private const string CapturePanelMethod = IpcProtocol.DevMethodPrefix + "capturePanel";
    private const int MaxMessageBytes = 16 * 1024 * 1024;

    [Fact]
    public async Task Repeated_identical_calls_trip_circuit_breaker_update_window_and_rearm_restores_calls()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();

        string captureDir = Path.Combine(Path.GetTempPath(), "bimproxy-cb-capture-" + Guid.NewGuid().ToString("N"));
        try
        {
            var args = new Dictionary<string, object?> { ["limit"] = 5 };
            for (int i = 0; i < 4; i++)
            {
                CallToolResult ok = await client.CallToolRoutedAsync("list_levels", args, cancellationToken: TestContext.Current.CancellationToken);
                ok.IsError.Should().NotBe(true);
            }

            // 5th identical call within 60 s must trip the circuit breaker.
            CallToolResult tripped = await client.CallToolRoutedAsync("list_levels", args, cancellationToken: TestContext.Current.CancellationToken);
            tripped.IsError.Should().BeTrue();
            string trippedText = tripped.Content.OfType<TextContentBlock>().Single().Text;
            using (JsonDocument doc = JsonDocument.Parse(trippedText))
            {
                JsonElement error = doc.RootElement.GetProperty("error");
                error.GetProperty("code").GetString().Should().Be(ErrorCodes.CircuitOpen);
                error.GetProperty("message").GetString().Should().Contain("5 identical calls to list_levels in 60 s").And.Contain("stop and ask the user for help");
            }

            // describe_capabilities must stay allowed while the circuit is open.
            CallToolResult caps = await client.CallToolRoutedAsync(
                DescribeCapabilitiesTool.Name,
                new Dictionary<string, object?>(),
                cancellationToken: TestContext.Current.CancellationToken);
            caps.IsError.Should().NotBe(true);

            // The BIMproxy window in Revit must mirror the open state.
            JsonElement status = await dev.Connection.SendRequestAsync(
                CircuitBreakerMethod,
                ParseJson("{\"action\":\"status\"}"),
                TestContext.Current.CancellationToken);
            status.GetProperty("isOpen").GetBoolean().Should().BeTrue();
            status.GetProperty("tool").GetString().Should().Be("list_levels");
            status.GetProperty("reason").GetString().Should().Be("repeated_identical_calls");
            status.GetProperty("observedCount").GetInt32().Should().Be(5);

            // Render the compact panel and expanded activity/settings pages while open to verify XAML bindings.
            string escapedDir = JsonEncodedText.Encode(captureDir).ToString();
            JsonElement captured = await dev.Connection.SendRequestAsync(
                CapturePanelMethod,
                ParseJson("{\"theme\":\"light\",\"view\":\"all\",\"outputDirectory\":\"" + escapedDir + "\"}"),
                TestContext.Current.CancellationToken);
            captured.GetProperty("images").GetArrayLength().Should().BeGreaterThan(0);

            // Trigger Re-arm (exact same PanelViewModel path as clicking the "Re-arm" button).
            JsonElement rearmed = await dev.Connection.SendRequestAsync(
                CircuitBreakerMethod,
                ParseJson("{\"action\":\"rearm\"}"),
                TestContext.Current.CancellationToken);
            rearmed.GetProperty("isOpen").GetBoolean().Should().BeFalse();
            rearmed.GetProperty("rearmed").GetBoolean().Should().BeTrue();

            // Calls succeed again immediately after Re-arm.
            CallToolResult afterRearm = await client.CallToolRoutedAsync("list_levels", args, cancellationToken: TestContext.Current.CancellationToken);
            afterRearm.IsError.Should().NotBe(true);
        }
        finally
        {
            _ = await dev.Connection.SendRequestAsync(
                CircuitBreakerMethod,
                ParseJson("{\"action\":\"rearm\"}"),
                TestContext.Current.CancellationToken);
            if (Directory.Exists(captureDir))
            {
                Directory.Delete(captureDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task Consecutive_write_failures_with_unique_idempotency_keys_trip_circuit_and_rearm()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();

        try
        {
            // Trigger 10 consecutive invalid_arguments failures on set_parameters using unique idempotency keys
            // (so idempotency replay never masks a call, and nothing in the model is modified).
            for (int i = 0; i < 10; i++)
            {
                CallToolResult failed = await client.CallToolRoutedAsync(
                    "set_parameters",
                    new Dictionary<string, object?>
                    {
                        ["changes"] = Array.Empty<object>(),
                        ["idempotencyKey"] = "test-fail-" + i + "-" + Guid.NewGuid().ToString("N"),
                    },
                    cancellationToken: TestContext.Current.CancellationToken);
                failed.IsError.Should().BeTrue();
                string text = failed.Content.OfType<TextContentBlock>().Single().Text;
                text.Should().Contain(ErrorCodes.InvalidArguments);
            }

            // 11th call must be refused with circuit_open.
            CallToolResult blocked = await client.CallToolRoutedAsync(
                "list_levels",
                new Dictionary<string, object?>(),
                cancellationToken: TestContext.Current.CancellationToken);
            blocked.IsError.Should().BeTrue();
            using (JsonDocument doc = JsonDocument.Parse(blocked.Content.OfType<TextContentBlock>().Single().Text))
            {
                JsonElement error = doc.RootElement.GetProperty("error");
                error.GetProperty("code").GetString().Should().Be(ErrorCodes.CircuitOpen);
                error.GetProperty("message").GetString().Should().Contain("10 consecutive failures on set_parameters");
            }

            // Re-arm restores normal operation immediately.
            JsonElement rearmed = await dev.Connection.SendRequestAsync(
                CircuitBreakerMethod,
                ParseJson("{\"action\":\"rearm\"}"),
                TestContext.Current.CancellationToken);
            rearmed.GetProperty("isOpen").GetBoolean().Should().BeFalse();

            CallToolResult recovered = await client.CallToolRoutedAsync(
                "list_levels",
                new Dictionary<string, object?>(),
                cancellationToken: TestContext.Current.CancellationToken);
            recovered.IsError.Should().NotBe(true);
        }
        finally
        {
            _ = await dev.Connection.SendRequestAsync(
                CircuitBreakerMethod,
                ParseJson("{\"action\":\"rearm\"}"),
                TestContext.Current.CancellationToken);
        }
    }

    private static JsonElement ParseJson(string json)
    {
        using JsonDocument doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    private static async Task<ClientSession> ConnectDevAsync()
    {
        IReadOnlyList<SessionInfo> sessions = new SessionStore().ListLive();
        sessions.Should().NotBeEmpty("Revit 2027 must be running with the deployed Debug add-in");
        return await PipeClient.ConnectAsync(
            sessions[0],
            "BIMproxy.IntegrationTests",
            "0",
            MaxMessageBytes,
            TimeSpan.FromSeconds(10),
            NullLogger.Instance,
            TestContext.Current.CancellationToken);
    }

    private static Task<McpClient> StartServerAsync()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("BIMPROXY_INTEGRATION") == "1", "Integration tests run with scripts/test.ps1 -Integration, against Revit 2027.");
        var transport = new StdioClientTransport(new StdioClientTransportOptions
        {
            Name = "bimproxy-integration",
            Command = "dotnet",
            Arguments = [Path.Combine(AppContext.BaseDirectory, "BIMproxy.Server.dll")],
        });
        return McpClient.CreateAsync(transport, cancellationToken: TestContext.Current.CancellationToken);
    }
}
