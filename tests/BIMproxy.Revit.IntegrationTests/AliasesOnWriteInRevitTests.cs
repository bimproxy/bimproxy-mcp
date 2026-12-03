// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Transport.Discovery;
using BIMproxy.Transport.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace BIMproxy.Revit.IntegrationTests;

/// <summary>
/// End-to-end Revit 2027 integration tests for alias rehydration on write.
/// </summary>
public sealed class AliasesOnWriteInRevitTests
{
    private const int MaxMessageBytes = 16 * 1024 * 1024;
    private const string DevWriteProbeTool = "dev_write_probe";
    private const string ListTestWallsMethod = IpcProtocol.DevMethodPrefix + "listTestWalls";
    private const string SetProjectInfoMethod = IpcProtocol.DevMethodPrefix + "setProjectInfo";

    [Fact]
    public async Task Writing_project_alias_into_wall_comment_stores_real_value_in_revit_and_returns_alias_to_ai()
    {
        Assert.SkipUnless(
            Environment.GetEnvironmentVariable("BIMPROXY_INTEGRATION") == "1",
            "Integration tests run with scripts/test.ps1 -Integration, against Revit 2027.");

        using ClientSession devSession = await ConnectDevAsync();

        // Ensure a known project name exists in Project Information so it is in the alias table.
        _ = await devSession.Connection.SendRequestAsync(
            SetProjectInfoMethod,
            ParseJson(JsonSerializer.Serialize(new Dictionary<string, object?> { ["projectName"] = "Canary Tower" })),
            TestContext.Current.CancellationToken);

        // Trigger initial harvest/read via list_levels so Project Information aliases are populated.
        ToolCallResult listResult = await CallRevitToolAsync(
            devSession,
            "list_levels",
            "harvest-" + Guid.NewGuid().ToString("N"),
            new Dictionary<string, object?>());
        listResult.IsError.Should().BeFalse();

        // The alias table is persistent and order dependent: read the alias the AI actually sees for the project name.
        string projectAlias = await ResolveProjectNameAliasAsync(devSession);

        // Find a test wall via the dev pipe.
        JsonElement wallsBefore = await devSession.Connection.SendRequestAsync(
            ListTestWallsMethod,
            ParseJson("{}"),
            TestContext.Current.CancellationToken);
        Assert.SkipUnless(wallsBefore.GetProperty("walls").GetArrayLength() > 0, "Requires a model with walls (the active model, e.g. the MEP model, has none).");
        JsonElement firstWall = wallsBefore.GetProperty("walls").EnumerateArray().First();
        long wallId = firstWall.GetProperty("id").GetInt64();
        string originalComment = firstWall.GetProperty("comment").GetString() ?? string.Empty;

        try
        {
            // Write "<project alias> - test" through dev_write_probe (ModelTextInput).
            ToolCallResult writeResult = await CallRevitToolAsync(
                devSession,
                DevWriteProbeTool,
                "alias-write-" + Guid.NewGuid().ToString("N"),
                new Dictionary<string, object?>
                {
                    ["createModelLine"] = false,
                    ["wallId"] = wallId,
                    ["wallComment"] = projectAlias + " - test",
                });

            writeResult.IsError.Should().BeFalse(writeResult.Content[0].Text);
            string responseText = writeResult.Content[0].Text!;
            responseText.Should().Contain(projectAlias + " - test");
            responseText.Should().NotContain("Canary Tower");

            // Read raw Revit value through the dev pipe: Revit must hold the real project name.
            JsonElement wallsAfter = await devSession.Connection.SendRequestAsync(
                ListTestWallsMethod,
                ParseJson("{}"),
                TestContext.Current.CancellationToken);
            string rawComment = wallsAfter.GetProperty("walls").EnumerateArray()
                .Single(w => w.GetProperty("id").GetInt64() == wallId)
                .GetProperty("comment").GetString()!;
            rawComment.Should().Be("Canary Tower - test");

            // Unknown alias must be refused with unknown_alias.
            ToolCallResult unknownResult = await CallRevitToolAsync(
                devSession,
                DevWriteProbeTool,
                "alias-unknown-" + Guid.NewGuid().ToString("N"),
                new Dictionary<string, object?>
                {
                    ["createModelLine"] = false,
                    ["wallId"] = wallId,
                    ["wallComment"] = "PROJECT_999 - bad",
                });
            unknownResult.IsError.Should().BeTrue();
            unknownResult.Content[0].Text.Should().Contain(ErrorCodes.UnknownAlias);
        }
        finally
        {
            _ = await CallRevitToolAsync(
                devSession,
                DevWriteProbeTool,
                "alias-restore-" + Guid.NewGuid().ToString("N"),
                new Dictionary<string, object?>
                {
                    ["createModelLine"] = false,
                    ["wallId"] = wallId,
                    ["wallComment"] = originalComment,
                });
        }
    }

    /// <summary>The alias the AI sees for the project name (PROJECT_NAME of the Project Information element).</summary>
    private static async Task<string> ResolveProjectNameAliasAsync(ClientSession session)
    {
        ToolCallResult info = await CallRevitToolAsync(
            session,
            "query_elements",
            "alias-info-" + Guid.NewGuid().ToString("N"),
            new Dictionary<string, object?> { ["categories"] = new[] { "OST_ProjectInformation" }, ["fields"] = Array.Empty<string>(), ["limit"] = 1 });
        info.IsError.Should().BeFalse(info.Content[0].Text);
        long infoId = ParseJson(info.Content[0].Text!).GetProperty("data").GetProperty("items")[0].GetProperty("element").GetProperty("id").GetInt64();

        ToolCallResult parameters = await CallRevitToolAsync(
            session,
            "get_parameters",
            "alias-name-" + Guid.NewGuid().ToString("N"),
            new Dictionary<string, object?> { ["id"] = infoId, ["parameters"] = new[] { "PROJECT_NAME" } });
        parameters.IsError.Should().BeFalse(parameters.Content[0].Text);
        string alias = ParseJson(parameters.Content[0].Text!).GetProperty("data").GetProperty("items").EnumerateArray()
            .Single(p => p.GetProperty("parameter").GetProperty("builtIn").GetString() == "PROJECT_NAME")
            .GetProperty("value").GetString()!;
        alias.Should().NotContain("Canary Tower", "the project name is anonymized");
        alias.Should().MatchRegex("^PROJECT_[0-9]+$");
        return alias;
    }

    private static async Task<ToolCallResult> CallRevitToolAsync(
        ClientSession session,
        string tool,
        string callId,
        Dictionary<string, object?> arguments)
    {
        JsonElement argsJson = ParseJson(JsonSerializer.Serialize(arguments));
        JsonElement callParams = JsonSerializer.SerializeToElement(
            new ToolCallParams(tool, argsJson, callId, "BIMproxy.IntegrationTests"),
            ContractsJsonContext.Default.ToolCallParams);
        JsonElement raw = await session.Connection.SendRequestAsync(
            IpcProtocol.ToolsCallMethod,
            callParams,
            TestContext.Current.CancellationToken);
        return raw.Deserialize(ContractsJsonContext.Default.ToolCallResult)!;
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
}
