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

[assembly: CollectionBehavior(CollectionBehavior.CollectionPerAssembly)]

namespace BIMproxy.Revit.IntegrationTests;

/// <summary>
/// End-to-end integration tests for <c>get_changes_since</c> against Revit 2027.
/// Uses the Debug-only <c>bimproxy/dev/mutateLevel</c> IPC method on the working copy in <c>tests/models/.work/</c>
/// and restores + saves the working copy in <c>finally</c> so other tests and <c>stop-revit.ps1</c> stay clean.
/// </summary>
public sealed class GetChangesSinceInRevitTests
{
    private const int MaxMessageBytes = 16 * 1024 * 1024;
    private const string MutateLevelMethod = IpcProtocol.DevMethodPrefix + "mutateLevel";

    [Fact]
    public async Task Reports_created_modified_and_deleted_levels_and_paginates_merged_changes()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession devSession = await ConnectDevAsync();

        var createdToCleanUp = new List<long>();
        try
        {
            // Create two fixture levels before taking the baseline token so that the 5 standard test levels stay unchanged.
            (long modifyId, string modifyUniqueId) = await CreateLevelAsync(devSession, "BIMproxy Dev ModifyTarget", 20.0, "BIMproxy dev: setup modify target");
            createdToCleanUp.Add(modifyId);
            (long deleteId, _) = await CreateLevelAsync(devSession, "BIMproxy Dev DeleteTarget", 23.0, "BIMproxy dev: setup delete target");
            createdToCleanUp.Add(deleteId);

            // Baseline read via list_levels.
            JsonElement baseline = await CallAsync(client, "list_levels", new Dictionary<string, object?>());
            string baselineVersion = baseline.GetProperty("modelVersion").GetString()!;

            // Apply create, modify, delete, and an added-then-deleted ephemeral level.
            (long addedId, string addedUniqueId) = await CreateLevelAsync(devSession, "BIMproxy Dev Added", 26.0, "BIMproxy dev: create level");
            createdToCleanUp.Add(addedId);

            await ModifyLevelAsync(devSession, modifyId, "BIMproxy Dev Modified", 21.0, "BIMproxy dev: modify level");

            await DeleteLevelAsync(devSession, deleteId, "BIMproxy dev: delete level");
            createdToCleanUp.Remove(deleteId);

            (long ephemeralId, _) = await CreateLevelAsync(devSession, "BIMproxy Dev Ephemeral", 29.0, "BIMproxy dev: create ephemeral");
            createdToCleanUp.Add(ephemeralId);
            await DeleteLevelAsync(devSession, ephemeralId, "BIMproxy dev: delete ephemeral");
            createdToCleanUp.Remove(ephemeralId);

            // Read merged changes since baseline.
            JsonElement response = await CallAsync(
                client,
                "get_changes_since",
                new Dictionary<string, object?> { ["modelVersion"] = baselineVersion, ["limit"] = 500 });

            string title = response.GetProperty("document").GetProperty("title").GetString()!;
            title.Should().MatchRegex("^FILE_[0-9]+$");
            response.GetRawText().Should().NotContain("BIMproxy-Test-");
            response.GetProperty("privacy").GetString().Should().Be("protected");
            response.GetProperty("untrustedFields").EnumerateArray().Select(e => e.GetString()).Should().Contain("data.transactionNames[]");

            JsonElement data = response.GetProperty("data");
            string toVersion = data.GetProperty("toVersion").GetString()!;
            data.GetProperty("fromVersion").GetString().Should().Be(baselineVersion);
            toVersion.Should().Be(response.GetProperty("modelVersion").GetString());
            toVersion.Should().NotBe(baselineVersion);

            (long Id, string UniqueId)[] added = data.GetProperty("added")
                .EnumerateArray()
                .Select(e => (e.GetProperty("id").GetInt64(), e.GetProperty("uniqueId").GetString()!))
                .ToArray();
            (long Id, string UniqueId)[] modified = data.GetProperty("modified")
                .EnumerateArray()
                .Select(e => (e.GetProperty("id").GetInt64(), e.GetProperty("uniqueId").GetString()!))
                .ToArray();
            long[] deleted = data.GetProperty("deleted")
                .EnumerateArray()
                .Select(e => e.GetProperty("id").GetInt64())
                .ToArray();
            string[] transactions = data.GetProperty("transactionNames")
                .EnumerateArray()
                .Select(e => e.GetString()!)
                .ToArray();

            added.Should().Contain((addedId, addedUniqueId));
            added.Select(a => a.Id).Should().NotContain(modifyId).And.NotContain(deleteId).And.NotContain(ephemeralId);
            added.Select(a => a.Id).Should().BeInAscendingOrder();

            modified.Should().Contain((modifyId, modifyUniqueId));
            modified.Select(m => m.Id).Should().NotContain(addedId).And.NotContain(deleteId).And.NotContain(ephemeralId);
            modified.Select(m => m.Id).Should().BeInAscendingOrder();

            deleted.Should().Contain(deleteId);
            deleted.Should().NotContain(addedId).And.NotContain(modifyId).And.NotContain(ephemeralId);
            deleted.Should().BeInAscendingOrder();

            transactions.Should().Contain("BIMproxy dev: create level")
                .And.Contain("BIMproxy dev: modify level")
                .And.Contain("BIMproxy dev: delete level");

            // Paginating with limit=1 must cover the exact same merged items in order: added, then modified, then deleted.
            int totalCount = data.GetProperty("totalCount").GetInt32();
            totalCount.Should().Be(added.Length + modified.Length + deleted.Length);

            var pagedAdded = new List<long>();
            var pagedModified = new List<long>();
            var pagedDeleted = new List<long>();
            string? cursor = null;
            int pageCount = 0;
            do
            {
                var args = new Dictionary<string, object?> { ["modelVersion"] = baselineVersion, ["limit"] = 1 };
                if (cursor is not null)
                {
                    args["cursor"] = cursor;
                }

                JsonElement pageData = (await CallAsync(client, "get_changes_since", args)).GetProperty("data");
                pagedAdded.AddRange(pageData.GetProperty("added").EnumerateArray().Select(e => e.GetProperty("id").GetInt64()));
                pagedModified.AddRange(pageData.GetProperty("modified").EnumerateArray().Select(e => e.GetProperty("id").GetInt64()));
                pagedDeleted.AddRange(pageData.GetProperty("deleted").EnumerateArray().Select(e => e.GetProperty("id").GetInt64()));
                cursor = pageData.TryGetProperty("nextCursor", out JsonElement next) ? next.GetString() : null;
                pageCount++;
            }
            while (cursor is not null);

            pageCount.Should().Be(totalCount);
            pagedAdded.Should().Equal(added.Select(a => a.Id));
            pagedModified.Should().Equal(modified.Select(m => m.Id));
            pagedDeleted.Should().Equal(deleted);

            // Asking since the latest token reports zero changes.
            JsonElement upToDate = (await CallAsync(
                client,
                "get_changes_since",
                new Dictionary<string, object?> { ["modelVersion"] = toVersion })).GetProperty("data");
            upToDate.GetProperty("added").GetArrayLength().Should().Be(0);
            upToDate.GetProperty("modified").GetArrayLength().Should().Be(0);
            upToDate.GetProperty("deleted").GetArrayLength().Should().Be(0);
            upToDate.GetProperty("transactionNames").GetArrayLength().Should().Be(0);
            upToDate.GetProperty("totalCount").GetInt32().Should().Be(0);
        }
        finally
        {
            foreach (long id in createdToCleanUp)
            {
                await DeleteLevelAsync(devSession, id, "BIMproxy dev: cleanup level");
            }

            await SaveWorkingCopyAsync(devSession);
        }
    }

    [Fact]
    public async Task Old_epoch_token_returns_changes_unavailable()
    {
        await using McpClient client = await StartServerAsync();

        JsonElement levels = await CallAsync(client, "list_levels", new Dictionary<string, object?>());
        string currentVersion = levels.GetProperty("modelVersion").GetString()!;
        string[] parts = currentVersion.Split('.');
        string oldEpochToken = parts[0] + ".00000000000000000000000000000000." + parts[2];

        CallToolResult result = await client.CallToolRoutedAsync(
            "get_changes_since",
            new Dictionary<string, object?> { ["modelVersion"] = oldEpochToken },
            cancellationToken: TestContext.Current.CancellationToken);

        result.IsError.Should().BeTrue();
        using JsonDocument json = JsonDocument.Parse(result.Content.OfType<TextContentBlock>().Single().Text);
        JsonElement error = json.RootElement.GetProperty("error");
        error.GetProperty("code").GetString().Should().Be("changes_unavailable");
        error.GetProperty("hint").GetString().Should().Be("Read the model again; the change history does not go back that far.");
    }

    [Fact]
    public async Task Malformed_token_and_other_document_token_return_structured_errors()
    {
        await using McpClient client = await StartServerAsync();

        CallToolResult malformed = await client.CallToolRoutedAsync(
            "get_changes_since",
            new Dictionary<string, object?> { ["modelVersion"] = "not-a-valid-token" },
            cancellationToken: TestContext.Current.CancellationToken);

        malformed.IsError.Should().BeTrue();
        using (JsonDocument json = JsonDocument.Parse(malformed.Content.OfType<TextContentBlock>().Single().Text))
        {
            json.RootElement.GetProperty("error").GetProperty("code").GetString().Should().Be("invalid_arguments");
        }

        JsonElement levels = await CallAsync(client, "list_levels", new Dictionary<string, object?>());
        string[] parts = levels.GetProperty("modelVersion").GetString()!.Split('.');
        string otherDocToken = "ffffffffffffffff." + parts[1] + ".0";

        CallToolResult otherDoc = await client.CallToolRoutedAsync(
            "get_changes_since",
            new Dictionary<string, object?> { ["modelVersion"] = otherDocToken },
            cancellationToken: TestContext.Current.CancellationToken);

        otherDoc.IsError.Should().BeTrue();
        using (JsonDocument json = JsonDocument.Parse(otherDoc.Content.OfType<TextContentBlock>().Single().Text))
        {
            JsonElement error = json.RootElement.GetProperty("error");
            error.GetProperty("code").GetString().Should().Be("document_not_found");
            error.GetProperty("hint").GetString().Should().Contain("documentId");
        }
    }

    private static async Task<(long Id, string UniqueId)> CreateLevelAsync(ClientSession session, string name, double elevationMetres, string transactionName)
    {
        JsonElement parameters = ParseJson(JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["action"] = "create",
            ["name"] = name,
            ["elevationMetres"] = elevationMetres,
            ["transactionName"] = transactionName,
        }));
        JsonElement result = await session.Connection.SendRequestAsync(MutateLevelMethod, parameters, TestContext.Current.CancellationToken);
        return (result.GetProperty("id").GetInt64(), result.GetProperty("uniqueId").GetString()!);
    }

    private static async Task ModifyLevelAsync(ClientSession session, long id, string name, double elevationMetres, string transactionName)
    {
        JsonElement parameters = ParseJson(JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["action"] = "modify",
            ["id"] = id,
            ["name"] = name,
            ["elevationMetres"] = elevationMetres,
            ["transactionName"] = transactionName,
        }));
        await session.Connection.SendRequestAsync(MutateLevelMethod, parameters, TestContext.Current.CancellationToken);
    }

    private static async Task DeleteLevelAsync(ClientSession session, long id, string transactionName)
    {
        JsonElement parameters = ParseJson(JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["action"] = "delete",
            ["id"] = id,
            ["transactionName"] = transactionName,
        }));
        await session.Connection.SendRequestAsync(MutateLevelMethod, parameters, TestContext.Current.CancellationToken);
    }

    private static async Task SaveWorkingCopyAsync(ClientSession session)
    {
        JsonElement parameters = ParseJson("{\"action\":\"save\"}");
        await session.Connection.SendRequestAsync(MutateLevelMethod, parameters, TestContext.Current.CancellationToken);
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

    private static async Task<JsonElement> CallAsync(McpClient client, string tool, Dictionary<string, object?> arguments)
    {
        CallToolResult result = await client.CallToolRoutedAsync(tool, arguments, cancellationToken: TestContext.Current.CancellationToken);
        string text = result.Content.OfType<TextContentBlock>().Single().Text;
        result.IsError.Should().NotBe(true, text);
        using JsonDocument document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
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
