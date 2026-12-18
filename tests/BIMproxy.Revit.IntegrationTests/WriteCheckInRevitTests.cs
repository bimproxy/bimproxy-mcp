// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Tools.Expert;
using BIMproxy.Transport.Hosting;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using static BIMproxy.Revit.IntegrationTests.AcceptanceSupport;
using static BIMproxy.Revit.IntegrationTests.VerificationSupport;

namespace BIMproxy.Revit.IntegrationTests;

/// <summary>
/// Revit 2027: every write answers with the check of what it touched (ADR 0031), through real write tools.
/// Runs on <c>BIMproxy-Test-Building.rvt</c>, far from the building (x 200 to 600 m); everything created is removed.
/// </summary>
public sealed class WriteCheckInRevitTests
{
    private const string L00 = "B L00";
    private const string ExpertModeMethod = IpcProtocol.DevMethodPrefix + "expertMode";

    [Fact]
    public async Task A_wall_2_cm_short_of_another_is_a_near_miss_and_the_write_is_committed_and_undoable()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        (long level, long typeId, double thickness) = await SetUpAsync(client, dev);
        var cleanup = new List<long>();
        try
        {
            List<long> target = await CreateWallsAsync(client, typeId, level, [[200, 100], [206, 100]]);
            cleanup.AddRange(target);

            JsonElement write = await CreateWallAsync(client, typeId, level, [[203, 108], [203, 100 + (thickness / 2) + 0.02]]);
            List<long> shortWall = Created(write);
            cleanup.AddRange(shortWall);
            Log("check: " + write.GetProperty("data").GetProperty("check").GetRawText());

            JsonElement item = SingleItem(write, "wall_end_near_miss");
            item.GetProperty("ids").EnumerateArray().Select(e => e.GetInt64()).Should().Equal(shortWall[0], target[0]);
            item.GetProperty("measure").GetDouble().Should().BeApproximately(0.02, 0.002);
            write.GetProperty("data").GetProperty("check").GetProperty("ok").GetBoolean().Should().BeFalse();
            write.GetProperty("data").GetProperty("dryRun").GetBoolean().Should().BeFalse();

            // The report informs: the wall is in the model and one undo_action removes it.
            (await WallIdsAsync(dev)).Should().Contain(shortWall[0]);
            JsonElement undo = write.GetProperty("data").GetProperty("undo");
            undo.GetProperty("available").GetBoolean().Should().BeTrue();
            _ = await UndoAsync(client, undo.GetProperty("callId").GetString()!);
            (await WallIdsAsync(dev)).Should().NotContain(shortWall[0]);
            cleanup.Remove(shortWall[0]);
        }
        finally
        {
            await DeleteAsync(client, cleanup);
        }
    }

    [Fact]
    public async Task A_dry_run_reports_the_same_near_miss_and_leaves_nothing_in_the_model()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        (long level, long typeId, double thickness) = await SetUpAsync(client, dev);
        var cleanup = new List<long>();
        try
        {
            List<long> target = await CreateWallsAsync(client, typeId, level, [[220, 100], [226, 100]]);
            cleanup.AddRange(target);
            long[] before = await WallIdsAsync(dev);

            JsonElement dry = await CreateWallAsync(client, typeId, level, [[223, 108], [223, 100 + (thickness / 2) + 0.02]], dryRun: true);
            Log("dry run check: " + dry.GetProperty("data").GetProperty("check").GetRawText());

            dry.GetProperty("data").GetProperty("dryRun").GetBoolean().Should().BeTrue();
            JsonElement item = SingleItem(dry, "wall_end_near_miss");
            item.GetProperty("ids").EnumerateArray().Select(e => e.GetInt64()).Last().Should().Be(target[0]);
            item.GetProperty("measure").GetDouble().Should().BeApproximately(0.02, 0.002);
            (await WallIdsAsync(dev)).Should().Equal(before, "a dry run keeps nothing");
        }
        finally
        {
            await DeleteAsync(client, cleanup);
        }
    }

    [Fact]
    public async Task A_closed_rectangle_of_walls_joined_at_every_end_is_ok_without_issue()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        (long level, long typeId, _) = await SetUpAsync(client, dev);
        var cleanup = new List<long>();
        try
        {
            JsonElement write = await CreateWallAsync(client, typeId, level, [[240, 100], [246, 100], [246, 104], [240, 104]], closed: true);
            cleanup.AddRange(Created(write));
            JsonElement check = write.GetProperty("data").GetProperty("check");
            Log("healthy check: " + check.GetRawText());

            check.GetProperty("ok").GetBoolean().Should().BeTrue();
            check.GetProperty("checked").GetInt32().Should().BeGreaterThanOrEqualTo(4);
            check.TryGetProperty("issues", out _).Should().BeFalse();
            check.TryGetProperty("skipped", out _).Should().BeFalse();
        }
        finally
        {
            await DeleteAsync(client, cleanup);
        }
    }

    [Fact]
    public async Task A_room_left_in_an_open_bay_is_not_enclosed()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        (long level, long typeId, _) = await SetUpAsync(client, dev);
        var cleanup = new List<long>();
        try
        {
            // create_room refuses a point that is not enclosed, so no write creates a room in an open bay: the room is created
            // in a closed rectangle, then one wall is deleted, and the check of that write names the room left open.
            List<long> walls = await CreateWallsAsync(client, typeId, level, [[260, 100], [264, 100], [264, 103], [260, 103]], closed: true);
            cleanup.AddRange(walls);
            JsonElement room = await CallSuccessAsync(client, "create_room", new Dictionary<string, object?>
            {
                ["levelId"] = level,
                ["point"] = new[] { 262.0, 101.5 },
                ["idempotencyKey"] = NewKey("room"),
            });
            long roomId = room.GetProperty("data").GetProperty("data").GetProperty("rooms")[0].GetProperty("element").GetProperty("id").GetInt64();
            cleanup.Add(roomId);
            Log("room check: " + (room.GetProperty("data").TryGetProperty("check", out JsonElement rc) ? rc.GetRawText() : "none"));

            JsonElement open = await CallSuccessAsync(client, "delete_elements", new Dictionary<string, object?>
            {
                ["ids"] = new[] { walls[0] },
                ["confirm"] = true,
                ["idempotencyKey"] = NewKey("open-bay"),
            });
            cleanup.Remove(walls[0]);
            Log("delete: " + open.GetProperty("data").GetRawText());

            // Revit itself warns that the room is not enclosed: that warning names the same element, so the report gives it once,
            // as revit_warning, and not a second time as room_not_enclosed (ADR 0031 section 4). Either code names the room alone.
            JsonElement check = open.GetProperty("data").GetProperty("check");
            check.GetProperty("ok").GetBoolean().Should().BeFalse();
            JsonElement[] naming = [.. check.GetProperty("issues").EnumerateArray()
                .Where(i => i.GetProperty("code").GetString() is "room_not_enclosed" or "revit_warning")
                .SelectMany(i => i.GetProperty("items").EnumerateArray())
                .Where(i => i.GetProperty("ids").EnumerateArray().Select(e => e.GetInt64()).SequenceEqual([roomId]))];
            naming.Should().ContainSingle(check.GetRawText());
        }
        finally
        {
            await DeleteAsync(client, cleanup);
        }
    }

    [Fact]
    public async Task A_wall_created_on_top_of_another_is_reported_once_with_both_ids()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        (long level, long typeId, _) = await SetUpAsync(client, dev);
        var cleanup = new List<long>();
        try
        {
            List<long> first = await CreateWallsAsync(client, typeId, level, [[280, 100], [285, 100]]);
            cleanup.AddRange(first);
            JsonElement write = await CreateWallAsync(client, typeId, level, [[280, 100], [285, 100]]);
            List<long> duplicate = Created(write);
            cleanup.AddRange(duplicate);
            JsonElement check = write.GetProperty("data").GetProperty("check");
            Log("duplicate check: " + check.GetRawText());

            // Revit itself warns that the two walls overlap: the warning is the finding, and the same pair is not reported a
            // second time under duplicate or overlap (ADR 0031 section 4).
            check.GetProperty("ok").GetBoolean().Should().BeFalse();
            JsonElement[] issues = [.. check.GetProperty("issues").EnumerateArray()];
            JsonElement[] naming = [.. issues.SelectMany(i => i.GetProperty("items").EnumerateArray())
                .Where(i => i.GetProperty("ids").EnumerateArray().Select(e => e.GetInt64()).ToHashSet().SetEquals([first[0], duplicate[0]]))];
            naming.Should().ContainSingle("one finding for the pair, whatever its code");
            issues.Select(i => i.GetProperty("code").GetString()).Should().Contain(c => c == "duplicate" || c == "revit_warning");
        }
        finally
        {
            await DeleteAsync(client, cleanup);
        }
    }

    [Fact]
    public async Task A_batch_whose_second_step_makes_a_near_miss_has_one_check_none_in_its_steps_and_one_undo()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        (long level, long typeId, double thickness) = await SetUpAsync(client, dev);
        long[] before = await WallIdsAsync(dev);
        JsonElement write = await CallSuccessAsync(client, "execute_batch", new Dictionary<string, object?>
        {
            ["operations"] = new object[]
            {
                WallStep(typeId, level, [[300, 100], [306, 100]]),
                WallStep(typeId, level, [[303, 108], [303, 100 + (thickness / 2) + 0.02]]),
                WallStep(typeId, level, [[320, 100], [325, 100]]),
            },
            ["idempotencyKey"] = NewKey("batch-near-miss"),
        });
        JsonElement data = write.GetProperty("data");
        Log("batch check: " + data.GetProperty("check").GetRawText());

        SingleItem(write, "wall_end_near_miss").GetProperty("ids").GetArrayLength().Should().Be(2);
        JsonElement[] steps = [.. data.GetProperty("data").GetProperty("steps").EnumerateArray()];
        steps.Should().HaveCount(3);
        steps.Select(s => s.TryGetProperty("check", out _)).Should().OnlyContain(hasCheck => !hasCheck);

        JsonElement undo = data.GetProperty("undo");
        undo.GetProperty("available").GetBoolean().Should().BeTrue();
        _ = await UndoAsync(client, undo.GetProperty("callId").GetString()!);
        (await WallIdsAsync(dev)).Should().Equal(before, "one undo_action removes the three steps");
    }

    [Fact]
    public async Task A_script_in_write_mode_gets_the_check_and_in_read_mode_none()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        (long level, long typeId, _) = await SetUpAsync(client, dev);
        var cleanup = new List<long>();
        _ = await dev.Connection.SendRequestAsync(ExpertModeMethod, Parse("{\"mode\":\"trust\"}"), TestContext.Current.CancellationToken);
        try
        {
            List<long> target = await CreateWallsAsync(client, typeId, level, [[340, 100], [346, 100]]);
            cleanup.AddRange(target);
            string code = NearMissScript(target[0]);

            JsonElement read = await RunScriptAsync(client, code, "read");
            Log("read mode: " + read.GetProperty("data").GetRawText());
            read.GetProperty("data").TryGetProperty("check", out _).Should().BeFalse("a script in read mode is always rolled back");

            JsonElement write = await RunScriptAsync(client, code, "write");
            List<long> created = Created(write);
            cleanup.AddRange(created);
            Log("write mode check: " + write.GetProperty("data").GetProperty("check").GetRawText());
            SingleItem(write, "wall_end_near_miss").GetProperty("ids").EnumerateArray().Select(e => e.GetInt64()).Should().Equal(created[0], target[0]);
        }
        finally
        {
            _ = await dev.Connection.SendRequestAsync(ExpertModeMethod, Parse("{\"mode\":\"off\"}"), TestContext.Current.CancellationToken);
            await DeleteAsync(client, cleanup);
        }
    }

    [Fact]
    public async Task A_write_that_only_renames_a_view_has_no_check()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        (long level, _, _) = await SetUpAsync(client, dev);
        string suffix = Guid.NewGuid().ToString("N")[..8];
        JsonElement created = await CallSuccessAsync(client, "create_view", new Dictionary<string, object?>
        {
            ["kind"] = "floorPlan",
            ["levelId"] = level,
            ["name"] = "BIMproxy Write Check " + suffix,
            ["idempotencyKey"] = NewKey("view"),
        });
        long viewId = created.GetProperty("data").GetProperty("data").GetProperty("view").GetProperty("element").GetProperty("id").GetInt64();
        string? renameCallId = null;
        try
        {
            JsonElement renamed = await CallSuccessAsync(client, "rename_view", new Dictionary<string, object?>
            {
                ["viewId"] = viewId,
                ["name"] = "BIMproxy Write Check renamed " + suffix,
                ["idempotencyKey"] = NewKey("rename"),
            });
            Log("rename: " + renamed.GetProperty("data").GetRawText());
            renameCallId = renamed.GetProperty("data").GetProperty("undo").GetProperty("callId").GetString();
            renamed.GetProperty("data").GetProperty("modified").GetArrayLength().Should().BeGreaterThan(0, "the rename changed the model");
            renamed.GetProperty("data").TryGetProperty("check", out _).Should().BeFalse("no rule applies to a view");
        }
        finally
        {
            // The rename is undone first: undo_action refuses to undo the creation of an element changed afterwards.
            if (renameCallId is not null)
            {
                _ = await UndoAsync(client, renameCallId);
            }

            _ = await UndoAsync(client, created.GetProperty("data").GetProperty("undo").GetProperty("callId").GetString()!);
        }
    }

    [Fact]
    public async Task A_batch_step_of_many_elements_is_cut_with_its_total_and_a_later_step_still_references_the_110th()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        (long level, long typeId, _) = await SetUpAsync(client, dev);
        long[] before = await WallIdsAsync(dev);
        double[][] zigzag = [.. Enumerable.Range(0, 121).Select(i => new[] { 400.0 + (i * 2.0), 100.0 + ((i % 2) * 2.0) })];
        JsonElement write = await CallSuccessAsync(client, "execute_batch", new Dictionary<string, object?>
        {
            ["operations"] = new object[]
            {
                WallStep(typeId, level, zigzag),
                new Dictionary<string, object?>
                {
                    ["tool"] = "set_parameters",
                    ["arguments"] = new Dictionary<string, object?>
                    {
                        ["changes"] = new object[]
                        {
                            new Dictionary<string, object?> { ["id"] = "$1.created[110].id", ["parameter"] = "ALL_MODEL_INSTANCE_COMMENTS", ["value"] = "Write check beyond 100" },
                        },
                    },
                },
            },
            ["confirm"] = true,
            ["idempotencyKey"] = NewKey("batch-many"),
        });
        JsonElement data = write.GetProperty("data");
        try
        {
            JsonElement[] steps = [.. data.GetProperty("data").GetProperty("steps").EnumerateArray()];
            steps[0].GetProperty("created").GetArrayLength().Should().Be(WriteResult.MaxListedPerStep);
            steps[0].GetProperty("createdTotal").GetInt32().Should().BeGreaterThanOrEqualTo(120);
            steps[0].TryGetProperty("modifiedTotal", out _).Should().BeFalse();
            HashSet<long> listed = [.. steps[0].GetProperty("created").EnumerateArray().Select(e => e.GetProperty("id").GetInt64())];
            long referenced = steps[1].GetProperty("modified").EnumerateArray().Single().GetProperty("id").GetInt64();
            listed.Should().NotContain(referenced, "the 111th element is beyond the cut list and still resolved");
            steps[1].TryGetProperty("createdTotal", out _).Should().BeFalse();
        }
        finally
        {
            _ = await UndoAsync(client, data.GetProperty("undo").GetProperty("callId").GetString()!);
            (await WallIdsAsync(dev)).Should().Equal(before);
        }
    }

    [Fact]
    public async Task A_failing_probe_never_hurts_the_write()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        (long level, long typeId, _) = await SetUpAsync(client, dev);
        _ = await DevAsync(dev, "{\"action\":\"checkMode\",\"mode\":\"fail\"}");
        JsonElement write;
        try
        {
            write = await CreateWallAsync(client, typeId, level, [[360, 100], [366, 100]]);
        }
        finally
        {
            _ = await DevAsync(dev, "{\"action\":\"checkMode\",\"mode\":\"on\"}");
        }

        List<long> created = Created(write);
        JsonElement data = write.GetProperty("data");
        data.GetProperty("check").GetRawText().Should().Be("{\"ok\":true,\"checked\":0,\"skipped\":[{\"reason\":\"probe_failed\"}]}");
        (await WallIdsAsync(dev)).Should().Contain(created[0], "the write is committed");
        JsonElement undo = data.GetProperty("undo");
        undo.GetProperty("available").GetBoolean().Should().BeTrue("the undo record is saved");
        _ = await UndoAsync(client, undo.GetProperty("callId").GetString()!);
        (await WallIdsAsync(dev)).Should().NotContain(created[0]);
    }

    private static async Task<(long Level, long TypeId, double Thickness)> SetUpAsync(McpClient client, ClientSession dev)
    {
        Dictionary<string, (long Id, double Elevation)> levels = await LevelsAsync(client);
        Assert.SkipUnless(levels.ContainsKey(L00), "Requires BIMproxy-Test-Building.rvt (level B L00).");
        long typeId = await WallTypeIdAsync(client, dev);
        long[] walls = await WallIdsAsync(dev);
        JsonElement facts = (await ProbeAsync(dev, [walls[0]])).GetProperty("facts");
        double thickness = facts.GetProperty("touchedWalls")[0].GetProperty("thickness").GetDouble();
        return (levels[L00].Id, typeId, thickness);
    }

    private static Task<JsonElement> CreateWallAsync(McpClient client, long typeId, long level, double[][] points, bool dryRun = false, bool closed = false) =>
        CallSuccessAsync(client, "create_wall", new Dictionary<string, object?>
        {
            ["points"] = points,
            ["typeId"] = typeId,
            ["baseLevelId"] = level,
            ["height"] = 3.0,
            ["closed"] = closed,
            ["dryRun"] = dryRun,
            ["idempotencyKey"] = NewKey("write-check-wall"),
        });

    private static Dictionary<string, object?> WallStep(long typeId, long level, double[][] points) => new()
    {
        ["tool"] = "create_wall",
        ["arguments"] = new Dictionary<string, object?>
        {
            ["points"] = points,
            ["typeId"] = typeId,
            ["baseLevelId"] = level,
            ["height"] = 3.0,
        },
    };

    private static Task<JsonElement> UndoAsync(McpClient client, string callId) =>
        CallSuccessAsync(client, "undo_action", new Dictionary<string, object?>
        {
            ["callId"] = callId,
            ["confirm"] = true,
            ["idempotencyKey"] = NewKey("write-check-undo"),
        });

    /// <summary>The single item of the one issue of a code in the check of a write response.</summary>
    private static JsonElement SingleItem(JsonElement response, string code)
    {
        JsonElement check = response.GetProperty("data").GetProperty("check");
        JsonElement issue = check.GetProperty("issues").EnumerateArray().Single(i => i.GetProperty("code").GetString() == code);
        issue.GetProperty("count").GetInt32().Should().Be(1, check.GetRawText());
        return issue.GetProperty("items").EnumerateArray().Single();
    }

    // A wall perpendicular to the target, from 8 m away to 2 cm short of its face, built from the target's own location (any frame).
    private static string NearMissScript(long targetId) =>
        "var a = (Wall)ctx.Document.GetElement(new ElementId(" + targetId.ToString(CultureInfo.InvariantCulture) + "L));"
        + " var l = (Line)((LocationCurve)a.Location).Curve;"
        + " XYZ mid = l.Evaluate(0.5, true); XYZ d = l.Direction; XYZ n = new XYZ(-d.Y, d.X, 0);"
        + " double gap = (a.Width / 2) + (0.02 / 0.3048);"
        + " using (var t = new Transaction(ctx.Document, \"near miss\")) { t.Start();"
        + " Wall.Create(ctx.Document, Line.CreateBound(mid + (n * (gap + 26.0)), mid + (n * gap)), a.LevelId, false); t.Commit(); }";

    private static async Task<JsonElement> RunScriptAsync(McpClient client, string code, string mode)
    {
        CallToolResult result = await client.CallToolRoutedAsync(
            ExecuteCsharpTool.Name,
            new Dictionary<string, object?>
            {
                ["code"] = code,
                ["purpose"] = "Write check test.",
                ["mode"] = mode,
                ["idempotencyKey"] = NewKey("write-check-script"),
            },
            cancellationToken: TestContext.Current.CancellationToken);
        string text = result.Content.OfType<TextContentBlock>().Single().Text;
        result.IsError.Should().NotBe(true, text);
        using JsonDocument document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }
}
