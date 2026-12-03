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
/// End-to-end Revit 2027 integration tests for <c>create_level</c>, <c>modify_level</c>,
/// <c>delete_level</c>, and <c>create_grid</c> (line and arc), on both <c>BIMproxy-Test-Levels.rvt</c>
/// and <c>BIMproxy-Test-Offset.rvt</c>.
/// </summary>
public sealed class LevelsAndGridsWriteInRevitTests
{
    private const int MaxMessageBytes = 16 * 1024 * 1024;
    private const string MutateLevelMethod = IpcProtocol.DevMethodPrefix + "mutateLevel";

    [Fact]
    public async Task Levels_and_grids_create_modify_delete_and_undo_on_levels_model()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession devSession = await ConnectDevAsync();

        JsonElement initialLevels = await CallOkAsync(client, "list_levels", new Dictionary<string, object?>());
        JsonElement initialItems = initialLevels.GetProperty("data").GetProperty("items");
        Assert.SkipUnless(
            initialItems.GetArrayLength() >= 5
            && initialItems[0].GetProperty("name").GetString() == TestModelNames.Level00
            && Math.Abs(initialItems[0].GetProperty("elevation").GetDouble()) < 0.01,
            "Levels write test requires BIMproxy-Test-Levels.rvt (level L00 at 0.0 m).");

        await SaveWorkingCopyAsync(devSession);
        long l00Id = initialItems[0].GetProperty("element").GetProperty("id").GetInt64();
        var cleanupIds = new List<long>();

        try
        {
            // 1. create_level validation: duplicate name (exact & case-variant) and unknown alias are refused.
            CallToolResult dupExact = await CallWriteRawAsync(client, "create_level", new Dictionary<string, object?>
            {
                ["name"] = TestModelNames.Level01,
                ["elevation"] = 16.0,
            });
            dupExact.IsError.Should().BeTrue();
            GetText(dupExact).Should().Contain("invalid_arguments");

            CallToolResult dupCase = await CallWriteRawAsync(client, "create_level", new Dictionary<string, object?>
            {
                ["name"] = TestModelNames.Level01.ToLowerInvariant(),
                ["elevation"] = 16.0,
            });
            dupCase.IsError.Should().BeTrue();
            GetText(dupCase).Should().Contain("invalid_arguments");

            CallToolResult unknownAlias = await CallWriteRawAsync(client, "create_level", new Dictionary<string, object?>
            {
                ["name"] = "BIMproxy PROJECT_999",
                ["elevation"] = 16.0,
            });
            unknownAlias.IsError.Should().BeTrue();
            GetText(unknownAlias).Should().Contain("unknown_alias");

            // 2. create_level dryRun previews creation without modifying the model.
            string versionBeforeCreate = initialLevels.GetProperty("modelVersion").GetString()!;
            JsonElement dryCreate = await CallWriteOkAsync(client, "create_level", new Dictionary<string, object?>
            {
                ["name"] = "BIMproxy L99",
                ["elevation"] = 16.0,
                ["dryRun"] = true,
                ["modelVersion"] = versionBeforeCreate,
            });
            dryCreate.GetProperty("modelVersion").GetString().Should().Be(versionBeforeCreate);
            dryCreate.GetProperty("data").GetProperty("dryRun").GetBoolean().Should().BeTrue();
            dryCreate.GetProperty("data").GetProperty("data").GetProperty("floorPlanView").GetProperty("id").GetInt64().Should().BeGreaterThan(0);
            dryCreate.GetProperty("data").GetProperty("undo").GetProperty("available").GetBoolean().Should().BeFalse();
            dryCreate.GetProperty("data").GetProperty("undo").GetProperty("reason").GetString().Should().Be("dry_run");

            // 3. create_level real with default createFloorPlan=true and buildingStory=false.
            JsonElement created = await CallWriteOkAsync(client, "create_level", new Dictionary<string, object?>
            {
                ["name"] = "BIMproxy L99",
                ["elevation"] = 16.0,
                ["buildingStory"] = false,
                ["modelVersion"] = versionBeforeCreate,
            });
            JsonElement createdPayload = created.GetProperty("data").GetProperty("data");
            long l99Id = createdPayload.GetProperty("level").GetProperty("element").GetProperty("id").GetInt64();
            long l99PlanId = createdPayload.GetProperty("floorPlanView").GetProperty("id").GetInt64();
            cleanupIds.Add(l99Id);

            l99Id.Should().BeGreaterThan(0);
            l99PlanId.Should().BeGreaterThan(0);
            createdPayload.GetProperty("level").GetProperty("name").GetString().Should().Be("BIMproxy L99");
            createdPayload.GetProperty("level").GetProperty("elevation").GetDouble().Should().Be(16.0);
            createdPayload.GetProperty("level").GetProperty("isBuildingStory").GetBoolean().Should().BeFalse();
            created.GetProperty("data").GetProperty("undo").GetProperty("available").GetBoolean().Should().BeTrue();

            // Verify floor plan view is on the latest project phase.
            JsonElement phases = await CallOkAsync(client, "list_phases", new Dictionary<string, object?>());
            long latestPhaseId = phases.GetProperty("data").GetProperty("items").EnumerateArray()
                .OrderBy(p => p.GetProperty("sequence").GetInt32())
                .Last()
                .GetProperty("element").GetProperty("id").GetInt64();
            JsonElement planParams = await CallOkAsync(client, "get_parameters", new Dictionary<string, object?>
            {
                ["id"] = l99PlanId,
                ["parameters"] = new[] { "VIEW_PHASE" },
            });
            planParams.GetProperty("data").GetProperty("items")[0].GetProperty("value").GetProperty("id").GetInt64()
                .Should().Be(latestPhaseId);

            // 4. create_level with createFloorPlan=false, then undo_action removes it cleanly.
            JsonElement createdNoPlan = await CallWriteOkAsync(client, "create_level", new Dictionary<string, object?>
            {
                ["name"] = "BIMproxy L98",
                ["elevation"] = 19.2,
                ["createFloorPlan"] = false,
            });
            JsonElement noPlanData = createdNoPlan.GetProperty("data");
            noPlanData.GetProperty("data").TryGetProperty("floorPlanView", out _).Should().BeFalse();
            long l98Id = noPlanData.GetProperty("data").GetProperty("level").GetProperty("element").GetProperty("id").GetInt64();
            string createL98CallId = noPlanData.GetProperty("undo").GetProperty("callId").GetString()!;

            _ = await CallWriteOkAsync(client, "undo_action", new Dictionary<string, object?> { ["callId"] = createL98CallId });
            JsonElement afterUndoL98 = await CallOkAsync(client, "list_levels", new Dictionary<string, object?>());
            afterUndoL98.GetProperty("data").GetProperty("items").EnumerateArray()
                .Select(i => i.GetProperty("element").GetProperty("id").GetInt64())
                .Should().NotContain(l98Id);

            // 5. modify_level validation, rename + move, and undo.
            CallToolResult emptyModify = await CallWriteRawAsync(client, "modify_level", new Dictionary<string, object?>
            {
                ["id"] = l99Id,
            });
            emptyModify.IsError.Should().BeTrue();
            GetText(emptyModify).Should().Contain("invalid_arguments");

            CallToolResult dupModify = await CallWriteRawAsync(client, "modify_level", new Dictionary<string, object?>
            {
                ["id"] = l99Id,
                ["name"] = TestModelNames.Level00,
            });
            dupModify.IsError.Should().BeTrue();
            GetText(dupModify).Should().Contain("invalid_arguments");

            JsonElement modified = await CallWriteOkAsync(client, "modify_level", new Dictionary<string, object?>
            {
                ["id"] = l99Id,
                ["name"] = "BIMproxy L99 Renamed",
                ["elevation"] = 17.5,
            });
            JsonElement modData = modified.GetProperty("data");
            modData.GetProperty("data").GetProperty("level").GetProperty("name").GetString().Should().Be("BIMproxy L99 Renamed");
            modData.GetProperty("data").GetProperty("level").GetProperty("elevation").GetDouble().Should().Be(17.5);
            JsonElement[] modChanges = modData.GetProperty("changes").EnumerateArray().ToArray();
            modChanges.Select(c => c.GetProperty("field").GetString()).Should().Contain(["name", "elevation"]);
            string modifyCallId = modData.GetProperty("undo").GetProperty("callId").GetString()!;

            // Undo restores both name and elevation.
            _ = await CallWriteOkAsync(client, "undo_action", new Dictionary<string, object?> { ["callId"] = modifyCallId });
            JsonElement afterUndoModify = await CallOkAsync(client, "list_levels", new Dictionary<string, object?>());
            JsonElement restoredL99 = afterUndoModify.GetProperty("data").GetProperty("items").EnumerateArray()
                .Single(i => i.GetProperty("element").GetProperty("id").GetInt64() == l99Id);
            restoredL99.GetProperty("name").GetString().Should().Be("BIMproxy L99");
            restoredL99.GetProperty("elevation").GetDouble().Should().Be(16.0);

            // 6. delete_level: plan counts hosted elements & views on L00 (refused without confirm); dryRun + confirmed delete on L99.
            CallToolResult l00Unconfirmed = await CallWriteRawAsync(client, "delete_level", new Dictionary<string, object?>
            {
                ["id"] = l00Id,
            });
            l00Unconfirmed.IsError.Should().BeTrue();
            using (JsonDocument doc = JsonDocument.Parse(GetText(l00Unconfirmed)))
            {
                JsonElement error = doc.RootElement.GetProperty("error");
                error.GetProperty("code").GetString().Should().Be("confirmation_required");
                error.GetProperty("details").GetProperty("reversible").GetString().Should().Be("false");
                string summary = error.GetProperty("details").GetProperty("summary").GetString()!;
                summary.Should().Contain("view(s)").And.Contain("hosted element(s)");
                summary.Should().NotContain("0 hosted element(s)", "the L00 test level hosts test walls W-01 and W-02");
            }

            // Dry run on L99 skips confirmation and reports the associated floor plan view.
            JsonElement dryDelete = await CallWriteOkAsync(client, "delete_level", new Dictionary<string, object?>
            {
                ["id"] = l99Id,
                ["dryRun"] = true,
            });
            dryDelete.GetProperty("data").GetProperty("dryRun").GetBoolean().Should().BeTrue();
            dryDelete.GetProperty("data").GetProperty("data").GetProperty("viewsCount").GetInt32().Should().BeGreaterThanOrEqualTo(1);
            dryDelete.GetProperty("data").GetProperty("data").GetProperty("deletedCount").GetInt32().Should().BeGreaterThanOrEqualTo(2);

            // Real delete without confirm -> confirmation_required.
            CallToolResult l99Unconfirmed = await CallWriteRawAsync(client, "delete_level", new Dictionary<string, object?>
            {
                ["id"] = l99Id,
            });
            l99Unconfirmed.IsError.Should().BeTrue();
            GetText(l99Unconfirmed).Should().Contain("confirmation_required");

            // Real delete with confirm: true succeeds and removes L99.
            JsonElement deleted = await CallWriteOkAsync(client, "delete_level", new Dictionary<string, object?>
            {
                ["id"] = l99Id,
                ["confirm"] = true,
            });
            cleanupIds.Remove(l99Id);
            deleted.GetProperty("data").GetProperty("data").GetProperty("deletedCount").GetInt32().Should().BeGreaterThanOrEqualTo(2);
            deleted.GetProperty("data").GetProperty("data").GetProperty("viewsCount").GetInt32().Should().BeGreaterThanOrEqualTo(1);
            deleted.GetProperty("data").GetProperty("undo").GetProperty("available").GetBoolean().Should().BeFalse();
            deleted.GetProperty("data").GetProperty("undo").GetProperty("reason").GetString().Should().Be("contains_deletions");

            JsonElement afterDelete = await CallOkAsync(client, "list_levels", new Dictionary<string, object?>());
            afterDelete.GetProperty("data").GetProperty("items").EnumerateArray()
                .Select(i => i.GetProperty("element").GetProperty("id").GetInt64())
                .Should().NotContain(l99Id);

            // 7. create_grid: validation (duplicate name, ambiguous geometry, full circle).
            foreach (Dictionary<string, object?> invalidGrid in new[]
            {
                new Dictionary<string, object?> { ["name"] = "A", ["start"] = new[] { 0.0, 5.0 }, ["end"] = new[] { 10.0, 5.0 } },
                new Dictionary<string, object?> { ["name"] = "a", ["start"] = new[] { 0.0, 5.0 }, ["end"] = new[] { 10.0, 5.0 } },
                new Dictionary<string, object?> { ["name"] = "BAD1" },
                new Dictionary<string, object?>
                {
                    ["name"] = "BAD2",
                    ["start"] = new[] { 0.0, 0.0 },
                    ["end"] = new[] { 10.0, 0.0 },
                    ["arc"] = new Dictionary<string, object?> { ["center"] = new[] { 0.0, 0.0 }, ["radius"] = 5.0, ["startAngle"] = 0.0, ["endAngle"] = 90.0 },
                },
                new Dictionary<string, object?>
                {
                    ["name"] = "BAD3",
                    ["arc"] = new Dictionary<string, object?> { ["center"] = new[] { 0.0, 0.0 }, ["radius"] = 5.0, ["startAngle"] = 0.0, ["endAngle"] = 360.0 },
                },
            })
            {
                CallToolResult bad = await CallWriteRawAsync(client, "create_grid", invalidGrid);
                bad.IsError.Should().BeTrue();
                GetText(bad).Should().Contain("invalid_arguments");
            }

            // 8. create_grid: straight line grid "B" and undo.
            JsonElement straightGrid = await CallWriteOkAsync(client, "create_grid", new Dictionary<string, object?>
            {
                ["name"] = "B",
                ["start"] = new[] { 0.0, 10.0 },
                ["end"] = new[] { 20.0, 10.0 },
            });
            JsonElement straightPayload = straightGrid.GetProperty("data").GetProperty("data");
            long gridBId = straightPayload.GetProperty("grid").GetProperty("element").GetProperty("id").GetInt64();
            cleanupIds.Add(gridBId);
            straightPayload.GetProperty("grid").GetProperty("name").GetString().Should().Be("B");
            straightPayload.GetProperty("grid").GetProperty("isCurved").GetBoolean().Should().BeFalse();
            straightPayload.GetProperty("grid").GetProperty("length").GetDouble().Should().BeApproximately(20.0, 0.001);
            straightPayload.GetProperty("curve").GetProperty("kind").GetString().Should().Be("line");

            JsonElement gridBGeom = await CallOkAsync(client, "get_element_geometry", new Dictionary<string, object?>
            {
                ["ids"] = new[] { gridBId },
                ["frame"] = "project",
                ["detail"] = "location",
            });
            JsonElement[] gridBPts = gridBGeom.GetProperty("data").GetProperty("elements")[0]
                .GetProperty("geometry").GetProperty("location").GetProperty("curve").GetProperty("points")
                .EnumerateArray().ToArray();
            gridBPts[0].GetProperty("x").GetDouble().Should().BeApproximately(0.0, 0.001);
            gridBPts[0].GetProperty("y").GetDouble().Should().BeApproximately(10.0, 0.001);
            gridBPts[1].GetProperty("x").GetDouble().Should().BeApproximately(20.0, 0.001);
            gridBPts[1].GetProperty("y").GetDouble().Should().BeApproximately(10.0, 0.001);

            string gridBCallId = straightGrid.GetProperty("data").GetProperty("undo").GetProperty("callId").GetString()!;
            _ = await CallWriteOkAsync(client, "undo_action", new Dictionary<string, object?> { ["callId"] = gridBCallId });
            cleanupIds.Remove(gridBId);

            // 9. create_grid: circular arc grid "R1" and undo.
            JsonElement arcGrid = await CallWriteOkAsync(client, "create_grid", new Dictionary<string, object?>
            {
                ["name"] = "R1",
                ["arc"] = new Dictionary<string, object?>
                {
                    ["center"] = new[] { 5.0, 5.0 },
                    ["radius"] = 10.0,
                    ["startAngle"] = 0.0,
                    ["endAngle"] = 90.0,
                },
            });
            JsonElement arcPayload = arcGrid.GetProperty("data").GetProperty("data");
            long gridR1Id = arcPayload.GetProperty("grid").GetProperty("element").GetProperty("id").GetInt64();
            cleanupIds.Add(gridR1Id);
            arcPayload.GetProperty("grid").GetProperty("name").GetString().Should().Be("R1");
            arcPayload.GetProperty("grid").GetProperty("isCurved").GetBoolean().Should().BeTrue();
            arcPayload.GetProperty("grid").GetProperty("length").GetDouble().Should().BeApproximately(10.0 * Math.PI / 2.0, 0.002);
            JsonElement arcCurve = arcPayload.GetProperty("curve");
            arcCurve.GetProperty("kind").GetString().Should().Be("arc");
            arcCurve.GetProperty("center").GetProperty("x").GetDouble().Should().BeApproximately(5.0, 0.001);
            arcCurve.GetProperty("center").GetProperty("y").GetDouble().Should().BeApproximately(5.0, 0.001);
            arcCurve.GetProperty("radius").GetDouble().Should().BeApproximately(10.0, 0.001);
            arcCurve.GetProperty("start").GetProperty("x").GetDouble().Should().BeApproximately(15.0, 0.001);
            arcCurve.GetProperty("start").GetProperty("y").GetDouble().Should().BeApproximately(5.0, 0.001);
            arcCurve.GetProperty("end").GetProperty("x").GetDouble().Should().BeApproximately(5.0, 0.001);
            arcCurve.GetProperty("end").GetProperty("y").GetDouble().Should().BeApproximately(15.0, 0.001);

            string gridR1CallId = arcGrid.GetProperty("data").GetProperty("undo").GetProperty("callId").GetString()!;
            _ = await CallWriteOkAsync(client, "undo_action", new Dictionary<string, object?> { ["callId"] = gridR1CallId });
            cleanupIds.Remove(gridR1Id);

            // Grids list returned to its original 2 grids.
            JsonElement finalGrids = await CallOkAsync(client, "list_grids", new Dictionary<string, object?>());
            finalGrids.GetProperty("data").GetProperty("totalCount").GetInt32().Should().Be(2);
        }
        finally
        {
            if (cleanupIds.Count > 0)
            {
                _ = await CallWriteRawAsync(client, "delete_elements", new Dictionary<string, object?>
                {
                    ["ids"] = cleanupIds.ToArray(),
                    ["confirm"] = true,
                });
            }

            await SaveWorkingCopyAsync(devSession);
        }
    }

    [Fact]
    public async Task Levels_and_grids_respect_project_coordinate_frame_on_offset_model()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession devSession = await ConnectDevAsync();

        JsonElement initialLevels = await CallOkAsync(client, "list_levels", new Dictionary<string, object?>());
        double l00Elevation = initialLevels.GetProperty("data").GetProperty("items")[0].GetProperty("elevation").GetDouble();
        Assert.SkipUnless(
            Math.Abs(l00Elevation - (-10.0)) < 0.01,
            "Offset write test requires BIMproxy-Test-Offset.rvt (scripts/start-revit.ps1 -Model BIMproxy-Test-Offset.rvt).");

        await SaveWorkingCopyAsync(devSession);
        var cleanupIds = new List<long>();

        try
        {
            // 1. Level created at +5.0 m in project frame (= +15.0 m internal since Project Base Point Z = +10.0 m).
            JsonElement createdLevel = await CallWriteOkAsync(client, "create_level", new Dictionary<string, object?>
            {
                ["name"] = "BIMproxy Offset Level",
                ["elevation"] = 5.0,
                ["createFloorPlan"] = false,
            });
            long offsetLevelId = createdLevel.GetProperty("data").GetProperty("data")
                .GetProperty("level").GetProperty("element").GetProperty("id").GetInt64();
            cleanupIds.Add(offsetLevelId);

            createdLevel.GetProperty("data").GetProperty("data").GetProperty("level").GetProperty("elevation").GetDouble()
                .Should().BeApproximately(5.0, 0.001);

            JsonElement levelsAfterCreate = await CallOkAsync(client, "list_levels", new Dictionary<string, object?>());
            levelsAfterCreate.GetProperty("data").GetProperty("items").EnumerateArray()
                .Single(l => l.GetProperty("element").GetProperty("id").GetInt64() == offsetLevelId)
                .GetProperty("elevation").GetDouble().Should().BeApproximately(5.0, 0.001);

            // 2. Move the level to +8.5 m in project frame (= +18.5 m internal) and verify via list_levels.
            JsonElement movedLevel = await CallWriteOkAsync(client, "modify_level", new Dictionary<string, object?>
            {
                ["id"] = offsetLevelId,
                ["elevation"] = 8.5,
            });
            movedLevel.GetProperty("data").GetProperty("data").GetProperty("level").GetProperty("elevation").GetDouble()
                .Should().BeApproximately(8.5, 0.001);

            JsonElement levelsAfterMove = await CallOkAsync(client, "list_levels", new Dictionary<string, object?>());
            levelsAfterMove.GetProperty("data").GetProperty("items").EnumerateArray()
                .Single(l => l.GetProperty("element").GetProperty("id").GetInt64() == offsetLevelId)
                .GetProperty("elevation").GetDouble().Should().BeApproximately(8.5, 0.001);

            // Clean up level via delete_level with confirm: true.
            _ = await CallWriteOkAsync(client, "delete_level", new Dictionary<string, object?>
            {
                ["id"] = offsetLevelId,
                ["confirm"] = true,
            });
            cleanupIds.Remove(offsetLevelId);

            // 3. Straight grid in project frame: Z = 0 in project frame, Z = +10.0 m in internal frame.
            JsonElement straightGrid = await CallWriteOkAsync(client, "create_grid", new Dictionary<string, object?>
            {
                ["name"] = "OB",
                ["start"] = new[] { 2.0, 3.0 },
                ["end"] = new[] { 12.0, 3.0 },
            });
            long gridId = straightGrid.GetProperty("data").GetProperty("data")
                .GetProperty("grid").GetProperty("element").GetProperty("id").GetInt64();
            cleanupIds.Add(gridId);

            JsonElement projGeom = await CallOkAsync(client, "get_element_geometry", new Dictionary<string, object?>
            {
                ["ids"] = new[] { gridId },
                ["frame"] = "project",
                ["detail"] = "location",
            });
            JsonElement intGeom = await CallOkAsync(client, "get_element_geometry", new Dictionary<string, object?>
            {
                ["ids"] = new[] { gridId },
                ["frame"] = "internal",
                ["detail"] = "location",
            });

            JsonElement[] projPts = projGeom.GetProperty("data").GetProperty("elements")[0]
                .GetProperty("geometry").GetProperty("location").GetProperty("curve").GetProperty("points")
                .EnumerateArray().ToArray();
            JsonElement[] intPts = intGeom.GetProperty("data").GetProperty("elements")[0]
                .GetProperty("geometry").GetProperty("location").GetProperty("curve").GetProperty("points")
                .EnumerateArray().ToArray();

            projPts[0].GetProperty("x").GetDouble().Should().BeApproximately(2.0, 0.001);
            projPts[0].GetProperty("y").GetDouble().Should().BeApproximately(3.0, 0.001);
            // Revit keeps grid curves at its own internal Z (a grid spans every level): only the frame offset is checked.
            projPts[0].GetProperty("z").GetDouble().Should().BeApproximately(intPts[0].GetProperty("z").GetDouble() - 10.0, 0.001);

            string straightCallId = straightGrid.GetProperty("data").GetProperty("undo").GetProperty("callId").GetString()!;
            _ = await CallWriteOkAsync(client, "undo_action", new Dictionary<string, object?> { ["callId"] = straightCallId });
            cleanupIds.Remove(gridId);

            // 4. Arc grid in project frame: Z = 0 in project frame, Z = +10.0 m in internal frame.
            JsonElement arcGrid = await CallWriteOkAsync(client, "create_grid", new Dictionary<string, object?>
            {
                ["name"] = "OR1",
                ["arc"] = new Dictionary<string, object?>
                {
                    ["center"] = new[] { 4.0, 6.0 },
                    ["radius"] = 5.0,
                    ["startAngle"] = 0.0,
                    ["endAngle"] = 90.0,
                },
            });
            long arcId = arcGrid.GetProperty("data").GetProperty("data")
                .GetProperty("grid").GetProperty("element").GetProperty("id").GetInt64();
            cleanupIds.Add(arcId);

            JsonElement arcProjGeom = await CallOkAsync(client, "get_element_geometry", new Dictionary<string, object?>
            {
                ["ids"] = new[] { arcId },
                ["frame"] = "project",
                ["detail"] = "location",
            });
            JsonElement arcIntGeom = await CallOkAsync(client, "get_element_geometry", new Dictionary<string, object?>
            {
                ["ids"] = new[] { arcId },
                ["frame"] = "internal",
                ["detail"] = "location",
            });

            JsonElement arcProjCurve = arcProjGeom.GetProperty("data").GetProperty("elements")[0]
                .GetProperty("geometry").GetProperty("location").GetProperty("curve");
            JsonElement arcIntCurve = arcIntGeom.GetProperty("data").GetProperty("elements")[0]
                .GetProperty("geometry").GetProperty("location").GetProperty("curve");

            arcProjCurve.GetProperty("center").GetProperty("x").GetDouble().Should().BeApproximately(4.0, 0.001);
            arcProjCurve.GetProperty("center").GetProperty("y").GetDouble().Should().BeApproximately(6.0, 0.001);
            arcProjCurve.GetProperty("radius").GetDouble().Should().BeApproximately(5.0, 0.001);
            arcProjCurve.GetProperty("center").GetProperty("z").GetDouble().Should().BeApproximately(arcIntCurve.GetProperty("center").GetProperty("z").GetDouble() - 10.0, 0.001);

            string arcCallId = arcGrid.GetProperty("data").GetProperty("undo").GetProperty("callId").GetString()!;
            _ = await CallWriteOkAsync(client, "undo_action", new Dictionary<string, object?> { ["callId"] = arcCallId });
            cleanupIds.Remove(arcId);
        }
        finally
        {
            if (cleanupIds.Count > 0)
            {
                _ = await CallWriteRawAsync(client, "delete_elements", new Dictionary<string, object?>
                {
                    ["ids"] = cleanupIds.ToArray(),
                    ["confirm"] = true,
                });
            }

            await SaveWorkingCopyAsync(devSession);
        }
    }

    private static string GetText(CallToolResult result) =>
        result.Content.OfType<TextContentBlock>().Single().Text;

    private static Task<CallToolResult> CallWriteRawAsync(McpClient client, string tool, Dictionary<string, object?> arguments)
    {
        if (!arguments.ContainsKey("idempotencyKey"))
        {
            arguments["idempotencyKey"] = "test-" + Guid.NewGuid().ToString("N");
        }

        return client.CallToolRoutedAsync(tool, arguments, cancellationToken: TestContext.Current.CancellationToken).AsTask();
    }

    private static async Task<JsonElement> CallWriteOkAsync(McpClient client, string tool, Dictionary<string, object?> arguments)
    {
        CallToolResult result = await CallWriteRawAsync(client, tool, arguments);
        string text = GetText(result);
        result.IsError.Should().NotBe(true, text);
        using JsonDocument doc = JsonDocument.Parse(text);
        return doc.RootElement.Clone();
    }

    private static async Task<JsonElement> CallOkAsync(McpClient client, string tool, Dictionary<string, object?> arguments)
    {
        CallToolResult result = await client.CallToolRoutedAsync(tool, arguments, cancellationToken: TestContext.Current.CancellationToken);
        string text = GetText(result);
        result.IsError.Should().NotBe(true, text);
        using JsonDocument doc = JsonDocument.Parse(text);
        return doc.RootElement.Clone();
    }

    private static async Task SaveWorkingCopyAsync(ClientSession session)
    {
        using JsonDocument doc = JsonDocument.Parse("{\"action\":\"save\"}");
        _ = await session.Connection.SendRequestAsync(MutateLevelMethod, doc.RootElement, TestContext.Current.CancellationToken);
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
