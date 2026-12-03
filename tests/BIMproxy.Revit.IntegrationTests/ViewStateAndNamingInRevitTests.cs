// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Transport.Hosting;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using static BIMproxy.Revit.IntegrationTests.AcceptanceSupport;

namespace BIMproxy.Revit.IntegrationTests;

/// <summary>
/// Revit 2027 integration tests for <c>get_view_settings</c>, opening a view with <c>show_elements</c> without elements and
/// <c>check_naming</c> applied with <c>rename_elements</c> on <c>BIMproxy-Test-Building.rvt</c>. Written without a
/// prior Revit run. Every view created by the test is undone, the view open in Revit is
/// restored, and no response may hold a canary.
/// </summary>
public sealed class ViewStateAndNamingInRevitTests
{
    private const string Prefix = "Naming Plan ";

    [Fact]
    public async Task View_settings_print_setup_and_view_activation_read_without_changing_the_model()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();

        JsonElement plans = await CallJsonAsync(client, "list_views", new() { ["viewType"] = "FloorPlan", ["limit"] = 50 });
        JsonElement[] planItems = plans.GetProperty("data").GetProperty("items").EnumerateArray().ToArray();
        Assert.SkipUnless(planItems.Length >= 2, "Requires BIMproxy-Test-Building.rvt (at least two floor plans).");
        long planA = planItems[0].GetProperty("element").GetProperty("id").GetInt64();
        long planB = planItems[1].GetProperty("element").GetProperty("id").GetInt64();
        await SaveAsync(dev);
        string versionBefore = Version(await CallJsonAsync(client, "list_views", new() { ["limit"] = 1 }));
        (await IsModifiedAsync(dev)).Should().BeFalse("the working copy is saved before the test");

        // The view open in Revit, to restore at the end.
        JsonElement current = await ReadJsonAsync(client, "get_view_settings", new());
        Version(current).Should().Be(versionBefore, "the default view section is read-only");
        JsonElement currentView = current.GetProperty("data").GetProperty("view");
        currentView.GetProperty("isActive").GetBoolean().Should().BeTrue();
        long originalView = currentView.GetProperty("view").GetProperty("id").GetInt64();
        try
        {
            // 1. Settings of a plan: scale, detail level and filters are present; graphics overrides are allowed on a plan.
            JsonElement settings = await ReadJsonAsync(client, "get_view_settings", new() { ["viewId"] = planA });
            JsonElement view = settings.GetProperty("data").GetProperty("view");
            view.GetProperty("view").GetProperty("id").GetInt64().Should().Be(planA);
            Version(settings).Should().Be(versionBefore, "the view section is read-only");
            view.GetProperty("viewType").GetString().Should().Be("FloorPlan");
            view.GetProperty("graphicsOverridesAllowed").GetBoolean().Should().BeTrue();
            view.GetProperty("scale").GetInt32().Should().BeGreaterThan(0);
            view.GetProperty("detailLevel").GetString().Should().BeOneOf("coarse", "medium", "fine");
            view.GetProperty("filters").ValueKind.Should().Be(JsonValueKind.Array);
            view.GetProperty("crop").TryGetProperty("active", out _).Should().BeTrue();

            // 2. Categories: paginated, a hidden category is listed as hidden, and changedOnly keeps only the changed ones.
            JsonElement page = await ReadJsonAsync(client, "get_view_settings", new() { ["viewId"] = planA, ["section"] = "categories", ["limit"] = 20 });
            Version(page).Should().Be(versionBefore, "the categories section is read-only");
            JsonElement categories = page.GetProperty("data").GetProperty("categories");
            categories.GetProperty("items").GetArrayLength().Should().BeInRange(1, 20);
            categories.GetProperty("totalCount").GetInt32().Should().BeGreaterThan(20);
            categories.GetProperty("nextCursor").GetString().Should().NotBeNullOrEmpty();
            JsonElement next = await ReadJsonAsync(client, "get_view_settings", new() { ["viewId"] = planA, ["section"] = "categories", ["limit"] = 20, ["cursor"] = categories.GetProperty("nextCursor").GetString() });
            next.GetProperty("data").GetProperty("categories").GetProperty("items").GetArrayLength().Should().BeGreaterThan(0);

            // 3. Print setup: the document level read, whatever the printer.
            JsonElement print = await ReadJsonAsync(client, "get_view_settings", new() { ["section"] = "print" });
            JsonElement setup = print.GetProperty("data").GetProperty("print");
            Version(print).Should().Be(versionBefore, "reading the print setup must not change the document");
            setup.GetProperty("zoomType").GetString().Should().BeOneOf("FitToPage", "Zoom");
            setup.GetProperty("orientation").GetString().Should().BeOneOf("Auto", "Landscape", "Portrait");
            setup.TryGetProperty("inSession", out _).Should().BeTrue();

            // 4. Opening a view needs no element: the view becomes the open one, nothing is selected, the model is unchanged.
            JsonElement shown = await CallJsonAsync(client, "run_write_tool", Gateway("show_elements", new() { ["viewId"] = planB }));
            shown.GetProperty("data").GetProperty("view").GetProperty("id").GetInt64().Should().Be(planB);
            Version(shown).Should().Be(versionBefore, "opening a view does not change the model");
            shown.GetProperty("data").GetProperty("shownCount").GetInt32().Should().Be(0);
            shown.GetProperty("data").GetProperty("selected").GetBoolean().Should().BeFalse();
            (await ReadJsonAsync(client, "get_view_settings", new())).GetProperty("data").GetProperty("view").GetProperty("view").GetProperty("id").GetInt64().Should().Be(planB);

            CallToolResult neither = await client.CallToolRoutedAsync("run_write_tool", Gateway("show_elements", new()), cancellationToken: Ct);
            neither.IsError.Should().BeTrue();
            Text(neither).Should().Contain("viewId");

            // 5. The reads above changed nothing: the version token is the one of the start and the document is not modified.
            (await CallJsonAsync(client, "list_views", new() { ["limit"] = 1 })).GetProperty("modelVersion").GetString().Should().Be(versionBefore);
            (await IsModifiedAsync(dev)).Should().BeFalse("the read-only calls left the document unmodified");

            // 6. Last, the one real write of the test (it and its undo each move the version, by design): a hidden category is listed.
            JsonElement hide = await WriteJsonAsync(client, "set_view_properties", new() { ["viewIds"] = new[] { planA }, ["categoryVisibility"] = new[] { new Dictionary<string, object?> { ["category"] = "OST_Furniture", ["visible"] = false } } });
            string undoId = UndoId(hide);
            try
            {
                JsonElement changed = await ReadJsonAsync(client, "get_view_settings", new() { ["viewId"] = planA, ["section"] = "categories", ["changedOnly"] = true, ["limit"] = 500 });
                changed.GetProperty("data").GetProperty("categories").GetProperty("items").EnumerateArray()
                    .Should().Contain(c => c.GetProperty("category").GetProperty("builtIn").GetString() == "OST_Furniture" && c.GetProperty("hidden").GetBoolean());
            }
            finally
            {
                await UndoAsync(client, undoId);
            }

            await SaveAsync(dev);
        }
        finally
        {
            _ = await CallJsonAsync(client, "run_write_tool", Gateway("show_elements", new() { ["viewId"] = originalView }));
        }
    }

    [Fact]
    public async Task Naming_outliers_are_listed_with_a_proposal_that_rename_elements_applies()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();

        JsonElement levels = await CallJsonAsync(client, "list_levels", new());
        JsonElement[] levelItems = levels.GetProperty("data").GetProperty("items").EnumerateArray().ToArray();
        Assert.SkipUnless(levelItems.Length > 0, "Requires BIMproxy-Test-Building.rvt (a level).");
        long level = levelItems[0].GetProperty("element").GetProperty("id").GetInt64();
        await SaveAsync(dev);

        var undo = new List<string>();
        try
        {
            // Ten plans that follow "Naming Plan NN" and one in capitals: the group is dominated by the test plans.
            for (int i = 1; i <= 10; i++)
            {
                JsonElement created = await WriteJsonAsync(client, "create_view", new() { ["kind"] = "floorPlan", ["levelId"] = level, ["name"] = Prefix + i.ToString("00", CultureInfo.InvariantCulture) });
                undo.Add(UndoId(created));
            }

            JsonElement odd = await WriteJsonAsync(client, "create_view", new() { ["kind"] = "floorPlan", ["levelId"] = level, ["name"] = "Naming PLAN 11" });
            undo.Add(UndoId(odd));
            long oddId = odd.GetProperty("data").GetProperty("data").GetProperty("view").GetProperty("element").GetProperty("id").GetInt64();

            // 1. The outlier is listed with its reason and a proposal; the group reports its pattern.
            JsonElement check = await ReadJsonAsync(client, "check_naming", new() { ["kinds"] = new[] { "views" }, ["limit"] = 500 });
            JsonElement data = check.GetProperty("data");
            JsonElement outlier = data.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("element").GetProperty("id").GetInt64() == oddId);
            outlier.GetProperty("group").GetString().Should().Be("FloorPlan");
            outlier.GetProperty("reasons").EnumerateArray().Select(r => r.GetString()).Should().Contain("case");
            string proposed = outlier.GetProperty("proposedName").GetString()!;
            proposed.Should().Be(Prefix + "11");
            data.GetProperty("groups").EnumerateArray()
                .Should().Contain(g => g.GetProperty("kind").GetString() == "views" && g.GetProperty("group").GetString() == "FloorPlan" && g.GetProperty("status").GetString() == "pattern");

            // 2. The proposal is applied with the existing writer, as received; the name is no longer an outlier.
            JsonElement renamed = await WriteJsonAsync(client, "rename_elements", new() { ["items"] = new object[] { new Dictionary<string, object?> { ["id"] = oddId, ["name"] = proposed } } });
            undo.Add(UndoId(renamed));
            JsonElement again = await ReadJsonAsync(client, "check_naming", new() { ["kinds"] = new[] { "views" }, ["limit"] = 500 });
            again.GetProperty("data").GetProperty("items").EnumerateArray()
                .Should().NotContain(i => i.GetProperty("element").GetProperty("id").GetInt64() == oddId);

            // 3. Other kinds answer too (levels, sheets, types of walls), and a bad kind is refused.
            foreach (string kind in new[] { "levels", "sheets", "sheet_numbers", "view_templates" })
            {
                _ = await ReadJsonAsync(client, "check_naming", new() { ["kinds"] = new[] { kind } });
            }

            _ = await ReadJsonAsync(client, "check_naming", new() { ["kinds"] = new[] { "types" }, ["categories"] = new[] { "OST_Walls" } });
            CallToolResult bad = await client.CallToolRoutedAsync("run_tool", Gateway("check_naming", new() { ["kinds"] = new[] { "rooms" } }), cancellationToken: Ct);
            bad.IsError.Should().BeTrue();
            ErrorCode(Text(bad)).Should().Be("invalid_arguments");
        }
        finally
        {
            for (int i = undo.Count - 1; i >= 0; i--)
            {
                await UndoAsync(client, undo[i]);
            }
        }

        // The model is back to its start: no test plan remains.
        JsonElement remaining = await CallJsonAsync(client, "list_views", new() { ["viewType"] = "FloorPlan", ["limit"] = 500 });
        remaining.GetProperty("data").GetProperty("items").EnumerateArray()
            .Should().NotContain(v => v.GetProperty("name").GetString()!.StartsWith("Naming", StringComparison.OrdinalIgnoreCase));
    }

    private static string Version(JsonElement response) => response.GetProperty("modelVersion").GetString()!;

    private static async Task<bool> IsModifiedAsync(ClientSession session)
    {
        JsonElement raw = await session.Connection.SendRequestAsync(IpcProtocol.HostStatusMethod, Json("{}"), Ct);
        HostStatusResult status = raw.Deserialize(ContractsJsonContext.Default.HostStatusResult)!;
        return status.Documents.Single(d => d.IsActive).IsModified;
    }

    private static async Task UndoAsync(McpClient client, string callId)
    {
        CallToolResult result = await client.CallToolRoutedAsync(
            "undo_action",
            new Dictionary<string, object?> { ["callId"] = callId, ["idempotencyKey"] = Key("undo") },
            cancellationToken: Ct);
        result.IsError.Should().NotBe(true, "undo: " + Text(result));
    }
}
