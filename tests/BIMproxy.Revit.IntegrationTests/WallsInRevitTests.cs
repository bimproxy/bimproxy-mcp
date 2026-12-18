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
/// End-to-end Revit 2027 integration tests for <c>create_wall</c> and <c>modify_wall</c>
/// on <c>BIMproxy-Test-Building.rvt</c> and <c>BIMproxy-Test-Offset.rvt</c>.
/// </summary>
public sealed class WallsInRevitTests
{
    private const string ListTestWallsMethod = IpcProtocol.DevMethodPrefix + "listTestWalls";

    [Fact]
    public async Task Building_model_creates_rectangle_polyline_type_by_name_errors_and_modifies_walls()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession devSession = await ConnectDevAsync();

        JsonElement levelsResp = await CallSuccessAsync(client, "list_levels", new Dictionary<string, object?>());
        JsonElement[] levels = levelsResp.GetProperty("data").GetProperty("items").EnumerateArray().ToArray();
        JsonElement? levelL01 = levels.FirstOrDefault(l => l.GetProperty("name").GetString() == "B L01");
        Assert.SkipUnless(levelL01.Value.ValueKind == JsonValueKind.Object, "Requires BIMproxy-Test-Building.rvt (level B L01).");

        long levelL01Id = levelL01.Value.GetProperty("element").GetProperty("id").GetInt64();
        long levelRoofId = levels.Single(l => l.GetProperty("name").GetString() == "B Roof").GetProperty("element").GetProperty("id").GetInt64();

        // Discover existing exterior walls on B L01 (B-L01-W1..W4) and their wall type + location lines.
        (long Id, string UniqueId, string Mark)[] existingWalls = await ListTestWallsAsync(devSession);
        long[] existingOuterIds = new[] { "B-L01-W1", "B-L01-W2", "B-L01-W3", "B-L01-W4" }
            .Select(mark => existingWalls.Single(w => w.Mark == mark).Id)
            .ToArray();

        JsonElement existingMeta = await CallSuccessAsync(client, "get_element", new Dictionary<string, object?> { ["ids"] = existingOuterIds });
        long existingWallTypeId = existingMeta.GetProperty("data").GetProperty("elements")[0].GetProperty("typeId").GetInt64();

        JsonElement existingGeom = await CallSuccessAsync(client, "get_element_geometry", new Dictionary<string, object?>
        {
            ["ids"] = existingOuterIds,
            ["frame"] = "project",
            ["detail"] = "location",
        });
        ((double X, double Y, double Z) Start, (double X, double Y, double Z) End)[] existingLines = existingGeom
            .GetProperty("data")
            .GetProperty("elements")
            .EnumerateArray()
            .Select(e => ReadLine(e.GetProperty("geometry").GetProperty("location").GetProperty("curve")))
            .ToArray();

        // Discover basic wall types in the model (used for typeName resolution and modify_wall type switching).
        JsonElement typesResp = await CallSuccessAsync(client, "list_types", new Dictionary<string, object?>
        {
            ["category"] = "OST_Walls",
            ["limit"] = 200,
        });
        JsonElement[] allWallTypes = typesResp.GetProperty("data").GetProperty("items").EnumerateArray().ToArray();
        JsonElement existingTypeEntry = allWallTypes.Single(t => t.GetProperty("element").GetProperty("id").GetInt64() == existingWallTypeId);
        string existingTypeName = existingTypeEntry.GetProperty("name").GetString()!;
        string existingFamilyName = existingTypeEntry.GetProperty("familyName").GetString()!;
        JsonElement? alternateBasicType = allWallTypes.FirstOrDefault(t =>
            t.GetProperty("familyName").GetString() == existingFamilyName
            && t.GetProperty("element").GetProperty("id").GetInt64() != existingWallTypeId);

        var createdIdsToCleanup = new List<long>();
        var pendingUndos = new List<string>();
        await SaveAsync(devSession);
        int wallCountBefore = (await ListTestWallsAsync(devSession)).Length;

        try
        {
            // 1. Dry run of closed 20 x 12 m rectangle on B L01 returns 4 walls and modifies nothing.
            JsonElement dryRect = await CallSuccessAsync(client, "create_wall", new Dictionary<string, object?>
            {
                ["points"] = new[]
                {
                    new[] { 0.0, 0.0 },
                    new[] { 20.0, 0.0 },
                    new[] { 20.0, 12.0 },
                    new[] { 0.0, 12.0 },
                },
                ["closed"] = true,
                ["typeId"] = existingWallTypeId,
                ["baseLevelId"] = levelL01Id,
                ["height"] = 3.2,
                ["dryRun"] = true,
                ["idempotencyKey"] = NewKey("dry-rect"),
            });

            dryRect.GetProperty("units").GetProperty("coordinates").GetString().Should().Be("project");
            JsonElement dryData = dryRect.GetProperty("data");
            dryData.GetProperty("dryRun").GetBoolean().Should().BeTrue();
            dryData.GetProperty("undo").GetProperty("available").GetBoolean().Should().BeFalse();
            dryData.GetProperty("data").GetProperty("walls").GetArrayLength().Should().Be(4);
            (await ListTestWallsAsync(devSession)).Length.Should().Be(wallCountBefore, "dryRun must roll back cleanly");

            // 2. Real closed 20 x 12 m rectangle on B L01 matching the 4 existing outer walls (compare location lines).
            JsonElement rectResp = await CallSuccessAsync(client, "create_wall", new Dictionary<string, object?>
            {
                ["points"] = new[]
                {
                    new[] { 0.0, 0.0 },
                    new[] { 20.0, 0.0 },
                    new[] { 20.0, 12.0 },
                    new[] { 0.0, 12.0 },
                },
                ["closed"] = true,
                ["typeId"] = existingWallTypeId,
                ["baseLevelId"] = levelL01Id,
                ["height"] = 3.2,
                ["idempotencyKey"] = NewKey("create-rect"),
            });

            JsonElement rectWriteData = rectResp.GetProperty("data");
            rectWriteData.GetProperty("dryRun").GetBoolean().Should().BeFalse();
            string rectCallId = rectWriteData.GetProperty("undo").GetProperty("callId").GetString()!;
            JsonElement[] rectWalls = rectWriteData.GetProperty("data").GetProperty("walls").EnumerateArray().ToArray();
            rectWalls.Should().HaveCount(4);
            long[] rectWallIds = rectWalls.Select(w => w.GetProperty("element").GetProperty("id").GetInt64()).ToArray();
            createdIdsToCleanup.AddRange(rectWallIds);
            pendingUndos.Add(rectCallId);

            for (int i = 0; i < 4; i++)
            {
                ((double X, double Y, double Z) Start, (double X, double Y, double Z) End) createdLine = ReadLine(rectWalls[i].GetProperty("locationCurve"));
                AssertLineApproximatelyEquals(createdLine, existingLines[i], tolerance: 0.01);
            }

            // Undo the 4-wall rectangle cleanly via undo_action.
            _ = await CallSuccessAsync(client, "undo_action", new Dictionary<string, object?>
            {
                ["callId"] = rectCallId,
                ["idempotencyKey"] = NewKey("undo-rect"),
            });
            _ = pendingUndos.Remove(rectCallId);
            foreach (long id in rectWallIds)
            {
                _ = createdIdsToCleanup.Remove(id);
            }

            (await ListTestWallsAsync(devSession)).Length.Should().Be(wallCountBefore);

            // 3. Open polyline (3 points -> 2 joined walls) with topLevelId, offsets, structural, and non-centerline locationLine.
            JsonElement polyResp = await CallSuccessAsync(client, "create_wall", new Dictionary<string, object?>
            {
                ["points"] = new[]
                {
                    new[] { 2.0, 2.0 },
                    new[] { 6.0, 2.0 },
                    new[] { 6.0, 5.0 },
                },
                ["closed"] = false,
                ["typeId"] = existingWallTypeId,
                ["baseLevelId"] = levelL01Id,
                ["topLevelId"] = levelRoofId,
                ["baseOffset"] = 0.1,
                ["topOffset"] = -0.2,
                ["structural"] = true,
                ["locationLine"] = "finish_face_exterior",
                ["idempotencyKey"] = NewKey("create-poly"),
            });

            JsonElement polyWriteData = polyResp.GetProperty("data");
            string polyCallId = polyWriteData.GetProperty("undo").GetProperty("callId").GetString()!;
            JsonElement[] polyWalls = polyWriteData.GetProperty("data").GetProperty("walls").EnumerateArray().ToArray();
            polyWalls.Should().HaveCount(2);
            long[] polyWallIds = polyWalls.Select(w => w.GetProperty("element").GetProperty("id").GetInt64()).ToArray();
            createdIdsToCleanup.AddRange(polyWallIds);
            pendingUndos.Add(polyCallId);

            polyWalls[0].GetProperty("structural").GetBoolean().Should().BeTrue();
            polyWalls[0].GetProperty("locationLine").GetString().Should().Be("finish_face_exterior");
            polyWalls[0].GetProperty("baseOffset").GetDouble().Should().BeApproximately(0.1, 0.001);
            polyWalls[0].GetProperty("topOffset").GetDouble().Should().BeApproximately(-0.2, 0.001);
            polyWalls[0].GetProperty("topLevelId").GetProperty("id").GetInt64().Should().Be(levelRoofId);
            polyWalls[0].GetProperty("height").GetDouble().Should().BeApproximately(2.9, 0.005);

            // The exterior face lies on the path; Revit keeps the location curve on the wall centre, half a thickness off it.
            if (polyResp.TryGetProperty("warnings", out JsonElement polyWarnings))
            {
                polyWarnings.EnumerateArray().Select(w => w.GetProperty("code").GetString()).Should().NotContain("value_not_applied");
            }

            double half = polyWalls[0].GetProperty("width").GetDouble() / 2.0;
            half.Should().BeGreaterThan(0.01);
            ((double X, double Y, double Z) Start, (double X, double Y, double Z) End) first = ReadLine(polyWalls[0].GetProperty("locationCurve"));
            ((double X, double Y, double Z) Start, (double X, double Y, double Z) End) second = ReadLine(polyWalls[1].GetProperty("locationCurve"));
            Math.Abs(first.Start.Y - 2.0).Should().BeApproximately(half, 0.002);
            AssertLineApproximatelyEquals(first, ((2.0, first.Start.Y, 3.2), (second.Start.X, first.Start.Y, 3.2)), tolerance: 0.01);
            Math.Abs(second.Start.X - 6.0).Should().BeApproximately(half, 0.002);
            AssertLineApproximatelyEquals(second, ((second.Start.X, first.Start.Y, 3.2), (second.Start.X, 5.0, 3.2)), tolerance: 0.01);

            // 4. Create wall by typeName (case-insensitive).
            JsonElement byNameResp = await CallSuccessAsync(client, "create_wall", new Dictionary<string, object?>
            {
                ["points"] = new[]
                {
                    new[] { 10.0, 2.0 },
                    new[] { 14.0, 2.0 },
                },
                ["typeName"] = existingTypeName.ToUpperInvariant(),
                ["baseLevelId"] = levelL01Id,
                ["height"] = 2.6,
                ["idempotencyKey"] = NewKey("create-by-name"),
            });

            JsonElement byNameWriteData = byNameResp.GetProperty("data");
            string byNameCallId = byNameWriteData.GetProperty("undo").GetProperty("callId").GetString()!;
            JsonElement byNameWall = byNameWriteData.GetProperty("data").GetProperty("walls")[0];
            long byNameWallId = byNameWall.GetProperty("element").GetProperty("id").GetInt64();
            createdIdsToCleanup.Add(byNameWallId);
            pendingUndos.Add(byNameCallId);
            byNameWall.GetProperty("typeId").GetProperty("id").GetInt64().Should().Be(existingWallTypeId);
            byNameWall.GetProperty("height").GetDouble().Should().BeApproximately(2.6, 0.005);

            // 5. Unknown wall type returns invalid_arguments with availableTypes listed and no canary leak.
            CallToolResult unknownTypeResult = await client.CallToolRoutedAsync(
                "create_wall",
                new Dictionary<string, object?>
                {
                    ["points"] = new[]
                    {
                        new[] { 0.0, 0.0 },
                        new[] { 4.0, 0.0 },
                    },
                    ["typeName"] = "NonExistent Wall Type 9999mm",
                    ["baseLevelId"] = levelL01Id,
                    ["height"] = 3.0,
                    ["idempotencyKey"] = NewKey("unknown-type"),
                },
                cancellationToken: TestContext.Current.CancellationToken);
            unknownTypeResult.IsError.Should().BeTrue();
            string unknownTypeJson = unknownTypeResult.Content.OfType<TextContentBlock>().Single().Text;
            unknownTypeJson.Should().NotContainEquivalentOf("Canary").And.NotContainEquivalentOf("Canari");
            using (JsonDocument errDoc = JsonDocument.Parse(unknownTypeJson))
            {
                JsonElement err = errDoc.RootElement.GetProperty("error");
                err.GetProperty("code").GetString().Should().Be("invalid_arguments");
                err.GetProperty("details").GetProperty("availableTypes").GetString().Should().Contain(existingTypeName);
            }

            // 6. modify_wall: change height (detach top constraint), baseOffset, flip, and type (if alternate exists).
            var modifyArgs = new Dictionary<string, object?>
            {
                ["ids"] = polyWallIds,
                ["height"] = 2.8,
                ["baseOffset"] = 0.25,
                ["flip"] = true,
                ["idempotencyKey"] = NewKey("modify-poly"),
            };
            long expectedTypeAfterModify = existingWallTypeId;
            if (alternateBasicType.Value.ValueKind == JsonValueKind.Object)
            {
                expectedTypeAfterModify = alternateBasicType.Value.GetProperty("element").GetProperty("id").GetInt64();
                modifyArgs["typeId"] = expectedTypeAfterModify;
            }

            JsonElement modResp = await CallSuccessAsync(client, "modify_wall", modifyArgs);
            JsonElement modWriteData = modResp.GetProperty("data");
            string modCallId = modWriteData.GetProperty("undo").GetProperty("callId").GetString()!;
            pendingUndos.Add(modCallId);
            JsonElement[] modWalls = modWriteData.GetProperty("data").GetProperty("walls").EnumerateArray().ToArray();
            modWalls.Should().HaveCount(2);
            foreach (JsonElement w in modWalls)
            {
                w.GetProperty("typeId").GetProperty("id").GetInt64().Should().Be(expectedTypeAfterModify);
                w.GetProperty("height").GetDouble().Should().BeApproximately(2.8, 0.005);
                w.GetProperty("baseOffset").GetDouble().Should().BeApproximately(0.25, 0.001);
                w.GetProperty("flipped").GetBoolean().Should().BeTrue();
                w.TryGetProperty("topLevelId", out _).Should().BeFalse("height detaches topLevelId");
            }

            modWriteData.GetProperty("changes").GetArrayLength().Should().BeGreaterThan(0);

            // Undo modify_wall -> restores original type, topLevelId (B Roof), topOffset (-0.2), baseOffset (0.1), flipped=false.
            _ = await CallSuccessAsync(client, "undo_action", new Dictionary<string, object?>
            {
                ["callId"] = modCallId,
                ["idempotencyKey"] = NewKey("undo-modify-poly"),
            });
            _ = pendingUndos.Remove(modCallId);

            // Switch the unconnected byName wall to top-constrained (topLevelId + topOffset) and undo it too.
            JsonElement constrainResp = await CallSuccessAsync(client, "modify_wall", new Dictionary<string, object?>
            {
                ["ids"] = new[] { byNameWallId },
                ["topLevelId"] = levelRoofId,
                ["topOffset"] = -0.15,
                ["idempotencyKey"] = NewKey("modify-constrain"),
            });
            JsonElement constrainedWall = constrainResp.GetProperty("data").GetProperty("data").GetProperty("walls")[0];
            constrainedWall.GetProperty("topLevelId").GetProperty("id").GetInt64().Should().Be(levelRoofId);
            constrainedWall.GetProperty("topOffset").GetDouble().Should().BeApproximately(-0.15, 0.001);
            string constrainCallId = constrainResp.GetProperty("data").GetProperty("undo").GetProperty("callId").GetString()!;
            pendingUndos.Add(constrainCallId);

            _ = await CallSuccessAsync(client, "undo_action", new Dictionary<string, object?>
            {
                ["callId"] = constrainCallId,
                ["idempotencyKey"] = NewKey("undo-modify-constrain"),
            });
            _ = pendingUndos.Remove(constrainCallId);

            // Clean up created walls via undo_action.
            _ = await CallSuccessAsync(client, "undo_action", new Dictionary<string, object?>
            {
                ["callId"] = byNameCallId,
                ["idempotencyKey"] = NewKey("undo-by-name"),
            });
            _ = pendingUndos.Remove(byNameCallId);
            _ = createdIdsToCleanup.Remove(byNameWallId);

            _ = await CallSuccessAsync(client, "undo_action", new Dictionary<string, object?>
            {
                ["callId"] = polyCallId,
                ["idempotencyKey"] = NewKey("undo-poly"),
            });
            _ = pendingUndos.Remove(polyCallId);
            foreach (long id in polyWallIds)
            {
                _ = createdIdsToCleanup.Remove(id);
            }

            (await ListTestWallsAsync(devSession)).Length.Should().Be(wallCountBefore, "every wall of the test was undone");
        }
        finally
        {
            // A failed assertion skips the undos above: undo what is left, newest first, so later tests see the 12 walls.
            for (int i = pendingUndos.Count - 1; i >= 0; i--)
            {
                _ = await client.CallToolRoutedAsync(
                    "undo_action",
                    new Dictionary<string, object?> { ["callId"] = pendingUndos[i], ["idempotencyKey"] = NewKey("cleanup-undo-" + i) },
                    cancellationToken: TestContext.Current.CancellationToken);
            }

            HashSet<long> remaining = (await ListTestWallsAsync(devSession)).Select(w => w.Id).ToHashSet();
            long[] leftovers = createdIdsToCleanup.Where(remaining.Contains).ToArray();
            if (leftovers.Length > 0)
            {
                _ = await client.CallToolRoutedAsync(
                    "delete_elements",
                    new Dictionary<string, object?>
                    {
                        ["ids"] = leftovers,
                        ["confirm"] = true,
                        ["idempotencyKey"] = NewKey("cleanup-building"),
                    },
                    cancellationToken: TestContext.Current.CancellationToken);
            }

            await SaveAsync(devSession);
        }
    }

    [Fact]
    public async Task Offset_model_create_wall_uses_project_coordinates_accurately()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession devSession = await ConnectDevAsync();

        JsonElement levelsResp = await CallSuccessAsync(client, "list_levels", new Dictionary<string, object?>());
        JsonElement firstLevel = levelsResp.GetProperty("data").GetProperty("items")[0];
        double l00Elevation = firstLevel.GetProperty("elevation").GetDouble();
        Assert.SkipUnless(Math.Abs(l00Elevation - (-10.0)) < 0.01, "Requires BIMproxy-Test-Offset.rvt (L00 project elevation -10 m).");

        long levelL00Id = firstLevel.GetProperty("element").GetProperty("id").GetInt64();
        JsonElement typesResp = await CallSuccessAsync(client, "list_types", new Dictionary<string, object?>
        {
            ["category"] = "OST_Walls",
            ["limit"] = 200,
        });

        // Pick the wall type already used by W-01, which is guaranteed to be a Basic WallType.
        (long Id, string UniqueId, string Mark)[] existingWalls = await ListTestWallsAsync(devSession);
        long w01Id = existingWalls.Single(w => w.Mark == "W-01").Id;
        JsonElement w01Meta = await CallSuccessAsync(client, "get_element", new Dictionary<string, object?> { ["ids"] = new[] { w01Id } });
        long wallTypeId = w01Meta.GetProperty("data").GetProperty("elements")[0].GetProperty("typeId").GetInt64();
        typesResp.GetProperty("data").GetProperty("items").GetArrayLength().Should().BeGreaterThan(0);

        var createdIdsToCleanup = new List<long>();
        await SaveAsync(devSession);

        try
        {
            JsonElement createResp = await CallSuccessAsync(client, "create_wall", new Dictionary<string, object?>
            {
                ["points"] = new[]
                {
                    new[] { 1.0, 2.0 },
                    new[] { 7.0, 2.0 },
                    new[] { 7.0, 6.0 },
                },
                ["closed"] = false,
                ["typeId"] = wallTypeId,
                ["baseLevelId"] = levelL00Id,
                ["height"] = 3.0,
                ["idempotencyKey"] = NewKey("offset-create"),
            });

            JsonElement writeData = createResp.GetProperty("data");
            string createCallId = writeData.GetProperty("undo").GetProperty("callId").GetString()!;
            JsonElement[] walls = writeData.GetProperty("data").GetProperty("walls").EnumerateArray().ToArray();
            walls.Should().HaveCount(2);
            long[] wallIds = walls.Select(w => w.GetProperty("element").GetProperty("id").GetInt64()).ToArray();
            createdIdsToCleanup.AddRange(wallIds);

            // Project coordinates: PBP is at internal Z = +10 m, so L00 sits at project Z = -10 m.
            AssertLineApproximatelyEquals(
                ReadLine(walls[0].GetProperty("locationCurve")),
                ((1.0, 2.0, -10.0), (7.0, 2.0, -10.0)),
                tolerance: 0.01);
            AssertLineApproximatelyEquals(
                ReadLine(walls[1].GetProperty("locationCurve")),
                ((7.0, 2.0, -10.0), (7.0, 6.0, -10.0)),
                tolerance: 0.01);

            // Cross-check against get_element_geometry in both project and internal frames.
            JsonElement projGeom = await CallSuccessAsync(client, "get_element_geometry", new Dictionary<string, object?>
            {
                ["ids"] = new[] { wallIds[0] },
                ["frame"] = "project",
                ["detail"] = "location",
            });
            JsonElement intGeom = await CallSuccessAsync(client, "get_element_geometry", new Dictionary<string, object?>
            {
                ["ids"] = new[] { wallIds[0] },
                ["frame"] = "internal",
                ["detail"] = "location",
            });

            AssertLineApproximatelyEquals(
                ReadLine(projGeom.GetProperty("data").GetProperty("elements")[0].GetProperty("geometry").GetProperty("location").GetProperty("curve")),
                ((1.0, 2.0, -10.0), (7.0, 2.0, -10.0)),
                tolerance: 0.01);
            AssertLineApproximatelyEquals(
                ReadLine(intGeom.GetProperty("data").GetProperty("elements")[0].GetProperty("geometry").GetProperty("location").GetProperty("curve")),
                ((1.0, 2.0, 0.0), (7.0, 2.0, 0.0)),
                tolerance: 0.01);

            _ = await CallSuccessAsync(client, "undo_action", new Dictionary<string, object?>
            {
                ["callId"] = createCallId,
                ["idempotencyKey"] = NewKey("offset-undo"),
            });
            createdIdsToCleanup.Clear();
        }
        finally
        {
            if (createdIdsToCleanup.Count > 0)
            {
                _ = await client.CallToolRoutedAsync(
                    "delete_elements",
                    new Dictionary<string, object?>
                    {
                        ["ids"] = createdIdsToCleanup.ToArray(),
                        ["confirm"] = true,
                        ["idempotencyKey"] = NewKey("cleanup-offset"),
                    },
                    cancellationToken: TestContext.Current.CancellationToken);
            }

            await SaveAsync(devSession);
        }
    }

    private static string NewKey(string prefix) => "test-" + prefix + "-" + Guid.NewGuid().ToString("N");

    private static ((double X, double Y, double Z) Start, (double X, double Y, double Z) End) ReadLine(JsonElement curve)
    {
        curve.GetProperty("kind").GetString().Should().Be("line");
        JsonElement[] pts = curve.GetProperty("points").EnumerateArray().ToArray();
        pts.Should().HaveCount(2);
        return (ReadPoint(pts[0]), ReadPoint(pts[1]));
    }

    private static (double X, double Y, double Z) ReadPoint(JsonElement point) =>
        (point.GetProperty("x").GetDouble(), point.GetProperty("y").GetDouble(), point.GetProperty("z").GetDouble());

    private static void AssertLineApproximatelyEquals(
        ((double X, double Y, double Z) Start, (double X, double Y, double Z) End) actual,
        ((double X, double Y, double Z) Start, (double X, double Y, double Z) End) expected,
        double tolerance)
    {
        actual.Start.X.Should().BeApproximately(expected.Start.X, tolerance);
        actual.Start.Y.Should().BeApproximately(expected.Start.Y, tolerance);
        actual.Start.Z.Should().BeApproximately(expected.Start.Z, tolerance);
        actual.End.X.Should().BeApproximately(expected.End.X, tolerance);
        actual.End.Y.Should().BeApproximately(expected.End.Y, tolerance);
        actual.End.Z.Should().BeApproximately(expected.End.Z, tolerance);
    }

    private static async Task<JsonElement> CallSuccessAsync(McpClient client, string tool, Dictionary<string, object?> arguments)
    {
        CallToolResult result = await client.CallToolRoutedAsync(tool, arguments, cancellationToken: TestContext.Current.CancellationToken);
        string text = result.Content.OfType<TextContentBlock>().Single().Text;
        result.IsError.Should().NotBe(true, text);
        using JsonDocument document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    private static async Task<(long Id, string UniqueId, string Mark)[]> ListTestWallsAsync(ClientSession session)
    {
        JsonElement result = await session.Connection.SendRequestAsync(ListTestWallsMethod, Json("{}"), TestContext.Current.CancellationToken);
        return result.GetProperty("walls")
            .EnumerateArray()
            .Select(w => (
                w.GetProperty("id").GetInt64(),
                w.GetProperty("uniqueId").GetString()!,
                w.GetProperty("mark").GetString()!))
            .ToArray();
    }
}
