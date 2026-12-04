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
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Meta;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Privacy;
using BIMproxy.Server.Tools;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace BIMproxy.Server.Tests;

public sealed class ExecuteBatchSchemaAndFlowTests : IAsyncLifetime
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
    public void Execute_batch_is_in_core_with_strict_described_input_schema()
    {
        var catalog = new McpToolCatalog();
        ToolDescriptor descriptor = catalog.Descriptors.Single(d => d.Name == ExecuteBatchTool.Name);
        Tool tool = catalog.Tools.Single(t => t.Name == ExecuteBatchTool.Name);

        descriptor.Toolset.Should().Be(Toolsets.Core);
        tool.Annotations!.ReadOnlyHint.Should().BeFalse();
        tool.Annotations.DestructiveHint.Should().BeTrue();
        tool.Annotations.OpenWorldHint.Should().BeFalse();

        JsonElement schema = tool.InputSchema;
        schema.GetProperty("type").GetString().Should().Be("object");
        schema.GetProperty("additionalProperties").GetBoolean().Should().BeFalse();
        schema.GetProperty("required").EnumerateArray().Select(e => e.GetString()).Should().Equal("operations");

        foreach (JsonProperty property in schema.GetProperty("properties").EnumerateObject())
        {
            property.Value.TryGetProperty("description", out _).Should().BeTrue(property.Name + " needs a description");
        }

        JsonElement opItem = schema.GetProperty("properties").GetProperty("operations").GetProperty("items");
        opItem.GetProperty("required").EnumerateArray().Select(e => e.GetString()).Should().BeEquivalentTo(["tool", "arguments"]);
        JsonElement opProps = opItem.GetProperty("properties");
        opProps.GetProperty("tool").GetProperty("description").GetString().Should().NotBeNullOrWhiteSpace();
        opProps.GetProperty("arguments").GetProperty("type").GetString().Should().Be("object");
        opProps.GetProperty("arguments").GetProperty("description").GetString().Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task Execute_batch_confirmation_elicitation_and_idempotency_replay_work_end_to_end()
    {
        await using var revit = new FakeRevitHost(_sessions, BatchResponder);
        string? prompt = null;
        await using McpClient client = await StartServerAsync((req, _) =>
        {
            prompt = req?.Message;
            return ValueTask.FromResult(new ElicitResult
            {
                Action = "accept",
                Content = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
                {
                    ["approve"] = JsonDocument.Parse("true").RootElement.Clone(),
                },
            });
        });

        var args = new Dictionary<string, object?>
        {
            ["operations"] = new object[]
            {
                new Dictionary<string, object?>
                {
                    ["tool"] = "create_level",
                    ["arguments"] = new Dictionary<string, object?> { ["name"] = "B L02", ["elevation"] = 6.4 },
                },
                new Dictionary<string, object?>
                {
                    ["tool"] = "delete_level",
                    ["arguments"] = new Dictionary<string, object?> { ["id"] = "$1.created[0].id" },
                },
            },
            ["idempotencyKey"] = "batch-idem-1",
        };

        // 1. First call triggers confirmation -> elicitation accepts -> replayed with confirm: true and same key.
        CallToolResult first = await client.CallToolAsync(ExecuteBatchTool.Name, args, cancellationToken: TestContext.Current.CancellationToken);
        first.IsError.Should().NotBe(true);
        // The server process shows the prompt in the language of Windows (French or English).
        prompt.Should().NotBeNull().And.Contain(IsFrenchWindows() ? "1 création(s), 0 modification(s), 1 suppression(s)" : "Execute batch of 2 operation(s)");
        revit.Calls.Should().HaveCount(2);
        revit.Calls.Last().Arguments.GetProperty("confirm").GetBoolean().Should().BeTrue();
        revit.Calls.Last().Arguments.GetProperty("idempotencyKey").GetString().Should().Be("batch-idem-1");

        // 2. Second call with the same idempotencyKey and same operations is replayed without hitting Revit again.
        CallToolResult second = await client.CallToolAsync(ExecuteBatchTool.Name, args, cancellationToken: TestContext.Current.CancellationToken);
        second.IsError.Should().NotBe(true);
        revit.Calls.Should().HaveCount(2, "second call with same key must replay from idempotency store");
        using (JsonDocument doc = JsonDocument.Parse(second.Content.OfType<TextContentBlock>().Single().Text))
        {
            doc.RootElement.GetProperty("data").GetProperty("replayed").GetBoolean().Should().BeTrue();
        }

        // 3. Same key with different operations returns idempotency_conflict.
        var differentArgs = new Dictionary<string, object?>
        {
            ["operations"] = new object[]
            {
                new Dictionary<string, object?>
                {
                    ["tool"] = "create_level",
                    ["arguments"] = new Dictionary<string, object?> { ["name"] = "B L03", ["elevation"] = 9.6 },
                },
            },
            ["idempotencyKey"] = "batch-idem-1",
        };
        CallToolResult conflict = await client.CallToolAsync(ExecuteBatchTool.Name, differentArgs, cancellationToken: TestContext.Current.CancellationToken);
        conflict.IsError.Should().BeTrue();
        using (JsonDocument doc = JsonDocument.Parse(conflict.Content.OfType<TextContentBlock>().Single().Text))
        {
            doc.RootElement.GetProperty("error").GetProperty("code").GetString().Should().Be(ErrorCodes.IdempotencyConflict);
        }

        revit.Calls.Should().HaveCount(2);
    }

    private static ToolCallResult BatchResponder(ToolCallParams call)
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
                    ("summary", "Execute batch of 2 operation(s) (create 1, modify 0, delete 1)."),
                    ("createCount", "1"),
                    ("modifyCount", "0"),
                    ("deleteCount", "1"),
                    ("reversible", "false"),
                    ("effectiveRisk", "destructive")));
            return egress.Failure(ex, call.CallId);
        }

        var response = new ToolResponse<WriteResult<ExecuteBatchResult>>(
            new WriteResult<ExecuteBatchResult>(
                new ExecuteBatchResult(
                    StepCount: 2,
                    Steps:
                    [
                        new ExecuteBatchStepResult(1, "create_level", "Create 1 level.", [new ElementRef(501, "uid-501")], [], [], 2),
                        new ExecuteBatchStepResult(2, "delete_level", "Delete 1 level.", [], [], [new DeletedElement(501)], 0),
                    ]),
                DryRun: false,
                Summary: "Execute batch of 2 operation(s) (create 1, modify 0, delete 1).",
                Created: [],
                Modified: [],
                Deleted: [],
                Changes: [],
                TotalChanges: 0,
                Undo: UndoAvailability.Unavailable(UndoUnavailableReasons.NoChanges),
                EffectiveRisk: "destructive"),
            new DocumentRef("fakedoc", new ModelText("Fake.rvt", false, DataClass.FilePath, Aliases.File), true),
            "fakedoc.epoch.2",
            UnitsInfo.MetresProject,
            ExecuteBatchTool.Descriptor.UntrustedFields,
            []);
        return egress.Success(response, ContractsJsonContext.Default.ToolResponseWriteResultExecuteBatchResult);
    }

    private Task<McpClient> StartServerAsync(Func<ElicitRequestParams?, System.Threading.CancellationToken, ValueTask<ElicitResult>>? elicitHandler)
    {
        string serverDll = Path.Combine(AppContext.BaseDirectory, "BIMproxy.Server.dll");
        var transport = new StdioClientTransport(new StdioClientTransportOptions
        {
            Name = "bimproxy-batch-test",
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

    private static bool IsFrenchWindows() =>
        string.Equals(System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName, "fr", StringComparison.OrdinalIgnoreCase);
}
