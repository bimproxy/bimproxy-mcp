// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Transport.Hosting;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using static BIMproxy.Revit.IntegrationTests.AcceptanceSupport;

namespace BIMproxy.Revit.IntegrationTests;

/// <summary>
/// Revit 2027 integration tests of <c>report_task</c> on <c>BIMproxy-Test-Building.rvt</c>: the report reaches the panel
/// with its links, a click selects the elements, aliases become real names on screen only, and the model, its version and
/// the undo set are not touched. The reports are read through the Debug-only <c>bimproxy/dev/reports</c> method.
/// </summary>
public sealed class ReportTaskInRevitTests
{
    private const string ReportsMethod = IpcProtocol.DevMethodPrefix + "reports";
    private const string PendingMethod = IpcProtocol.DevMethodPrefix + "pending";
    private const long MissingId = 987654321;

    private static System.Threading.CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_report_with_three_links_and_a_missing_id_lists_the_missing_one_and_returns_no_text()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        long[] walls = await WallIdsAsync(client, 3);
        string taskId = "test-report-" + Guid.NewGuid().ToString("N")[..8];
        string body = "## Walls\n- [first](element:" + walls[0] + ")\n- [second](element:" + walls[1] + ")\n- [third and a ghost](element:" + walls[2] + "," + MissingId + ")";

        (JsonElement response, string raw) = await ReportAsync(client, taskId, "Walls checked", "completed", "Three walls", body);

        JsonElement data = response.GetProperty("data");
        data.GetProperty("reportId").GetString().Should().StartWith("rpt-");
        data.GetProperty("unresolved").EnumerateArray().Select(e => e.GetInt64()).Should().Equal(MissingId);
        data.GetProperty("unresolvedCount").GetInt32().Should().Be(1);
        raw.Should().NotContain("Walls checked").And.NotContain("Three walls").And.NotContain("third and a ghost", "no text of the report returns to the AI");

        JsonElement stored = await ReportOfAsync(dev, data.GetProperty("reportId").GetString()!);
        stored.GetProperty("taskId").GetString().Should().Be(taskId);
        stored.GetProperty("outcome").GetString().Should().Be("completed");
        stored.GetProperty("body").GetString().Should().Be(body, "the stored report keeps the text as received");
        stored.GetProperty("linkIds").EnumerateArray().Select(e => e.GetInt64()).Should().BeEquivalentTo(walls.Append(MissingId));
        stored.GetProperty("resolvedIds").EnumerateArray().Select(e => e.GetInt64()).Should().BeEquivalentTo(walls);
    }

    [Fact]
    public async Task The_panel_shows_the_report_and_a_click_selects_its_elements()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        long[] walls = await WallIdsAsync(client, 2);
        string taskId = "test-panel-" + Guid.NewGuid().ToString("N")[..8];
        (JsonElement response, _) = await ReportAsync(client, taskId, "Panel report " + taskId, "failed", "Shown in the panel", "- [walls](element:" + walls[0] + "," + walls[1] + ")\n- [gone](element:" + MissingId + ")");
        string id = response.GetProperty("data").GetProperty("reportId").GetString()!;

        JsonElement panel = await DevAsync(dev, "{\"action\":\"panel\",\"reportId\":\"" + id + "\"}");

        panel.GetProperty("rows").EnumerateArray().Select(r => r.GetProperty("id").GetString()).Should().Contain(id);
        panel.GetProperty("rows").EnumerateArray().Single(r => r.GetProperty("id").GetString() == id).GetProperty("title").GetString().Should().Contain("Panel report");
        panel.GetProperty("selectedId").GetString().Should().Be(id);
        panel.GetProperty("displayedText").GetString().Should().Contain("walls").And.Contain("gone");

        JsonElement clicked = await DevAsync(dev, "{\"action\":\"click\",\"elementIds\":[" + string.Join(",", walls.OrderBy(i => i)) + "]}");

        clicked.GetProperty("selection").EnumerateArray().Select(e => e.GetInt64()).Should().BeEquivalentTo(walls, "the link selects its elements in Revit");
        JsonElement afterClick = await DevAsync(dev, "{\"action\":\"panel\"}");
        afterClick.GetProperty("missingIds").EnumerateArray().Select(e => e.GetInt64()).Should().BeEquivalentTo([MissingId], "an element that is gone is struck through");
    }

    [Fact]
    public async Task An_alias_in_the_body_is_shown_as_the_real_name_in_the_panel_and_never_in_the_response()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        string alias = await ProjectAlias.ResolveAsync(client);
        string taskId = "test-alias-" + Guid.NewGuid().ToString("N")[..8];

        (JsonElement response, string raw) = await ReportAsync(client, taskId, "Report of " + alias, "completed", "Project " + alias, "Checked **" + alias + "** today.");

        raw.Should().NotMatchRegex("Checked|Report of", "nothing of the text returns");
        JsonElement stored = await ReportOfAsync(dev, response.GetProperty("data").GetProperty("reportId").GetString()!);
        stored.GetProperty("body").GetString().Should().Contain(alias, "the stored text holds the alias");
        string shown = stored.GetProperty("displayText").GetString()!;
        shown.Should().NotContain(alias).And.NotMatchRegex("PROJECT_[0-9]+", "the user reads the real name");
        shown.Should().StartWith("Checked ").And.EndWith(" today.");
        stored.GetProperty("displayTitle").GetString().Should().NotContain(alias);
    }

    [Fact]
    public async Task The_same_task_id_replaces_the_report_and_the_model_is_not_touched()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        string documentId = (await CallAsync(client, "list_documents", new())).GetProperty("data").GetProperty("items").EnumerateArray()
            .First(d => d.GetProperty("isActive").GetBoolean()).GetProperty("documentId").GetString()!;
        _ = await dev.Connection.SendRequestAsync(PendingMethod, Json("{\"documentId\":\"" + documentId + "\",\"action\":\"keep\"}"), Ct);
        string versionBefore = (await CallAsync(client, "list_levels", new())).GetProperty("modelVersion").GetString()!;
        int pendingBefore = (await dev.Connection.SendRequestAsync(PendingMethod, Json("{\"documentId\":\"" + documentId + "\"}"), Ct)).GetProperty("actionCount").GetInt32();
        string taskId = "test-replace-" + Guid.NewGuid().ToString("N")[..8];

        (JsonElement first, _) = await ReportAsync(client, taskId, "Draft", "cancelled", "First", "one");
        (JsonElement second, _) = await ReportAsync(client, taskId, "Final", "completed", "Second", "two");

        second.GetProperty("data").GetProperty("reportId").GetString().Should().Be(first.GetProperty("data").GetProperty("reportId").GetString());
        JsonElement reports = await DevAsync(dev, "{\"action\":\"list\"}");
        JsonElement mine = reports.GetProperty("reports").EnumerateArray().Single(r => r.GetProperty("taskId").GetString() == taskId);
        mine.GetProperty("title").GetString().Should().Be("Final");
        mine.GetProperty("outcome").GetString().Should().Be("completed");

        (await CallAsync(client, "list_levels", new())).GetProperty("modelVersion").GetString().Should().Be(versionBefore, "the model version did not change");
        (await dev.Connection.SendRequestAsync(PendingMethod, Json("{\"documentId\":\"" + documentId + "\"}"), Ct)).GetProperty("actionCount").GetInt32()
            .Should().Be(pendingBefore, "no undo entry was made");
    }

    [Fact]
    public async Task Invalid_arguments_are_refused_with_a_structured_error()
    {
        await using McpClient client = await StartServerAsync();

        CallToolResult result = await client.CallToolRoutedAsync(
            "report_task",
            new Dictionary<string, object?> { ["taskId"] = new string('x', 81), ["title"] = "t", ["outcome"] = "completed", ["summary"] = "s" },
            cancellationToken: Ct);

        result.IsError.Should().BeTrue();
        result.Content.OfType<TextContentBlock>().Single().Text.Should().Contain("invalid_arguments");
    }

    private static async Task<(JsonElement Response, string Raw)> ReportAsync(McpClient client, string taskId, string title, string outcome, string summary, string body)
    {
        CallToolResult result = await client.CallToolRoutedAsync(
            "report_task",
            new Dictionary<string, object?> { ["taskId"] = taskId, ["title"] = title, ["outcome"] = outcome, ["summary"] = summary, ["body"] = body },
            cancellationToken: Ct);
        string text = result.Content.OfType<TextContentBlock>().Single().Text;
        result.IsError.Should().NotBe(true, text);
        using JsonDocument document = JsonDocument.Parse(text);
        return (document.RootElement.Clone(), text);
    }

    private static async Task<JsonElement> ReportOfAsync(ClientSession dev, string reportId)
    {
        JsonElement reports = await DevAsync(dev, "{\"action\":\"list\"}");
        return reports.GetProperty("reports").EnumerateArray().Single(r => r.GetProperty("id").GetString() == reportId);
    }

    private static async Task<long[]> WallIdsAsync(McpClient client, int count)
    {
        // The link only shows elements the active view displays (Revit asks a modal question otherwise): take elements of that view.
        long activeViewId = (await CallAsync(client, "get_document_info", new())).GetProperty("data").GetProperty("activeViewId").GetInt64();
        JsonElement walls = await CallAsync(client, "query_elements", new() { ["viewId"] = activeViewId, ["fields"] = Array.Empty<string>(), ["limit"] = 50 });
        long[] ids = [.. walls.GetProperty("data").GetProperty("items").EnumerateArray().Take(count).Select(i => i.GetProperty("element").GetProperty("id").GetInt64())];
        ids.Length.Should().Be(count, "the active view shows elements");
        return ids;
    }

    private static Task<JsonElement> DevAsync(ClientSession dev, string json) => dev.Connection.SendRequestAsync(ReportsMethod, Json(json), Ct);

    private static async Task<JsonElement> CallAsync(McpClient client, string tool, Dictionary<string, object?> arguments)
    {
        CallToolResult result = await client.CallToolRoutedAsync(tool, arguments, cancellationToken: Ct);
        string text = result.Content.OfType<TextContentBlock>().Single().Text;
        result.IsError.Should().NotBe(true, tool + ": " + text);
        using JsonDocument document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }
}
