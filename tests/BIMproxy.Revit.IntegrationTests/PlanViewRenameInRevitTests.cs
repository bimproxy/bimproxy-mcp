// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using BIMproxy.Transport.Hosting;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using static BIMproxy.Revit.IntegrationTests.AcceptanceSupport;

namespace BIMproxy.Revit.IntegrationTests;

/// <summary>
/// Renaming a floor plan whose name equals its level's name: Revit asks whether to rename the level too; BIMproxy answers
/// No, so the view is renamed and the level is not.
/// </summary>
public sealed class PlanViewRenameInRevitTests
{
    [Fact]
    public async Task Renaming_a_plan_named_like_its_level_renames_the_view_only()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession devSession = await ConnectDevAsync();
        await SaveAsync(devSession);

        string levelName = "Rename plan " + Guid.NewGuid().ToString("N")[..8];
        var undoCallIds = new List<string>();
        try
        {
            JsonElement created = await CallOkAsync(client, "create_level", new()
            {
                ["name"] = levelName,
                ["elevation"] = 47.3,
                ["createFloorPlan"] = true,
                ["idempotencyKey"] = NewKey("level"),
            });
            undoCallIds.Add(created.GetProperty("data").GetProperty("undo").GetProperty("callId").GetString()!);
            JsonElement payload = created.GetProperty("data").GetProperty("data");
            long levelId = payload.GetProperty("level").GetProperty("element").GetProperty("id").GetInt64();
            long planId = payload.GetProperty("floorPlanView").GetProperty("id").GetInt64();
            (await PlanNameAsync(client, planId)).Should().Be(levelName, "Revit names a new plan after its level");

            JsonElement renamed = await CallOkAsync(client, "set_parameters", new()
            {
                ["changes"] = new object[]
                {
                    new Dictionary<string, object?> { ["id"] = planId, ["parameter"] = "VIEW_NAME", ["value"] = "AR_" + levelName },
                },
                ["idempotencyKey"] = NewKey("rename"),
            });
            undoCallIds.Add(renamed.GetProperty("data").GetProperty("undo").GetProperty("callId").GetString()!);
            renamed.GetProperty("warnings").EnumerateArray().Select(w => w.GetProperty("code").GetString()).Should().Contain("level_name_kept");

            (await PlanNameAsync(client, planId)).Should().Be("AR_" + levelName);
            JsonElement levels = await CallOkAsync(client, "list_levels", new());
            levels.GetProperty("data").GetProperty("items").EnumerateArray()
                .Single(l => l.GetProperty("element").GetProperty("id").GetInt64() == levelId)
                .GetProperty("name").GetString().Should().Be(levelName);
        }
        finally
        {
            for (int i = undoCallIds.Count - 1; i >= 0; i--)
            {
                _ = await client.CallToolRoutedAsync(
                    "undo_action",
                    new Dictionary<string, object?> { ["callId"] = undoCallIds[i], ["idempotencyKey"] = NewKey("undo-" + i) },
                    cancellationToken: TestContext.Current.CancellationToken);
            }

            await SaveAsync(devSession);
        }
    }

    private static async Task<string?> PlanNameAsync(McpClient client, long planId)
    {
        JsonElement views = await CallOkAsync(client, "list_views", new() { ["viewType"] = "FloorPlan", ["limit"] = 500 });
        return views.GetProperty("data").GetProperty("items").EnumerateArray()
            .Single(v => v.GetProperty("element").GetProperty("id").GetInt64() == planId)
            .GetProperty("name").GetString();
    }

    private static string NewKey(string prefix) => "test-" + prefix + "-" + Guid.NewGuid().ToString("N");

    private static async Task<JsonElement> CallOkAsync(McpClient client, string tool, Dictionary<string, object?> arguments)
    {
        CallToolResult result = await client.CallToolRoutedAsync(tool, arguments, cancellationToken: TestContext.Current.CancellationToken);
        string text = result.Content.OfType<TextContentBlock>().Single().Text;
        result.IsError.Should().NotBe(true, text);
        using JsonDocument document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }
}
