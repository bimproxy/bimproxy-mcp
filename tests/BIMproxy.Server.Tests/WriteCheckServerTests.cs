// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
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
/// The check a write computes in Revit (ADR 0031) reaches the AI unchanged through the server, and the idempotency
/// replay of the same call returns the same check without calling Revit again.
/// </summary>
public sealed class WriteCheckServerTests : IAsyncLifetime
{
    private const string ExpectedCheck =
        "{\"ok\":false,\"checked\":2,\"issues\":[{\"code\":\"wall_end_near_miss\",\"count\":1,\"fix\":\"Extend the wall end to the other wall.\","
        + "\"items\":[{\"ids\":[101,202],\"at\":[1.5,2,0],\"measure\":0.02}]}],\"skipped\":[{\"reason\":\"sampled\",\"checked\":500,\"of\":510}]}";

    private readonly string _sessions = FakeRevitHost.NewSessionsDirectory();
    private readonly string _logs = FakeRevitHost.NewSessionsDirectory();

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public ValueTask DisposeAsync()
    {
        foreach (string directory in new[] { _sessions, _logs })
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }

        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task The_check_of_a_write_reaches_the_ai_unchanged_and_the_replay_returns_it_again()
    {
        var check = new WriteCheck(
            Ok: false,
            Checked: 2,
            Issues: [new WriteCheckIssue(WriteCheckCodes.WallEndNearMiss, 1, "Extend the wall end to the other wall.", [new WriteCheckItem([101L, 202L], [1.5, 2.0, 0.0], 0.02)])],
            Skipped: [new WriteCheckSkipped(WriteCheckSkipReasons.Sampled, null, 500, 510)]);
        JsonSerializer.Serialize(check, ContractsJsonContext.Default.WriteCheck).Should().Be(ExpectedCheck, "the expected text is the serialized record");

        var egress = new EgressFilter(PrivacyLevel.Protected, new AliasTable());
        await using var revit = new FakeRevitHost(_sessions, call =>
        {
            if (call.Tool != DeleteElementsTool.Name)
            {
                return FakeRevitHost.CannedResult();
            }

            var response = new ToolResponse<WriteResult<DeleteElementsResult>>(
                new WriteResult<DeleteElementsResult>(
                    new DeleteElementsResult([303L], 1),
                    DryRun: false,
                    Summary: "Delete 1 element(s).",
                    Created: [],
                    Modified: [new ElementRef(101L, "u101")],
                    Deleted: [new DeletedElement(303L)],
                    Changes: [],
                    TotalChanges: 0,
                    Undo: UndoAvailability.Unavailable("contains_deletions"),
                    Check: check),
                new DocumentRef("fakedoc", new ModelText("Fake.rvt", false, DataClass.FilePath, Aliases.File), true),
                "fakedoc.epoch.1",
                null,
                DeleteElementsTool.Descriptor.UntrustedFields,
                []);
            return egress.Success(response, ContractsJsonContext.Default.ToolResponseWriteResultDeleteElementsResult);
        });

        await using McpClient client = await StartServerAsync();
        var arguments = new Dictionary<string, object?> { ["ids"] = new[] { 303L }, ["idempotencyKey"] = "write-check-key" };

        string first = await CallAsync(client, arguments);
        string replay = await CallAsync(client, arguments);

        revit.Calls.Should().ContainSingle("the second call is replayed by the server");
        CheckOf(first).Should().Be(ExpectedCheck);
        CheckOf(replay).Should().Be(ExpectedCheck);
        replay.Should().Contain("\"replayed\":true");
    }

    private static async Task<string> CallAsync(McpClient client, Dictionary<string, object?> arguments)
    {
        CallToolResult result = await client.CallToolAsync(DeleteElementsTool.Name, arguments, cancellationToken: TestContext.Current.CancellationToken);
        string text = result.Content.OfType<TextContentBlock>().Single().Text;
        result.IsError.Should().NotBe(true, text);
        return text;
    }

    private static string CheckOf(string responseText)
    {
        using JsonDocument document = JsonDocument.Parse(responseText);
        return document.RootElement.GetProperty("data").GetProperty("check").GetRawText();
    }

    private Task<McpClient> StartServerAsync()
    {
        var transport = new StdioClientTransport(new StdioClientTransportOptions
        {
            Name = "bimproxy-write-check-test",
            Command = "dotnet",
            Arguments = [Path.Combine(System.AppContext.BaseDirectory, "BIMproxy.Server.dll")],
            EnvironmentVariables = new Dictionary<string, string?>
            {
                ["BIMPROXY_SESSIONS_DIR"] = _sessions,
                ["BIMPROXY_LOG_DIR"] = _logs,
            },
        });
        return McpClient.CreateAsync(transport, cancellationToken: TestContext.Current.CancellationToken);
    }
}
