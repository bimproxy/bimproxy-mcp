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
/// End-to-end tests of <c>list_documents</c>, <c>get_document_info</c> and the <c>active_document_changed</c> warning in Revit 2027.
/// They pass on whichever generated test model is open (run them on the Levels model and on <c>BIMproxy-Test-Offset.rvt</c>:
/// the base point expectation is derived from the level elevations, which the Offset model shifts by 10 m).
/// The family document of the dev method <c>bimproxy/dev/familyDocument</c> is used to switch the active document.
/// </summary>
public sealed class DocumentsInRevitTests
{
    private const int MaxMessageBytes = 16 * 1024 * 1024;
    private const string FamilyDocumentMethod = IpcProtocol.DevMethodPrefix + "familyDocument";
    private const string ChangeWarning = "active_document_changed";

    [Fact]
    public async Task List_documents_follows_the_active_document_and_a_switch_is_reported_to_the_ai()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession devSession = await ConnectDevAsync();

        JsonElement baseline = await CallAsync(client, "list_documents", new Dictionary<string, object?>());
        JsonElement[] baselineItems = Items(baseline);
        baselineItems.Should().NotBeEmpty();
        baselineItems.Should().OnlyContain(i => !i.GetProperty("isLinked").GetBoolean());
        baselineItems.Count(i => i.GetProperty("isActive").GetBoolean()).Should().Be(1);
        baselineItems.Single(i => i.GetProperty("isActive").GetBoolean()).GetProperty("kind").GetString().Should().Be("project");
        AssertNoPathOrFileName(baseline);
        baseline.GetProperty("warnings").GetArrayLength().Should().Be(0, "the first call of a session only sets the baseline");
        string projectId = baseline.GetProperty("document").GetProperty("documentId").GetString()!;
        baseline.GetProperty("document").GetProperty("isActive").GetBoolean().Should().BeTrue();
        baseline.GetProperty("untrustedFields").EnumerateArray().Select(e => e.GetString())
            .Should().BeEquivalentTo("document.title", "data.items[].title");

        JsonElement withLinked = await CallAsync(client, "list_documents", new Dictionary<string, object?> { ["includeLinked"] = true });
        JsonElement[] linkedItems = Items(withLinked);
        linkedItems.Select(Id).Should().Contain(baselineItems.Select(Id));
        linkedItems.Where(i => !baselineItems.Select(Id).Contains(Id(i))).Should().OnlyContain(i => i.GetProperty("isLinked").GetBoolean() && !i.GetProperty("isActive").GetBoolean());
        AssertNoPathOrFileName(withLinked);

        JsonElement firstPage = await CallAsync(client, "list_documents", new Dictionary<string, object?> { ["limit"] = 1 });
        firstPage.GetProperty("data").GetProperty("items").GetArrayLength().Should().Be(1);
        firstPage.GetProperty("data").GetProperty("totalCount").GetInt32().Should().Be(baselineItems.Length);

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
            string familyId = opened.GetProperty("familyDocumentId").GetString()!;

            JsonElement switched = await CallAsync(client, "list_documents", new Dictionary<string, object?>());
            JsonElement[] switchedItems = Items(switched);
            switchedItems.Should().HaveCount(baselineItems.Length + 1);
            JsonElement active = switchedItems.Single(i => i.GetProperty("isActive").GetBoolean());
            Id(active).Should().Be(familyId).And.NotBe(projectId);
            active.GetProperty("kind").GetString().Should().Be("family");
            switchedItems.Select(i => i.GetProperty("title").GetString()).Should().OnlyHaveUniqueItems().And.OnlyContain(t => System.Text.RegularExpressions.Regex.IsMatch(t!, "^FILE_[0-9]+$"));
            AssertNoPathOrFileName(switched);
            JsonElement warning = switched.GetProperty("warnings").EnumerateArray().Single(w => w.GetProperty("code").GetString() == ChangeWarning);
            warning.GetProperty("message").GetString().Should().Contain("'" + familyId + "'");
            switched.GetProperty("document").GetProperty("documentId").GetString().Should().Be(familyId);

            JsonElement familyInfo = await CallAsync(client, "get_document_info", new Dictionary<string, object?>());
            familyInfo.GetProperty("warnings").GetArrayLength().Should().Be(0, "the change was already reported");
            JsonElement familyData = familyInfo.GetProperty("data");
            familyData.GetProperty("kind").GetString().Should().Be("family");
            familyData.TryGetProperty("coordinates", out _).Should().BeFalse("family documents have no project coordinates");
            familyData.GetProperty("projectUnits").GetProperty("lengthUnitId").GetString().Should().StartWith("autodesk.unit.unit:");

            JsonElement projectInfo = await CallAsync(client, "get_document_info", new Dictionary<string, object?> { ["documentId"] = projectId });
            projectInfo.GetProperty("data").GetProperty("kind").GetString().Should().Be("project");
            projectInfo.GetProperty("document").GetProperty("isActive").GetBoolean().Should().BeFalse();
            projectInfo.GetProperty("warnings").EnumerateArray().Select(w => w.GetProperty("code").GetString()).Should().Equal(
                ["real_world_coordinates_withheld"],
                "a response about a document that is not active never warns, except that the survey point is withheld at the Protected level");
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

        JsonElement back = await CallAsync(client, "list_documents", new Dictionary<string, object?>());
        Items(back).Should().HaveCount(baselineItems.Length);
        back.GetProperty("document").GetProperty("documentId").GetString().Should().Be(projectId);
        back.GetProperty("warnings").EnumerateArray().Single(w => w.GetProperty("code").GetString() == ChangeWarning)
            .GetProperty("message").GetString().Should().Contain("'" + projectId + "'");
    }

    [Fact]
    public async Task Get_document_info_reports_the_project_base_point_offset_of_the_open_model()
    {
        await using McpClient client = await StartServerAsync();

        // Level elevations are relative to the project base point: the Offset model lifts it by 10 m, so its first level is at -10.
        JsonElement levels = await CallAsync(client, "list_levels", new Dictionary<string, object?>());
        double expectedBasePointZ = levels.GetProperty("data").GetProperty("items")[0].GetProperty("elevation").GetDouble() switch
        {
            0 => 0,
            -10 => 10,
            _ => throw new InvalidOperationException("Open a BIMproxy test model first (scripts/start-revit.ps1)."),
        };

        JsonElement info = await CallAsync(client, "get_document_info", new Dictionary<string, object?>());

        AssertNoPathOrFileName(info);
        info.GetProperty("document").GetProperty("title").GetString().Should().MatchRegex("^FILE_[0-9]+$");
        info.GetProperty("units").GetProperty("length").GetString().Should().Be("m");
        info.GetProperty("units").GetProperty("coordinates").GetString().Should().Be("internal");
        info.GetProperty("untrustedFields").EnumerateArray().Select(e => e.GetString()).Should().BeEquivalentTo("document.title", "data.activeViewName");

        JsonElement data = info.GetProperty("data");
        data.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo(
            "kind", "savedInRevitVersion", "isWorkshared", "isDetached", "isReadOnly", "isModified", "projectUnits", "coordinates",
            "pathClass", "canSave", "lastSavedUtc", "activeViewId", "activeViewName");
        data.GetProperty("kind").GetString().Should().Be("project");
        data.GetProperty("savedInRevitVersion").GetString().Should().Be("2027");
        data.GetProperty("isWorkshared").GetBoolean().Should().BeFalse();
        data.GetProperty("isDetached").GetBoolean().Should().BeFalse();
        data.GetProperty("projectUnits").GetProperty("lengthUnitId").GetString().Should().MatchRegex(@"^autodesk\.unit\.unit:[a-z]+-[0-9.]+$");
        if (data.GetProperty("projectUnits").TryGetProperty("lengthSymbol", out JsonElement lengthSymbol))
        {
            lengthSymbol.ValueKind.Should().Be(JsonValueKind.String);
        }

        JsonElement coordinates = data.GetProperty("coordinates");
        JsonElement baseCoordinates = coordinates.GetProperty("projectBasePoint");
        baseCoordinates.GetProperty("x").GetDouble().Should().Be(0);
        baseCoordinates.GetProperty("y").GetDouble().Should().Be(0);
        baseCoordinates.GetProperty("z").GetDouble().Should().Be(expectedBasePointZ);
        // The Offset model also has a shared position (100 m, 200 m, 5 m, true north at 30 degrees): the survey point,
        // in internal coordinates, is then R(-30)(-100, -200) and 5 m down.
        bool offset = expectedBasePointZ == 10;
        if (info.GetProperty("privacy").GetString() == "open")
        {
            JsonElement survey = coordinates.GetProperty("surveyPoint");
            survey.GetProperty("x").GetDouble().Should().BeApproximately(offset ? -186.6025 : 0, 1e-3);
            survey.GetProperty("y").GetDouble().Should().BeApproximately(offset ? -123.2051 : 0, 1e-3);
            survey.GetProperty("z").GetDouble().Should().BeApproximately(offset ? -5 : 0, 1e-3);
        }
        else
        {
            coordinates.TryGetProperty("surveyPoint", out _).Should().BeFalse("the survey point is withheld below the Open level");
        }

        coordinates.GetProperty("angleToTrueNorth").GetDouble().Should().BeApproximately(offset ? 30 : 0, 1e-6);
        coordinates.GetProperty("sharedCoordinatesAcquired").GetBoolean().Should().Be(offset);
    }

    [Fact]
    public async Task Get_document_info_with_an_unknown_document_id_is_a_structured_error()
    {
        await using McpClient client = await StartServerAsync();

        CallToolResult result = await client.CallToolRoutedAsync("get_document_info", new Dictionary<string, object?> { ["documentId"] = "0000000000000000" }, cancellationToken: TestContext.Current.CancellationToken);

        result.IsError.Should().BeTrue();
        result.Content.OfType<TextContentBlock>().Single().Text.Should().Contain("document_not_found");
    }

    [Fact]
    public async Task List_documents_refuses_unknown_arguments_and_invalid_limits()
    {
        await using McpClient client = await StartServerAsync();

        CallToolResult unknown = await client.CallToolRoutedAsync("list_documents", new Dictionary<string, object?> { ["documentId"] = "x" }, cancellationToken: TestContext.Current.CancellationToken);
        CallToolResult limit = await client.CallToolRoutedAsync("list_documents", new Dictionary<string, object?> { ["limit"] = 0 }, cancellationToken: TestContext.Current.CancellationToken);

        unknown.IsError.Should().BeTrue();
        unknown.Content.OfType<TextContentBlock>().Single().Text.Should().Contain("invalid_arguments");
        limit.IsError.Should().BeTrue();
        limit.Content.OfType<TextContentBlock>().Single().Text.Should().Contain("invalid_arguments");
    }

    [Fact]
    public async Task List_revit_instances_shows_the_running_revit_as_the_connected_instance()
    {
        await using McpClient client = await StartServerAsync();

        JsonElement response = await CallAsync(client, "list_revit_instances", new Dictionary<string, object?>());

        JsonElement[] items = Items(response);
        items.Should().NotBeEmpty();
        JsonElement connected = items.Single(i => i.GetProperty("isConnected").GetBoolean());
        connected.GetProperty("revitVersion").GetString().Should().Be("2027");
        connected.GetProperty("pid").GetInt32().Should().BeGreaterThan(0);
        response.GetRawText().Should().NotContain(Environment.UserName).And.NotContain(Environment.MachineName);
    }

    private static void AssertNoPathOrFileName(JsonElement response)
    {
        string raw = response.GetRawText();
        raw.Should().NotContain("BIMproxy-Test-").And.NotContain(".rvt").And.NotContain(".rfa").And.NotContain("\\\\").And.NotContain(":/");
        foreach (JsonElement title in Titles(response))
        {
            title.GetString().Should().MatchRegex("^FILE_[0-9]+$");
        }
    }

    private static IEnumerable<JsonElement> Titles(JsonElement response)
    {
        if (response.TryGetProperty("document", out JsonElement document))
        {
            yield return document.GetProperty("title");
        }

        if (response.GetProperty("data").ValueKind == JsonValueKind.Object && response.GetProperty("data").TryGetProperty("items", out JsonElement items))
        {
            foreach (JsonElement item in items.EnumerateArray().Where(i => i.TryGetProperty("title", out _)))
            {
                yield return item.GetProperty("title");
            }
        }
    }

    private static JsonElement[] Items(JsonElement response) => response.GetProperty("data").GetProperty("items").EnumerateArray().ToArray();

    private static string Id(JsonElement item) => item.GetProperty("documentId").GetString()!;

    private static async Task<JsonElement> CallAsync(McpClient client, string tool, Dictionary<string, object?> arguments)
    {
        CallToolResult result = await client.CallToolRoutedAsync(tool, arguments, cancellationToken: TestContext.Current.CancellationToken);
        string text = result.Content.OfType<TextContentBlock>().Single().Text;
        result.IsError.Should().NotBe(true, text);
        using JsonDocument document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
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
