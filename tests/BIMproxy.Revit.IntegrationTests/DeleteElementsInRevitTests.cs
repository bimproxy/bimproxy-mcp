// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Transport.Discovery;
using BIMproxy.Transport.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace BIMproxy.Revit.IntegrationTests;

/// <summary>
/// End-to-end Revit 2027 integration tests for <c>delete_elements</c> and confirmation thresholds.
/// </summary>
public sealed class DeleteElementsInRevitTests
{
    private const int MaxMessageBytes = 16 * 1024 * 1024;
    private const string MutateLevelMethod = IpcProtocol.DevMethodPrefix + "mutateLevel";

    [Fact]
    public async Task Delete_level_requires_confirmation_and_dry_run_skips_confirmation()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession devSession = await ConnectDevAsync();

        await SaveWorkingCopyAsync(devSession);
        long tempLevelId = 0;
        bool levelStillExists = false;
        try
        {
            // Create a temporary level so we never touch fixture levels.
            JsonElement created = await devSession.Connection.SendRequestAsync(
                MutateLevelMethod,
                ParseJson("{\"action\":\"create\",\"name\":\"BIMproxy Delete Test Level\",\"elevationMetres\":42.0}"),
                TestContext.Current.CancellationToken);
            tempLevelId = created.GetProperty("id").GetInt64();
            levelStillExists = true;

            // 1. Dry run on a level does NOT ask for confirmation and leaves the level intact.
            CallToolResult dryRun = await client.CallToolRoutedAsync(
                "delete_elements",
                new Dictionary<string, object?> { ["ids"] = new[] { tempLevelId }, ["dryRun"] = true },
                cancellationToken: TestContext.Current.CancellationToken);
            dryRun.IsError.Should().NotBe(true);
            using (JsonDocument doc = JsonDocument.Parse(dryRun.Content.OfType<TextContentBlock>().Single().Text))
            {
                doc.RootElement.GetProperty("data").GetProperty("dryRun").GetBoolean().Should().BeTrue();
                doc.RootElement.GetProperty("data").GetProperty("deleted").EnumerateArray()
                    .Select(e => e.GetProperty("id").GetInt64())
                    .Should().Contain(tempLevelId);
            }

            // 2. Real call without confirm: true returns confirmation_required with reversible = false.
            CallToolResult unconfirmed = await client.CallToolRoutedAsync(
                "delete_elements",
                new Dictionary<string, object?> { ["ids"] = new[] { tempLevelId } },
                cancellationToken: TestContext.Current.CancellationToken);
            unconfirmed.IsError.Should().BeTrue();
            using (JsonDocument doc = JsonDocument.Parse(unconfirmed.Content.OfType<TextContentBlock>().Single().Text))
            {
                JsonElement error = doc.RootElement.GetProperty("error");
                error.GetProperty("code").GetString().Should().Be("confirmation_required");
                error.GetProperty("details").GetProperty("reversible").GetString().Should().Be("false");
            }

            // 3. Real call with confirm: true succeeds and reports undo.available = false.
            CallToolResult confirmed = await client.CallToolRoutedAsync(
                "delete_elements",
                new Dictionary<string, object?> { ["ids"] = new[] { tempLevelId }, ["confirm"] = true },
                cancellationToken: TestContext.Current.CancellationToken);
            confirmed.IsError.Should().NotBe(true);
            levelStillExists = false;
            using (JsonDocument doc = JsonDocument.Parse(confirmed.Content.OfType<TextContentBlock>().Single().Text))
            {
                JsonElement data = doc.RootElement.GetProperty("data");
                data.GetProperty("deleted").EnumerateArray().Select(e => e.GetProperty("id").GetInt64()).Should().Contain(tempLevelId);
                data.GetProperty("undo").GetProperty("available").GetBoolean().Should().BeFalse();
                data.GetProperty("undo").GetProperty("reason").GetString().Should().Be("deletions are restored with Ctrl+Z in Revit");
            }
        }
        finally
        {
            if (levelStillExists && tempLevelId > 0)
            {
                await devSession.Connection.SendRequestAsync(
                    MutateLevelMethod,
                    ParseJson("{\"action\":\"delete\",\"id\":" + tempLevelId + "}"),
                    TestContext.Current.CancellationToken);
            }

            await SaveWorkingCopyAsync(devSession);
        }
    }

    private static async Task SaveWorkingCopyAsync(ClientSession session) =>
        await session.Connection.SendRequestAsync(MutateLevelMethod, ParseJson("{\"action\":\"save\"}"), TestContext.Current.CancellationToken);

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

    private static JsonElement ParseJson(string json)
    {
        using JsonDocument doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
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
