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
/// End-to-end integration tests for Revit state guards in Revit 2027.
/// Generates a small test family from Revit's default family template inside <c>tests/models/.work/</c>,
/// opens it, verifies <c>list_levels</c> fails with <c>wrong_document_kind</c> while targeting the project
/// document still succeeds, and closes the family cleanly in <c>finally</c>.
/// </summary>
public sealed class RevitStatesInRevitTests
{
    private const int MaxMessageBytes = 16 * 1024 * 1024;
    private const string FamilyDocumentMethod = IpcProtocol.DevMethodPrefix + "familyDocument";

    [Fact]
    public async Task Family_document_is_refused_by_project_only_list_levels_with_wrong_document_kind()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession devSession = await ConnectDevAsync();

        // The project's own level count, read before the family opens: it must not depend on the fixture model (3 on Building, 5 on Levels, 1 on MEP).
        CallToolResult levelsBefore = await client.CallToolRoutedAsync("list_levels", new Dictionary<string, object?>(), cancellationToken: TestContext.Current.CancellationToken);
        levelsBefore.IsError.Should().NotBe(true);
        int projectLevelCount;
        using (JsonDocument before = JsonDocument.Parse(levelsBefore.Content.OfType<TextContentBlock>().Single().Text))
        {
            projectLevelCount = before.RootElement.GetProperty("data").GetProperty("totalCount").GetInt32();
        }

        projectLevelCount.Should().BeGreaterThan(0);

        string? familyPath = null;
        string? projectPath = null;
        try
        {
            JsonElement opened = await devSession.Connection.SendRequestAsync(
                FamilyDocumentMethod,
                ParseJson("{\"action\":\"open\"}"),
                TestContext.Current.CancellationToken);
            familyPath = opened.GetProperty("familyPath").GetString()!;
            projectPath = opened.GetProperty("projectPath").GetString()!;
            string projectDocumentId = opened.GetProperty("projectDocumentId").GetString()!;

            // Active document is now the opened family (.rfa): list_levels only accepts Project documents.
            CallToolResult refused = await client.CallToolRoutedAsync(
                "list_levels",
                new Dictionary<string, object?>(),
                cancellationToken: TestContext.Current.CancellationToken);

            refused.IsError.Should().BeTrue();
            string errorText = refused.Content.OfType<TextContentBlock>().Single().Text;
            using (JsonDocument json = JsonDocument.Parse(errorText))
            {
                JsonElement error = json.RootElement.GetProperty("error");
                error.GetProperty("code").GetString().Should().Be("wrong_document_kind");
                error.GetProperty("hint").GetString().Should().Contain("family").And.Contain("project");
            }

            // Explicitly targeting the open project document still succeeds while the family is active.
            CallToolResult projectResult = await client.CallToolRoutedAsync(
                "list_levels",
                new Dictionary<string, object?> { ["documentId"] = projectDocumentId },
                cancellationToken: TestContext.Current.CancellationToken);
            projectResult.IsError.Should().NotBe(true);
            using (JsonDocument json = JsonDocument.Parse(projectResult.Content.OfType<TextContentBlock>().Single().Text))
            {
                json.RootElement.GetProperty("data").GetProperty("totalCount").GetInt32().Should().Be(projectLevelCount);
            }
        }
        finally
        {
            if (familyPath is not null && projectPath is not null)
            {
                string closeJson = JsonSerializer.Serialize(new Dictionary<string, string>
                {
                    ["action"] = "close",
                    ["projectPath"] = projectPath,
                    ["familyPath"] = familyPath,
                });
                await devSession.Connection.SendRequestAsync(
                    FamilyDocumentMethod,
                    ParseJson(closeJson),
                    TestContext.Current.CancellationToken);
            }
        }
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
