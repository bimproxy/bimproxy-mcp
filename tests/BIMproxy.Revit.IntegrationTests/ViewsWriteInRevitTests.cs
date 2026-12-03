// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Contracts.Responses;
using BIMproxy.Transport.Discovery;
using BIMproxy.Transport.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace BIMproxy.Revit.IntegrationTests;

/// <summary>
/// End-to-end Revit 2027 integration tests for the (<c>create_view</c>, <c>rename_view</c>,
/// <c>duplicate_view</c>, <c>apply_view_template</c>). Every write call uses a unique <c>idempotencyKey</c>.
/// </summary>
public sealed class ViewsWriteInRevitTests
{
    private const int MaxMessageBytes = 16 * 1024 * 1024;
    private const string MutateLevelMethod = IpcProtocol.DevMethodPrefix + "mutateLevel";

    [Fact]
    public async Task Create_view_creates_all_four_kinds_captures_walls_on_new_plan_and_undoes_cleanly()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession devSession = await ConnectDevAsync();

        JsonElement wallProbe = await CallJsonAsync(client, "query_elements", new Dictionary<string, object?> { ["categories"] = new[] { "OST_Walls" }, ["limit"] = 1, ["fields"] = Array.Empty<string>() });
        Assert.SkipWhen(wallProbe.GetProperty("data").GetProperty("items").GetArrayLength() == 0, "Requires a model with walls (Levels, Offset or Building); the active model, e.g. the MEP model, has none.");

        string suffix = Guid.NewGuid().ToString("N").Substring(0, 8);
        var undoCallIds = new List<string>();
        try
        {
            JsonElement levels = await CallJsonAsync(client, "list_levels", new Dictionary<string, object?> { ["limit"] = 500 });
            long baseLevelId = levels.GetProperty("data").GetProperty("items").EnumerateArray()
                .OrderBy(l => l.GetProperty("elevation").GetDouble())
                .First()
                .GetProperty("element").GetProperty("id").GetInt64();

            int viewsBefore = await CountViewsAsync(client);

            // 1. Dry run of create_view does not create any view.
            JsonElement dryFloor = await CallWriteJsonAsync(client, "create_view", new Dictionary<string, object?>
            {
                ["kind"] = "floorPlan",
                ["levelId"] = baseLevelId,
                ["name"] = "BIMproxy Dry Floor " + suffix,
                ["scale"] = 50,
                ["dryRun"] = true,
            });
            dryFloor.GetProperty("data").GetProperty("dryRun").GetBoolean().Should().BeTrue();
            dryFloor.GetProperty("data").GetProperty("undo").GetProperty("available").GetBoolean().Should().BeFalse();
            (await CountViewsAsync(client)).Should().Be(viewsBefore);

            // 2. Floor plan: created at latest phase, scale 50, capture_view shows walls.
            JsonElement floorPlan = await CallWriteJsonAsync(client, "create_view", new Dictionary<string, object?>
            {
                ["kind"] = "floorPlan",
                ["levelId"] = baseLevelId,
                ["name"] = "BIMproxy Floor " + suffix,
                ["scale"] = 50,
            });
            undoCallIds.Add(floorPlan.GetProperty("data").GetProperty("undo").GetProperty("callId").GetString()!);
            JsonElement floorView = floorPlan.GetProperty("data").GetProperty("data").GetProperty("view");
            long floorViewId = floorView.GetProperty("element").GetProperty("id").GetInt64();
            floorView.GetProperty("viewType").GetString().Should().Be("FloorPlan");
            floorView.GetProperty("scale").GetInt32().Should().Be(50);
            floorView.GetProperty("level").GetProperty("id").GetInt64().Should().Be(baseLevelId);

            CallToolResult captureFloor = await client.CallToolRoutedAsync(
                "capture_view",
                new Dictionary<string, object?> { ["viewId"] = floorViewId, ["width"] = 512 },
                cancellationToken: TestContext.Current.CancellationToken);
            captureFloor.IsError.Should().NotBe(true, captureFloor.Content.OfType<TextContentBlock>().First().Text);
            captureFloor.Content.OfType<ImageContentBlock>().Should().ContainSingle();
            using (JsonDocument captureDoc = JsonDocument.Parse(captureFloor.Content.OfType<TextContentBlock>().First().Text))
            {
                captureDoc.RootElement.GetProperty("data").GetProperty("visibleCategories").EnumerateArray()
                    .Select(c => c.GetProperty("category").GetProperty("builtIn").GetString())
                    .Should().Contain("OST_Walls", "a newly created floor plan must show the latest phase including walls");
            }

            // 3. Ceiling plan.
            JsonElement ceilingPlan = await CallWriteJsonAsync(client, "create_view", new Dictionary<string, object?>
            {
                ["kind"] = "ceilingPlan",
                ["levelId"] = baseLevelId,
                ["name"] = "BIMproxy RCP " + suffix,
                ["scale"] = 100,
            });
            undoCallIds.Add(ceilingPlan.GetProperty("data").GetProperty("undo").GetProperty("callId").GetString()!);
            JsonElement ceilingView = ceilingPlan.GetProperty("data").GetProperty("data").GetProperty("view");
            long ceilingViewId = ceilingView.GetProperty("element").GetProperty("id").GetInt64();
            ceilingView.GetProperty("viewType").GetString().Should().Be("CeilingPlan");
            ceilingView.GetProperty("scale").GetInt32().Should().Be(100);
            await AssertCapturableAsync(client, ceilingViewId);

            // 4. Elevation.
            JsonElement elevation = await CallWriteJsonAsync(client, "create_view", new Dictionary<string, object?>
            {
                ["kind"] = "elevation",
                ["name"] = "BIMproxy Elev " + suffix,
                ["scale"] = 50,
            });
            undoCallIds.Add(elevation.GetProperty("data").GetProperty("undo").GetProperty("callId").GetString()!);
            JsonElement elevView = elevation.GetProperty("data").GetProperty("data").GetProperty("view");
            long elevViewId = elevView.GetProperty("element").GetProperty("id").GetInt64();
            elevView.GetProperty("viewType").GetString().Should().Be("Elevation");
            elevView.GetProperty("scale").GetInt32().Should().Be(50);
            await AssertCapturableAsync(client, elevViewId);

            // 5. 3D view.
            JsonElement threeD = await CallWriteJsonAsync(client, "create_view", new Dictionary<string, object?>
            {
                ["kind"] = "threeD",
                ["name"] = "BIMproxy 3D " + suffix,
                ["scale"] = 100,
            });
            undoCallIds.Add(threeD.GetProperty("data").GetProperty("undo").GetProperty("callId").GetString()!);
            JsonElement threeDView = threeD.GetProperty("data").GetProperty("data").GetProperty("view");
            long threeDViewId = threeDView.GetProperty("element").GetProperty("id").GetInt64();
            threeDView.GetProperty("viewType").GetString().Should().Be("ThreeD");
            await AssertCapturableAsync(client, threeDViewId);

            // 6. Validation errors: missing levelId for plan, levelId on threeD, bad scale, duplicate name.
            await AssertWriteErrorAsync(client, "create_view", new Dictionary<string, object?>
            {
                ["kind"] = "floorPlan",
                ["name"] = "BIMproxy Missing Level " + suffix,
            }, ErrorCodes.InvalidArguments);

            await AssertWriteErrorAsync(client, "create_view", new Dictionary<string, object?>
            {
                ["kind"] = "threeD",
                ["levelId"] = baseLevelId,
                ["name"] = "BIMproxy Bad Level " + suffix,
            }, ErrorCodes.InvalidArguments);

            await AssertWriteErrorAsync(client, "create_view", new Dictionary<string, object?>
            {
                ["kind"] = "threeD",
                ["name"] = "BIMproxy Bad Scale " + suffix,
                ["scale"] = 0,
            }, ErrorCodes.InvalidArguments);

            await AssertWriteErrorAsync(client, "create_view", new Dictionary<string, object?>
            {
                ["kind"] = "floorPlan",
                ["levelId"] = baseLevelId,
                ["name"] = "BIMproxy Floor " + suffix,
            }, ErrorCodes.InvalidArguments);
        }
        finally
        {
            await UndoAllReverseAsync(client, undoCallIds);
            await SaveWorkingCopyAsync(devSession);
        }
    }

    [Fact]
    public async Task Rename_view_refuses_duplicate_supports_aliases_and_undoes_cleanly()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession devSession = await ConnectDevAsync();

        string suffix = Guid.NewGuid().ToString("N").Substring(0, 8);
        var undoCallIds = new List<string>();
        try
        {
            JsonElement existingPlans = await CallJsonAsync(client, "list_views", new Dictionary<string, object?> { ["viewType"] = "FloorPlan", ["limit"] = 50 });
            JsonElement firstExisting = existingPlans.GetProperty("data").GetProperty("items").EnumerateArray().First();
            string existingPlanName = firstExisting.GetProperty("name").GetString()!;
            long levelId = firstExisting.GetProperty("level").GetProperty("id").GetInt64();

            string initialName = "BIMproxy Rename Src " + suffix;
            JsonElement created = await CallWriteJsonAsync(client, "create_view", new Dictionary<string, object?>
            {
                ["kind"] = "floorPlan",
                ["levelId"] = levelId,
                ["name"] = initialName,
            });
            undoCallIds.Add(created.GetProperty("data").GetProperty("undo").GetProperty("callId").GetString()!);
            long viewId = created.GetProperty("data").GetProperty("data").GetProperty("view").GetProperty("element").GetProperty("id").GetInt64();

            // 1. Duplicate name refused.
            await AssertWriteErrorAsync(client, "rename_view", new Dictionary<string, object?>
            {
                ["viewId"] = viewId,
                ["name"] = existingPlanName,
            }, ErrorCodes.InvalidArguments);

            // 2. Dry run leaves name unchanged.
            string targetName = "BIMproxy Renamed " + suffix;
            JsonElement dryRename = await CallWriteJsonAsync(client, "rename_view", new Dictionary<string, object?>
            {
                ["viewId"] = viewId,
                ["name"] = targetName,
                ["dryRun"] = true,
            });
            dryRename.GetProperty("data").GetProperty("dryRun").GetBoolean().Should().BeTrue();
            dryRename.GetProperty("data").GetProperty("data").GetProperty("view").GetProperty("name").GetString().Should().Be(targetName);

            // 3. Real rename succeeds, returns view ref, and can be captured.
            JsonElement renamed = await CallWriteJsonAsync(client, "rename_view", new Dictionary<string, object?>
            {
                ["viewId"] = viewId,
                ["name"] = targetName,
            });
            undoCallIds.Add(renamed.GetProperty("data").GetProperty("undo").GetProperty("callId").GetString()!);
            JsonElement renameData = renamed.GetProperty("data").GetProperty("data");
            renameData.GetProperty("previousName").GetString().Should().Be(initialName);
            renameData.GetProperty("view").GetProperty("element").GetProperty("id").GetInt64().Should().Be(viewId);
            renameData.GetProperty("view").GetProperty("name").GetString().Should().Be(targetName);
            await AssertCapturableAsync(client, viewId);

            // 4. Unknown alias is refused with unknown_alias.
            await AssertWriteErrorAsync(client, "rename_view", new Dictionary<string, object?>
            {
                ["viewId"] = viewId,
                ["name"] = "Plan PROJECT_999 " + suffix,
            }, ErrorCodes.UnknownAlias);

            // 5. Undo rename restores initial name.
            string renameUndoId = undoCallIds[undoCallIds.Count - 1];
            undoCallIds.RemoveAt(undoCallIds.Count - 1);
            _ = await CallWriteJsonAsync(client, "undo_action", new Dictionary<string, object?> { ["callId"] = renameUndoId });

            JsonElement viewsAfterUndo = await CallJsonAsync(client, "list_views", new Dictionary<string, object?> { ["viewType"] = "FloorPlan", ["limit"] = 500 });
            string restoredName = viewsAfterUndo.GetProperty("data").GetProperty("items").EnumerateArray()
                .Single(v => v.GetProperty("element").GetProperty("id").GetInt64() == viewId)
                .GetProperty("name").GetString()!;
            restoredName.Should().Be(initialName);
        }
        finally
        {
            await UndoAllReverseAsync(client, undoCallIds);
            await SaveWorkingCopyAsync(devSession);
        }
    }

    [Fact]
    public async Task Duplicate_view_supports_all_three_modes_and_captures_duplicates()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession devSession = await ConnectDevAsync();

        string suffix = Guid.NewGuid().ToString("N").Substring(0, 8);
        var undoCallIds = new List<string>();
        try
        {
            JsonElement plans = await CallJsonAsync(client, "list_views", new Dictionary<string, object?> { ["viewType"] = "FloorPlan", ["limit"] = 50 });
            long sourceId = plans.GetProperty("data").GetProperty("items").EnumerateArray()
                .First()
                .GetProperty("element").GetProperty("id").GetInt64();

            foreach (string mode in new[] { "duplicate", "withDetailing", "asDependent" })
            {
                string copyName = "BIMproxy Dup " + mode + " " + suffix;
                JsonElement dup = await CallWriteJsonAsync(client, "duplicate_view", new Dictionary<string, object?>
                {
                    ["viewId"] = sourceId,
                    ["mode"] = mode,
                    ["name"] = copyName,
                });
                undoCallIds.Add(dup.GetProperty("data").GetProperty("undo").GetProperty("callId").GetString()!);

                JsonElement dupData = dup.GetProperty("data").GetProperty("data");
                dupData.GetProperty("sourceView").GetProperty("id").GetInt64().Should().Be(sourceId);
                dupData.GetProperty("mode").GetString().Should().Be(mode);
                JsonElement dupView = dupData.GetProperty("view");
                long dupId = dupView.GetProperty("element").GetProperty("id").GetInt64();
                dupId.Should().NotBe(sourceId);
                dupView.GetProperty("name").GetString().Should().Be(copyName);

                await AssertCapturableAsync(client, dupId);
            }

            // Invalid mode refused.
            await AssertWriteErrorAsync(client, "duplicate_view", new Dictionary<string, object?>
            {
                ["viewId"] = sourceId,
                ["mode"] = "invalidMode",
            }, ErrorCodes.InvalidArguments);
        }
        finally
        {
            await UndoAllReverseAsync(client, undoCallIds);
            await SaveWorkingCopyAsync(devSession);
        }
    }

    [Fact]
    public async Task Apply_view_template_assigns_removes_and_refuses_invalid_templates()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession devSession = await ConnectDevAsync();

        string suffix = Guid.NewGuid().ToString("N").Substring(0, 8);
        var undoCallIds = new List<string>();
        try
        {
            JsonElement allViews = await CallJsonAsync(client, "list_views", new Dictionary<string, object?>
            {
                ["includeTemplates"] = true,
                ["limit"] = 500,
            });
            JsonElement[] items = allViews.GetProperty("data").GetProperty("items").EnumerateArray().ToArray();

            JsonElement existingPlan = items.First(v => !v.GetProperty("isTemplate").GetBoolean() && v.GetProperty("viewType").GetString() == "FloorPlan");
            long existingPlanId = existingPlan.GetProperty("element").GetProperty("id").GetInt64();
            long levelId = existingPlan.GetProperty("level").GetProperty("id").GetInt64();

            JsonElement created = await CallWriteJsonAsync(client, "create_view", new Dictionary<string, object?>
            {
                ["kind"] = "floorPlan",
                ["levelId"] = levelId,
                ["name"] = "BIMproxy Tpl Target " + suffix,
            });
            undoCallIds.Add(created.GetProperty("data").GetProperty("undo").GetProperty("callId").GetString()!);
            long targetViewId = created.GetProperty("data").GetProperty("data").GetProperty("view").GetProperty("element").GetProperty("id").GetInt64();

            // Passing a non-template view as templateId must fail.
            await AssertWriteErrorAsync(client, "apply_view_template", new Dictionary<string, object?>
            {
                ["viewId"] = targetViewId,
                ["templateId"] = existingPlanId,
            }, ErrorCodes.InvalidArguments);

            JsonElement? floorPlanTemplate = items
                .Where(v => v.GetProperty("isTemplate").GetBoolean() && v.GetProperty("viewType").GetString() == "FloorPlan")
                .Cast<JsonElement?>()
                .FirstOrDefault();

            if (floorPlanTemplate is { } template)
            {
                long templateId = template.GetProperty("element").GetProperty("id").GetInt64();

                // 1. Apply template to target view.
                JsonElement applied = await CallWriteJsonAsync(client, "apply_view_template", new Dictionary<string, object?>
                {
                    ["viewId"] = targetViewId,
                    ["templateId"] = templateId,
                });
                undoCallIds.Add(applied.GetProperty("data").GetProperty("undo").GetProperty("callId").GetString()!);
                JsonElement appliedData = applied.GetProperty("data").GetProperty("data");
                appliedData.GetProperty("view").GetProperty("element").GetProperty("id").GetInt64().Should().Be(targetViewId);
                appliedData.GetProperty("template").GetProperty("id").GetInt64().Should().Be(templateId);

                await AssertCapturableAsync(client, targetViewId);

                // 2. Remove template with templateId: null.
                JsonElement removed = await CallWriteJsonAsync(client, "apply_view_template", new Dictionary<string, object?>
                {
                    ["viewId"] = targetViewId,
                    ["templateId"] = null,
                });
                undoCallIds.Add(removed.GetProperty("data").GetProperty("undo").GetProperty("callId").GetString()!);
                JsonElement removedData = removed.GetProperty("data").GetProperty("data");
                removedData.GetProperty("previousTemplate").GetProperty("id").GetInt64().Should().Be(templateId);
                removedData.TryGetProperty("template", out _).Should().BeFalse();

                // 3. Create view with templateId directly.
                JsonElement withTpl = await CallWriteJsonAsync(client, "create_view", new Dictionary<string, object?>
                {
                    ["kind"] = "floorPlan",
                    ["levelId"] = levelId,
                    ["name"] = "BIMproxy With Tpl " + suffix,
                    ["templateId"] = templateId,
                });
                undoCallIds.Add(withTpl.GetProperty("data").GetProperty("undo").GetProperty("callId").GetString()!);
                withTpl.GetProperty("data").GetProperty("data").GetProperty("template").GetProperty("id").GetInt64().Should().Be(templateId);
            }

            // A template of another view type is accepted by Revit (as in its UI); BIMproxy warns the AI.
            JsonElement? otherTypeTemplate = items
                .Where(v => v.GetProperty("isTemplate").GetBoolean() && v.GetProperty("viewType").GetString() is "Elevation" or "ThreeD" or "Section")
                .Cast<JsonElement?>()
                .FirstOrDefault();
            if (otherTypeTemplate is { } otherTemplate)
            {
                CallToolResult crossType = await client.CallToolRoutedAsync("apply_view_template", new Dictionary<string, object?>
                {
                    ["viewId"] = targetViewId,
                    ["templateId"] = otherTemplate.GetProperty("element").GetProperty("id").GetInt64(),
                    ["idempotencyKey"] = "cross-type-" + Guid.NewGuid().ToString("N"),
                }, cancellationToken: TestContext.Current.CancellationToken);
                string crossText = crossType.Content.OfType<TextContentBlock>().First().Text;
                if (crossType.IsError != true)
                {
                    crossText.Should().Contain("template_view_type_differs");
                    using JsonDocument crossDoc = JsonDocument.Parse(crossText);
                    undoCallIds.Add(crossDoc.RootElement.GetProperty("data").GetProperty("undo").GetProperty("callId").GetString()!);
                }
                else
                {
                    crossText.Should().Contain(ErrorCodes.InvalidArguments);
                }
            }
        }
        finally
        {
            await UndoAllReverseAsync(client, undoCallIds);
            await SaveWorkingCopyAsync(devSession);
        }
    }

    private static async Task AssertCapturableAsync(McpClient client, long viewId)
    {
        CallToolResult capture = await client.CallToolRoutedAsync(
            "capture_view",
            new Dictionary<string, object?> { ["viewId"] = viewId, ["width"] = 256 },
            cancellationToken: TestContext.Current.CancellationToken);
        string text = capture.Content.OfType<TextContentBlock>().First().Text;
        capture.IsError.Should().NotBe(true, text);
        capture.Content.OfType<ImageContentBlock>().Should().ContainSingle();
    }

    private static async Task UndoAllReverseAsync(McpClient client, List<string> undoCallIds)
    {
        for (int i = undoCallIds.Count - 1; i >= 0; i--)
        {
            _ = await client.CallToolRoutedAsync(
                "undo_action",
                new Dictionary<string, object?>
                {
                    ["callId"] = undoCallIds[i],
                    ["idempotencyKey"] = "undo-" + Guid.NewGuid().ToString("N"),
                },
                cancellationToken: TestContext.Current.CancellationToken);
        }
    }

    private static async Task<JsonElement> CallWriteJsonAsync(McpClient client, string tool, Dictionary<string, object?> arguments)
    {
        if (!arguments.ContainsKey("idempotencyKey"))
        {
            arguments["idempotencyKey"] = tool + "-" + Guid.NewGuid().ToString("N");
        }

        return await CallJsonAsync(client, tool, arguments);
    }

    private static async Task AssertWriteErrorAsync(
        McpClient client,
        string tool,
        Dictionary<string, object?> arguments,
        string expectedCode)
    {
        if (!arguments.ContainsKey("idempotencyKey"))
        {
            arguments["idempotencyKey"] = tool + "-err-" + Guid.NewGuid().ToString("N");
        }

        CallToolResult result = await client.CallToolRoutedAsync(tool, arguments, cancellationToken: TestContext.Current.CancellationToken);
        result.IsError.Should().BeTrue();
        using JsonDocument doc = JsonDocument.Parse(result.Content.OfType<TextContentBlock>().Single().Text);
        doc.RootElement.GetProperty("error").GetProperty("code").GetString().Should().Be(expectedCode);
    }

    private static async Task<int> CountViewsAsync(McpClient client)
    {
        JsonElement views = await CallJsonAsync(client, "list_views", new Dictionary<string, object?> { ["limit"] = 500 });
        return views.GetProperty("data").GetProperty("items").GetArrayLength();
    }

    private static async Task<JsonElement> CallJsonAsync(McpClient client, string tool, Dictionary<string, object?> arguments)
    {
        CallToolResult result = await client.CallToolRoutedAsync(tool, arguments, cancellationToken: TestContext.Current.CancellationToken);
        string text = result.Content.OfType<TextContentBlock>().Single().Text;
        result.IsError.Should().NotBe(true, text);
        using JsonDocument document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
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
        Assert.SkipUnless(
            Environment.GetEnvironmentVariable("BIMPROXY_INTEGRATION") == "1",
            "Integration tests run with scripts/test.ps1 -Integration, against Revit 2027.");
        var transport = new StdioClientTransport(new StdioClientTransportOptions
        {
            Name = "bimproxy-integration",
            Command = "dotnet",
            Arguments = [Path.Combine(AppContext.BaseDirectory, "BIMproxy.Server.dll")],
        });
        return McpClient.CreateAsync(transport, cancellationToken: TestContext.Current.CancellationToken);
    }
}
