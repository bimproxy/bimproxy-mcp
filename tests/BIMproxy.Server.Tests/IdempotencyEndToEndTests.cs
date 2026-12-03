// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools.Elements;
using BIMproxy.Core.Privacy;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace BIMproxy.Server.Tests;

/// <summary>
/// End-to-end server idempotency tests against FakeRevitHost.
/// </summary>
public sealed class IdempotencyEndToEndTests : IAsyncLifetime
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
    public async Task Write_with_same_key_replays_without_calling_revit_twice_and_conflict_is_rejected()
    {
        var egress = new EgressFilter(PrivacyLevel.Protected, new AliasTable());
        await using var revit = new FakeRevitHost(_sessions, call =>
        {
            if (call.Tool == DeleteElementsTool.Name)
            {
                var response = new ToolResponse<WriteResult<DeleteElementsResult>>(
                    new WriteResult<DeleteElementsResult>(
                        new DeleteElementsResult([101L], 1),
                        DryRun: false,
                        Summary: "Delete 1 element(s).",
                        Created: [],
                        Modified: [],
                        Deleted: [new DeletedElement(101L)],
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

            return FakeRevitHost.CannedResult();
        });

        await using McpClient client = await StartServerAsync();

        // 1. First write call executes against FakeRevitHost.
        CallToolResult first = await client.CallToolAsync(
            DeleteElementsTool.Name,
            new Dictionary<string, object?> { ["ids"] = new[] { 101L }, ["idempotencyKey"] = "e2e-key-1" },
            cancellationToken: TestContext.Current.CancellationToken);
        first.IsError.Should().NotBe(true);
        revit.Calls.Should().ContainSingle();

        // 2. Second write call with same key & args replays without hitting Revit again.
        CallToolResult second = await client.CallToolAsync(
            DeleteElementsTool.Name,
            new Dictionary<string, object?> { ["ids"] = new[] { 101L }, ["idempotencyKey"] = "e2e-key-1" },
            cancellationToken: TestContext.Current.CancellationToken);
        second.IsError.Should().NotBe(true);
        second.Content.OfType<TextContentBlock>().Single().Text.Should().Contain("\"replayed\":true");
        revit.Calls.Should().ContainSingle();

        // 3. Same key with different args returns idempotency_conflict without hitting Revit.
        CallToolResult conflict = await client.CallToolAsync(
            DeleteElementsTool.Name,
            new Dictionary<string, object?> { ["ids"] = new[] { 202L }, ["idempotencyKey"] = "e2e-key-1" },
            cancellationToken: TestContext.Current.CancellationToken);
        conflict.IsError.Should().BeTrue();
        conflict.Content.OfType<TextContentBlock>().Single().Text.Should().Contain(ErrorCodes.IdempotencyConflict);
        revit.Calls.Should().ContainSingle();

        // 4. Read tool is never deduplicated.
        _ = await client.CallToolAsync("list_levels", new Dictionary<string, object?>(), cancellationToken: TestContext.Current.CancellationToken);
        _ = await client.CallToolAsync("list_levels", new Dictionary<string, object?>(), cancellationToken: TestContext.Current.CancellationToken);
        revit.Calls.Count(c => c.Tool == "list_levels").Should().Be(2);
    }

    private Task<McpClient> StartServerAsync()
    {
        string serverDll = Path.Combine(AppContext.BaseDirectory, "BIMproxy.Server.dll");
        var transport = new StdioClientTransport(new StdioClientTransportOptions
        {
            Name = "bimproxy-idem-test",
            Command = "dotnet",
            Arguments = [serverDll],
            EnvironmentVariables = new Dictionary<string, string?>
            {
                ["BIMPROXY_SESSIONS_DIR"] = _sessions,
                ["BIMPROXY_LOG_DIR"] = _logs,
            },
        });
        return McpClient.CreateAsync(transport, cancellationToken: TestContext.Current.CancellationToken);
    }
}
