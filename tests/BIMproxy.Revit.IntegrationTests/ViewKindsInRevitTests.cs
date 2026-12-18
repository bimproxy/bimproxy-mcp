// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using BIMproxy.Contracts.Responses;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using static BIMproxy.Revit.IntegrationTests.AcceptanceSupport;

namespace BIMproxy.Revit.IntegrationTests;

/// <summary>
/// Drafting views, structural plans, the view family type choice of <c>create_view</c> and detail sections of
/// <c>create_section</c>, on <c>BIMproxy-Test-Building.rvt</c>. Every created view is undone or deleted.
/// </summary>
public sealed class ViewKindsInRevitTests
{
    [Fact]
    public async Task A_drafting_view_is_created_without_level_at_the_requested_scale_and_undone()
    {
        await using McpClient client = await StartServerAsync();
        await RequireBuildingAsync(client);
        string suffix = Guid.NewGuid().ToString("N").Substring(0, 8);
        var undo = new List<string>();
        try
        {
            JsonElement created = await WriteAsync(client, "create_view", new() { ["kind"] = "drafting", ["name"] = "BIMproxy Drafting " + suffix, ["scale"] = 20 });
            undo.Add(UndoId(created));
            JsonElement view = created.GetProperty("data").GetProperty("data").GetProperty("view");
            view.GetProperty("viewType").GetString().Should().Be("DraftingView");
            view.GetProperty("scale").GetInt32().Should().Be(20);
            view.TryGetProperty("level", out _).Should().BeFalse("a drafting view has no level");

            JsonElement error = await ErrorAsync(client, "create_view", new() { ["kind"] = "drafting", ["name"] = "BIMproxy Drafting L " + suffix, ["levelId"] = await FirstLevelAsync(client) });
            error.GetProperty("code").GetString().Should().Be(ErrorCodes.InvalidArguments);

            await UndoAllAsync(client, undo);
            undo.Clear();
            JsonElement drafting = await CallJsonAsync(client, "list_views", new() { ["viewType"] = "DraftingView", ["limit"] = 500 });
            drafting.GetProperty("data").GetProperty("items").EnumerateArray()
                .Should().NotContain(v => v.GetProperty("element").GetProperty("id").GetInt64() == view.GetProperty("element").GetProperty("id").GetInt64());
        }
        finally
        {
            await UndoAllAsync(client, undo);
        }
    }

    [Fact]
    public async Task A_view_family_type_is_chosen_checked_against_the_kind_and_a_structural_plan_uses_it()
    {
        await using McpClient client = await StartServerAsync();
        await RequireBuildingAsync(client);
        long levelId = await FirstLevelAsync(client);
        string suffix = Guid.NewGuid().ToString("N").Substring(0, 8);
        var undo = new List<string>();
        try
        {
            long[] floorTypes = await ValidTypesAsync(client, "create_view", new() { ["kind"] = "floorPlan", ["levelId"] = levelId, ["name"] = "BIMproxy Types " + suffix });
            floorTypes.Should().NotBeEmpty();
            long lastFloorType = floorTypes[^1];

            JsonElement floor = await WriteAsync(client, "create_view", new() { ["kind"] = "floorPlan", ["levelId"] = levelId, ["name"] = "BIMproxy Typed " + suffix, ["viewFamilyTypeId"] = lastFloorType });
            undo.Add(UndoId(floor));
            long floorId = floor.GetProperty("data").GetProperty("data").GetProperty("view").GetProperty("element").GetProperty("id").GetInt64();
            JsonElement element = await CallJsonAsync(client, "get_element", new() { ["ids"] = new[] { floorId } });
            element.GetProperty("data").GetProperty("elements")[0].GetProperty("typeId").GetInt64().Should().Be(lastFloorType);

            JsonElement wrongKind = await ErrorAsync(client, "create_view", new() { ["kind"] = "ceilingPlan", ["levelId"] = levelId, ["name"] = "BIMproxy Wrong " + suffix, ["viewFamilyTypeId"] = lastFloorType });
            wrongKind.GetProperty("code").GetString().Should().Be(ErrorCodes.InvalidArguments);
            wrongKind.GetProperty("details").GetProperty("availableTypes").GetString().Should().NotContain("(id " + lastFloorType + ")");

            long[] structuralTypes = await ValidTypesAsync(client, "create_view", new() { ["kind"] = "structuralPlan", ["levelId"] = levelId, ["name"] = "BIMproxy Types S " + suffix });
            Assert.SkipWhen(structuralTypes.Length == 0, "The model has no structural plan view type.");
            JsonElement structural = await WriteAsync(client, "create_view", new() { ["kind"] = "structuralPlan", ["levelId"] = levelId, ["name"] = "BIMproxy Structural " + suffix, ["scale"] = 50 });
            undo.Add(UndoId(structural));
            JsonElement structuralView = structural.GetProperty("data").GetProperty("data").GetProperty("view");
            structuralView.GetProperty("viewType").GetString().Should().Be("EngineeringPlan");
            structuralView.GetProperty("level").GetProperty("id").GetInt64().Should().Be(levelId);
        }
        finally
        {
            await UndoAllAsync(client, undo);
        }
    }

    [Fact]
    public async Task A_detail_section_is_made_with_a_detail_view_type_and_kept_when_permanent()
    {
        await using McpClient client = await StartServerAsync();
        await RequireBuildingAsync(client);
        JsonElement walls = await CallJsonAsync(client, "query_elements", new() { ["categories"] = new[] { "OST_Walls" }, ["limit"] = 1, ["fields"] = Array.Empty<string>() });
        long wallId = walls.GetProperty("data").GetProperty("items")[0].GetProperty("element").GetProperty("id").GetInt64();

        long[] types = await ValidTypesAsync(client, "create_section", new() { ["ids"] = new[] { wallId } });
        JsonElement views = await CallJsonAsync(client, "list_views", new() { ["viewType"] = "Detail", ["limit"] = 500 });
        int detailsBefore = views.GetProperty("data").GetProperty("items").GetArrayLength();

        long? createdId = null;
        try
        {
            // Section types are listed first, detail types last.
            foreach (long typeId in Enumerable.Reverse(types))
            {
                CallToolResult result = await client.CallToolRoutedAsync("create_section", new Dictionary<string, object?>
                {
                    ["ids"] = new[] { wallId },
                    ["viewFamilyTypeId"] = typeId,
                    ["permanent"] = true,
                    ["idempotencyKey"] = Key("detail"),
                }, cancellationToken: Ct);
                string text = result.Content.OfType<TextContentBlock>().First().Text;
                result.IsError.Should().NotBe(true, text);
                JsonElement view = Json(text).GetProperty("data").GetProperty("view");
                long id = view.GetProperty("element").GetProperty("id").GetInt64();
                if (view.GetProperty("viewType").GetString() == "Detail")
                {
                    createdId = id;
                    break;
                }

                _ = await client.CallToolRoutedAsync("delete_elements", new Dictionary<string, object?> { ["ids"] = new[] { id }, ["confirm"] = true }, cancellationToken: Ct);
            }

            Assert.SkipWhen(createdId is null, "The model has no detail view type.");
            JsonElement after = await CallJsonAsync(client, "list_views", new() { ["viewType"] = "Detail", ["limit"] = 500 });
            after.GetProperty("data").GetProperty("items").GetArrayLength().Should().Be(detailsBefore + 1);
        }
        finally
        {
            if (createdId is { } id)
            {
                _ = await client.CallToolRoutedAsync("delete_elements", new Dictionary<string, object?> { ["ids"] = new[] { id }, ["confirm"] = true }, cancellationToken: Ct);
            }
        }
    }

    private static async Task RequireBuildingAsync(McpClient client)
    {
        JsonElement levels = await CallJsonAsync(client, "list_levels", new());
        Assert.SkipUnless(
            levels.GetProperty("data").GetProperty("items").EnumerateArray().Select(l => l.GetProperty("name").GetString()).SequenceEqual(["B L00", "B L01", "B Roof"]),
            "Requires BIMproxy-Test-Building.rvt (scripts/start-revit.ps1 -Model BIMproxy-Test-Building.rvt).");
    }

    private static async Task<long> FirstLevelAsync(McpClient client)
    {
        JsonElement levels = await CallJsonAsync(client, "list_levels", new());
        return levels.GetProperty("data").GetProperty("items")[0].GetProperty("element").GetProperty("id").GetInt64();
    }

    /// <summary>Asks with an id that is no view type and reads the valid ones from the refusal.</summary>
    private static async Task<long[]> ValidTypesAsync(McpClient client, string tool, Dictionary<string, object?> arguments)
    {
        arguments["viewFamilyTypeId"] = -1L;
        JsonElement error = await ErrorAsync(client, tool, arguments);
        error.GetProperty("code").GetString().Should().Be(ErrorCodes.InvalidArguments);
        string listed = error.GetProperty("details").GetProperty("availableTypes").GetString()!;
        return [.. Regex.Matches(listed, @"\(id (\d+)\)").Select(m => long.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture))];
    }

    private static async Task<JsonElement> WriteAsync(McpClient client, string tool, Dictionary<string, object?> arguments)
    {
        arguments["idempotencyKey"] = Key(tool);
        return await CallJsonAsync(client, tool, arguments);
    }

    private static async Task<JsonElement> ErrorAsync(McpClient client, string tool, Dictionary<string, object?> arguments)
    {
        arguments["idempotencyKey"] = Key(tool + "-err");
        CallToolResult result = await client.CallToolRoutedAsync(tool, arguments, cancellationToken: Ct);
        string text = result.Content.OfType<TextContentBlock>().First().Text;
        result.IsError.Should().BeTrue(text);
        return Json(text).GetProperty("error");
    }

    private static async Task UndoAllAsync(McpClient client, List<string> undo)
    {
        for (int i = undo.Count - 1; i >= 0; i--)
        {
            _ = await client.CallToolRoutedAsync("undo_action", new Dictionary<string, object?> { ["callId"] = undo[i], ["idempotencyKey"] = Key("undo") }, cancellationToken: Ct);
        }
    }
}
