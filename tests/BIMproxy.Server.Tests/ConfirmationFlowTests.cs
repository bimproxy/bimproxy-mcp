// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools.Elements;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Privacy;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace BIMproxy.Server.Tests;

/// <summary>
/// Full MCP client / BIMproxy.Server / FakeRevitHost tests for the confirmation round-trip
/// with and without client elicitation capability.
/// </summary>
public sealed class ConfirmationFlowTests : IAsyncLifetime
{
    private readonly string _sessions = FakeRevitHost.NewSessionsDirectory();
    private readonly string _logs = FakeRevitHost.NewSessionsDirectory();

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public ValueTask DisposeAsync()
    {
        if (Directory.Exists(_sessions))
        {
            Directory.Delete(_sessions, recursive: true);
        }

        if (Directory.Exists(_logs))
        {
            Directory.Delete(_logs, recursive: true);
        }

        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task Client_with_elicitation_accepts_and_server_replays_with_confirm_true_and_same_idempotency_key()
    {
        await using var revit = new FakeRevitHost(_sessions, DeleteResponder);
        string? observedPrompt = null;
        await using McpClient client = await StartServerAsync((request, _) =>
        {
            observedPrompt = request?.Message;
            return ValueTask.FromResult(new ElicitResult
            {
                Action = "accept",
                Content = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
                {
                    ["approve"] = JsonDocument.Parse("true").RootElement.Clone(),
                },
            });
        });

        CallToolResult result = await client.CallToolAsync(
            DeleteElementsTool.Name,
            new Dictionary<string, object?>
            {
                ["ids"] = new[] { 311L },
                ["idempotencyKey"] = "idem-confirm-1",
            },
            cancellationToken: TestContext.Current.CancellationToken);

        result.IsError.Should().NotBe(true);
        observedPrompt.Should().NotBeNull();
        // The server process shows the prompt in the language of Windows (French or English).
        if (string.Equals(System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName, "fr", StringComparison.OrdinalIgnoreCase))
        {
            observedPrompt.Should().Contain("1 suppression(s)").And.Contain("Pas annulable automatiquement");
        }
        else
        {
            observedPrompt.Should().Contain("Delete 1 element(s)").And.Contain("Not automatically reversible");
        }

        ToolCallParams[] calls = revit.Calls.ToArray();
        calls.Should().HaveCount(2);
        calls[0].Arguments.TryGetProperty("confirm", out _).Should().BeFalse();
        calls[0].Arguments.GetProperty("idempotencyKey").GetString().Should().Be("idem-confirm-1");
        calls[1].Arguments.GetProperty("confirm").GetBoolean().Should().BeTrue();
        calls[1].Arguments.GetProperty("idempotencyKey").GetString().Should().Be("idem-confirm-1");
    }

    [Theory]
    [InlineData("decline")]
    [InlineData("cancel")]
    public async Task Client_with_elicitation_decline_or_cancel_returns_confirmation_declined_without_replaying(string action)
    {
        await using var revit = new FakeRevitHost(_sessions, DeleteResponder);
        await using McpClient client = await StartServerAsync((_, _) =>
            ValueTask.FromResult(new ElicitResult { Action = action }));

        CallToolResult result = await client.CallToolAsync(
            DeleteElementsTool.Name,
            new Dictionary<string, object?> { ["ids"] = new[] { 311L } },
            cancellationToken: TestContext.Current.CancellationToken);

        result.IsError.Should().BeTrue();
        using JsonDocument doc = JsonDocument.Parse(result.Content.OfType<TextContentBlock>().Single().Text);
        doc.RootElement.GetProperty("error").GetProperty("code").GetString().Should().Be(ErrorCodes.ConfirmationDeclined);
        revit.Calls.Should().ContainSingle();
    }

    [Fact]
    public async Task Client_without_elicitation_receives_confirmation_required_with_retry_hint()
    {
        await using var revit = new FakeRevitHost(_sessions, DeleteResponder);
        await using McpClient client = await StartServerAsync(elicitHandler: null);

        CallToolResult result = await client.CallToolAsync(
            DeleteElementsTool.Name,
            new Dictionary<string, object?> { ["ids"] = new[] { 311L } },
            cancellationToken: TestContext.Current.CancellationToken);

        result.IsError.Should().BeTrue();
        using JsonDocument doc = JsonDocument.Parse(result.Content.OfType<TextContentBlock>().Single().Text);
        JsonElement error = doc.RootElement.GetProperty("error");
        error.GetProperty("code").GetString().Should().Be(ErrorCodes.ConfirmationRequired);
        error.GetProperty("hint").GetString().Should().Contain("confirm: true");
        error.GetProperty("details").GetProperty("reversible").GetString().Should().Be("false");
        revit.Calls.Should().ContainSingle();
    }

    private static ToolCallResult DeleteResponder(ToolCallParams call)
    {
        var egress = new EgressFilter(PrivacyLevel.Protected, new AliasTable());
        bool confirmed = call.Arguments.TryGetProperty("confirm", out JsonElement c) && c.ValueKind == JsonValueKind.True;
        if (!confirmed)
        {
            var ex = new BimproxyException(
                ErrorCodes.ConfirmationRequired,
                "Deleting a level always requires user confirmation.",
                "Ask the user to confirm this change in the conversation, then retry with confirm: true and the same idempotencyKey.",
                ErrorDetails.Technical(
                    ("summary", "Delete 1 element(s)."),
                    ("createCount", "0"),
                    ("modifyCount", "0"),
                    ("deleteCount", "1"),
                    ("reversible", "false"),
                    ("undoInRevit", "true"),
                    ("effectiveRisk", "destructive")));
            return egress.Failure(ex, call.CallId);
        }

        var response = new ToolResponse<WriteResult<DeleteElementsResult>>(
            new WriteResult<DeleteElementsResult>(
                new DeleteElementsResult([311L], 1),
                DryRun: false,
                Summary: "Delete 1 element(s).",
                Created: [],
                Modified: [],
                Deleted: [new DeletedElement(311L)],
                Changes: [],
                TotalChanges: 0,
                Undo: UndoAvailability.Unavailable("deletions are restored with Ctrl+Z in Revit")),
            new DocumentRef("fakedoc", new ModelText("Fake.rvt", false, DataClass.FilePath, Aliases.File), true),
            "fakedoc.epoch.1",
            null,
            DeleteElementsTool.Descriptor.UntrustedFields,
            []);
        return egress.Success(response, ContractsJsonContext.Default.ToolResponseWriteResultDeleteElementsResult);
    }

    private Task<McpClient> StartServerAsync(Func<ElicitRequestParams?, System.Threading.CancellationToken, ValueTask<ElicitResult>>? elicitHandler)
    {
        string serverDll = Path.Combine(AppContext.BaseDirectory, "BIMproxy.Server.dll");
        var transport = new StdioClientTransport(new StdioClientTransportOptions
        {
            Name = "bimproxy-confirm-test",
            Command = "dotnet",
            Arguments = [serverDll],
            EnvironmentVariables = new Dictionary<string, string?>
            {
                ["BIMPROXY_SESSIONS_DIR"] = _sessions,
                ["BIMPROXY_LOG_DIR"] = _logs,
            },
        });

        McpClientOptions? options = elicitHandler is null
            ? null
            : new McpClientOptions
            {
                Handlers = new McpClientHandlers
                {
                    ElicitationHandler = elicitHandler,
                },
            };

        return McpClient.CreateAsync(transport, options, cancellationToken: TestContext.Current.CancellationToken);
    }
}
