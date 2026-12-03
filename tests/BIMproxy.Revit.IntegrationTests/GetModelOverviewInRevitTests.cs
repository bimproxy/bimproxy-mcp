// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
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
/// End-to-end integration tests for <c>get_model_overview</c> against Revit 2027.
/// Passes on both <c>BIMproxy-Test-Levels.rvt</c> and <c>BIMproxy-Test-Offset.rvt</c>, verifying response compactness
/// (under 3 KB), coordinates consistency with <c>get_document_info</c>, level elevations in project frame,
/// main category counts (the 3 test walls), views and sheets counts, anonymization, and family document handling.
/// </summary>
public sealed class GetModelOverviewInRevitTests
{
    private const int MaxMessageBytes = 16 * 1024 * 1024;
    private const int MaxOverviewResponseBytes = 3 * 1024;
    private const string FamilyDocumentMethod = IpcProtocol.DevMethodPrefix + "familyDocument";

    [Fact]
    public async Task Project_overview_is_compact_accurate_and_matches_reference_tools()
    {
        await using McpClient client = await StartServerAsync();

        var clock = Stopwatch.StartNew();
        (JsonElement overview, string rawOverview) = await CallAsync(client, "get_model_overview", new Dictionary<string, object?>());
        clock.Stop();

        int responseBytes = Encoding.UTF8.GetByteCount(rawOverview);
        responseBytes.Should().BeLessThan(MaxOverviewResponseBytes, "overview must stay under 3 KB (was {0} bytes): {1}", responseBytes, rawOverview);
        clock.ElapsedMilliseconds.Should().BeLessThan(5000, "overview should execute quickly");

        // Privacy and envelope checks.
        rawOverview.Should().NotContain("BIMproxy-Test-").And.NotContain(".rvt").And.NotContain("\\\\").And.NotContain(":/");
        overview.GetProperty("document").GetProperty("title").GetString().Should().MatchRegex("^FILE_[0-9]+$");
        overview.GetProperty("privacy").GetString().Should().Be("protected");
        overview.GetProperty("units").GetProperty("length").GetString().Should().Be("m");
        overview.GetProperty("units").GetProperty("coordinates").GetString().Should().Be("project");
        overview.GetProperty("warnings").GetArrayLength().Should().Be(0);
        overview.GetProperty("untrustedFields").EnumerateArray().Select(e => e.GetString()).Should().BeEquivalentTo(
            "document.title",
            "data.levels.items[].name",
            "data.rules.errors[]",
            "data.rules.guidance",
            "data.phases.items[]",
            "data.elementCounts[].category.name");

        // Cross-check against reference tools.
        (JsonElement docInfo, _) = await CallAsync(client, "get_document_info", new Dictionary<string, object?>());
        (JsonElement listLevels, _) = await CallAsync(client, "list_levels", new Dictionary<string, object?> { ["limit"] = 500 });
        (JsonElement listPhases, _) = await CallAsync(client, "list_phases", new Dictionary<string, object?> { ["limit"] = 500 });
        (JsonElement listLinks, _) = await CallAsync(client, "list_links", new Dictionary<string, object?> { ["limit"] = 500 });
        (JsonElement listViews, _) = await CallAsync(client, "list_views", new Dictionary<string, object?> { ["limit"] = 500 });
        (JsonElement listSheets, _) = await CallAsync(client, "list_sheets", new Dictionary<string, object?> { ["limit"] = 500 });

        JsonElement data = overview.GetProperty("data");

        // 1. Document block.
        JsonElement doc = data.GetProperty("document");
        doc.GetProperty("kind").GetString().Should().Be("project");
        doc.GetProperty("savedInRevitVersion").GetString().Should().Be("2027");
        doc.GetProperty("isWorkshared").GetBoolean().Should().BeFalse();
        doc.GetProperty("lengthUnit").GetProperty("lengthUnitId").GetString()
            .Should().Be(docInfo.GetProperty("data").GetProperty("projectUnits").GetProperty("lengthUnitId").GetString());

        // 2. Coordinates block matches get_document_info exactly (covers both Levels and Offset models).
        JsonElement coords = data.GetProperty("coordinates");
        JsonElement refCoords = docInfo.GetProperty("data").GetProperty("coordinates");
        coords.GetProperty("projectBasePoint").GetProperty("z").GetDouble()
            .Should().Be(refCoords.GetProperty("projectBasePoint").GetProperty("z").GetDouble());
        coords.GetProperty("surveyPoint").GetProperty("x").GetDouble()
            .Should().Be(refCoords.GetProperty("surveyPoint").GetProperty("x").GetDouble());
        coords.GetProperty("surveyPoint").GetProperty("y").GetDouble()
            .Should().Be(refCoords.GetProperty("surveyPoint").GetProperty("y").GetDouble());
        coords.GetProperty("surveyPoint").GetProperty("z").GetDouble()
            .Should().Be(refCoords.GetProperty("surveyPoint").GetProperty("z").GetDouble());
        coords.GetProperty("angleToTrueNorth").GetDouble()
            .Should().Be(refCoords.GetProperty("angleToTrueNorth").GetDouble());
        coords.GetProperty("sharedCoordinatesAcquired").GetBoolean()
            .Should().Be(refCoords.GetProperty("sharedCoordinatesAcquired").GetBoolean());

        // 3. Levels block matches list_levels.
        JsonElement[] refLevels = listLevels.GetProperty("data").GetProperty("items").EnumerateArray().ToArray();
        JsonElement levels = data.GetProperty("levels");
        levels.GetProperty("count").GetInt32().Should().Be(refLevels.Length);
        levels.GetProperty("truncated").GetBoolean().Should().Be(refLevels.Length > 30);
        levels.GetProperty("lowestElevation").GetDouble().Should().Be(refLevels[0].GetProperty("elevation").GetDouble());
        levels.GetProperty("highestElevation").GetDouble().Should().Be(refLevels[^1].GetProperty("elevation").GetDouble());
        JsonElement[] overviewLevels = levels.GetProperty("items").EnumerateArray().ToArray();
        overviewLevels.Should().HaveCount(Math.Min(30, refLevels.Length));
        overviewLevels.Select(l => l.GetProperty("element").GetProperty("id").GetInt64())
            .Should().Equal(refLevels.Take(30).Select(l => l.GetProperty("element").GetProperty("id").GetInt64()));
        overviewLevels.Select(l => l.GetProperty("elevation").GetDouble())
            .Should().Equal(refLevels.Take(30).Select(l => l.GetProperty("elevation").GetDouble()));

        // 4. Phases block matches list_phases sequence order.
        string[] refPhases = listPhases.GetProperty("data").GetProperty("items").EnumerateArray()
            .Select(p => p.GetProperty("name").GetString()!)
            .ToArray();
        JsonElement phases = data.GetProperty("phases");
        phases.GetProperty("count").GetInt32().Should().Be(refPhases.Length);
        phases.GetProperty("truncated").GetBoolean().Should().Be(refPhases.Length > 20);
        phases.GetProperty("items").EnumerateArray().Select(p => p.GetString()!).Should().Equal(refPhases.Take(20));

        // 5. Worksharing block.
        JsonElement worksharing = data.GetProperty("worksharing");
        worksharing.GetProperty("status").GetString().Should().Be("notWorkshared");
        worksharing.TryGetProperty("open", out _).Should().BeFalse();
        worksharing.TryGetProperty("closed", out _).Should().BeFalse();

        // 6. Links block matches list_links counts.
        JsonElement[] refLinks = listLinks.GetProperty("data").GetProperty("items").EnumerateArray().ToArray();
        int expectedLoaded = refLinks.Count(l => l.GetProperty("kind").GetString() == "revit" && l.GetProperty("loadState").GetString() == "loaded");
        int expectedNotLoaded = refLinks.Count(l => l.GetProperty("kind").GetString() == "revit" && l.GetProperty("loadState").GetString() != "loaded");
        int expectedCad = refLinks.Count(l => l.GetProperty("kind").GetString() == "cad");
        JsonElement links = data.GetProperty("links");
        links.GetProperty("revit").GetProperty("loaded").GetInt32().Should().Be(expectedLoaded);
        links.GetProperty("revit").GetProperty("notLoaded").GetInt32().Should().Be(expectedNotLoaded);
        links.GetProperty("cad").GetInt32().Should().Be(expectedCad);

        // 7. Element counts: zero counts omitted, and the generated walls are present (3 on Levels/Offset, 12 on Building).
        bool isBuildingModel = refLevels.Length == 3 && refLevels[0].GetProperty("name").GetString() == "B L00";
        JsonElement[] elementCounts = data.GetProperty("elementCounts").EnumerateArray().ToArray();
        Assert.SkipUnless(elementCounts.Any(c => c.GetProperty("category").GetProperty("builtIn").GetString() == "OST_Walls"), "Requires a model with walls (Levels, Offset or Building); the active model, e.g. the MEP model, has none.");
        elementCounts.Should().OnlyContain(c => c.GetProperty("count").GetInt32() > 0);
        JsonElement walls = elementCounts.Single(c => c.GetProperty("category").GetProperty("builtIn").GetString() == "OST_Walls");
        walls.GetProperty("count").GetInt32().Should().Be(isBuildingModel ? 12 : 3);
        walls.GetProperty("category").GetProperty("name").GetString().Should().NotBeNullOrWhiteSpace();

        // 8. Views and sheets match list_views (templates excluded) and list_sheets.
        int expectedViewTotal = listViews.GetProperty("data").GetProperty("totalCount").GetInt32();
        JsonElement views = data.GetProperty("views");
        views.GetProperty("total").GetInt32().Should().Be(expectedViewTotal);
        int sumOfBuckets = views.GetProperty("plans").GetInt32()
            + views.GetProperty("sections").GetInt32()
            + views.GetProperty("elevations").GetInt32()
            + views.GetProperty("threeD").GetInt32()
            + views.GetProperty("schedules").GetInt32()
            + views.GetProperty("drafting").GetInt32()
            + views.GetProperty("legends").GetInt32()
            + (views.TryGetProperty("other", out JsonElement other) ? other.GetInt32() : 0);
        sumOfBuckets.Should().Be(expectedViewTotal);
        views.GetProperty("plans").GetInt32().Should().BeGreaterThanOrEqualTo(refLevels.Length);

        int expectedSheets = listSheets.GetProperty("data").GetProperty("totalCount").GetInt32();
        data.GetProperty("sheets").GetInt32().Should().Be(expectedSheets);
        expectedSheets.Should().Be(isBuildingModel ? 1 : 2);

        // 9. Rules placeholder.
        data.GetProperty("rules").GetProperty("present").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public async Task Family_document_overview_omits_project_only_blocks_and_warns_family_document()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession devSession = await ConnectDevAsync();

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

            (JsonElement overview, string rawOverview) = await CallAsync(
                client,
                "get_model_overview",
                new Dictionary<string, object?> { ["documentId"] = familyId });

            Encoding.UTF8.GetByteCount(rawOverview).Should().BeLessThan(MaxOverviewResponseBytes);
            rawOverview.Should().NotContain(".rfa").And.NotContain("\\\\").And.NotContain(":/");
            overview.GetProperty("document").GetProperty("title").GetString().Should().MatchRegex("^FILE_[0-9]+$");

            JsonElement data = overview.GetProperty("data");
            data.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo("document", "levels", "elementCounts");
            data.GetProperty("document").GetProperty("kind").GetString().Should().Be("family");
            data.GetProperty("levels").GetProperty("count").GetInt32().Should().BeGreaterThanOrEqualTo(0);
            data.GetProperty("elementCounts").ValueKind.Should().Be(JsonValueKind.Array);

            overview.GetProperty("warnings").EnumerateArray().Select(w => w.GetProperty("code").GetString())
                .Should().Contain("family_document");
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

    [Fact]
    public async Task Rejects_unknown_document_id_and_unknown_arguments()
    {
        await using McpClient client = await StartServerAsync();

        CallToolResult notFound = await client.CallToolRoutedAsync(
            "get_model_overview",
            new Dictionary<string, object?> { ["documentId"] = "0000000000000000" },
            cancellationToken: TestContext.Current.CancellationToken);
        notFound.IsError.Should().BeTrue();
        notFound.Content.OfType<TextContentBlock>().Single().Text.Should().Contain("document_not_found");

        CallToolResult unknownArg = await client.CallToolRoutedAsync(
            "get_model_overview",
            new Dictionary<string, object?> { ["unexpected"] = true },
            cancellationToken: TestContext.Current.CancellationToken);
        unknownArg.IsError.Should().BeTrue();
        unknownArg.Content.OfType<TextContentBlock>().Single().Text.Should().Contain("invalid_arguments");
    }

    private static async Task<(JsonElement Json, string Raw)> CallAsync(McpClient client, string tool, Dictionary<string, object?> arguments)
    {
        CallToolResult result = await client.CallToolRoutedAsync(tool, arguments, cancellationToken: TestContext.Current.CancellationToken);
        string text = result.Content.OfType<TextContentBlock>().Single().Text;
        result.IsError.Should().NotBe(true, text);
        using JsonDocument document = JsonDocument.Parse(text);
        return (document.RootElement.Clone(), text);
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
