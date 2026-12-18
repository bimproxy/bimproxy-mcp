// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using BIMproxy.Transport.Hosting;
using ModelContextProtocol.Client;
using static BIMproxy.Revit.IntegrationTests.AcceptanceSupport;
using static BIMproxy.Revit.IntegrationTests.VerificationSupport;

namespace BIMproxy.Revit.IntegrationTests;

/// <summary>
/// The cost of the check. Time of one write tool (<c>set_parameters</c> on 1, 10 and 200 walls of
/// <c>BIMproxy-Test-Large.rvt</c>) with and without the check, three times each, switched by the Debug test hook
/// (<c>checkMode</c>, not a setting); and the size in characters of the check for 0, 3 and 25 issues on
/// <c>BIMproxy-Test-Building.rvt</c>. Tables go to the test log and to <c>bimproxy-write-check-*.md</c> of the test output folder (<see cref="TestInstance.OutputFolder"/>); every write is undone.
/// </summary>
public sealed class WriteCheckCostInRevitTests
{
    private static readonly int[] Sizes = [1, 10, 200];

    [Fact]
    public async Task Time_of_a_write_on_1_10_and_200_walls_with_and_without_the_check_on_the_large_model()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        Dictionary<string, (long Id, double Elevation)> levels = await LevelsAsync(client);
        Assert.SkipUnless(levels.ContainsKey("LM L00"), "Requires BIMproxy-Test-Large.rvt (level LM L00).");
        long[] walls = await WallIdsAsync(dev);

        var table = new StringBuilder();
        table.AppendLine("| Walls touched | Without check: run 1 / 2 / 3 (ms) | With check: run 1 / 2 / 3 (ms) | Mean difference (ms) | Check (chars) |");
        table.AppendLine("|---|---|---|---|---|");
        try
        {
            foreach (int size in Sizes)
            {
                long[] ids = walls.Take(size).ToArray();
                var off = new List<double>();
                var on = new List<double>();
                string check = "none";
                for (int run = 0; run < 3; run++)
                {
                    _ = await DevAsync(dev, "{\"action\":\"checkMode\",\"mode\":\"off\"}");
                    off.Add((await TimedWriteAsync(client, ids)).Ms);
                    _ = await DevAsync(dev, "{\"action\":\"checkMode\",\"mode\":\"on\"}");
                    (double ms, string? c) = await TimedWriteAsync(client, ids);
                    on.Add(ms);
                    check = c ?? "none";
                }

                table.Append("| ").Append(size.ToString(CultureInfo.InvariantCulture))
                    .Append(" | ").Append(string.Join(" / ", off.Select(F)))
                    .Append(" | ").Append(string.Join(" / ", on.Select(F)))
                    .Append(" | ").Append(F(on.Average() - off.Average()))
                    .Append(" | ").Append(check == "none" ? "none" : check.Length.ToString(CultureInfo.InvariantCulture) + ": `" + (check.Length > 120 ? check[..120] + "..." : check) + "`")
                    .AppendLine(" |");
            }
        }
        finally
        {
            _ = await DevAsync(dev, "{\"action\":\"checkMode\",\"mode\":\"on\"}");
        }

        string path = Path.Combine(TestInstance.OutputFolder, "bimproxy-write-check-timing.md");
        File.WriteAllText(path, table.ToString());
        Log(table.ToString());
        Log("written to " + path);
    }

    [Fact]
    public async Task Size_of_the_check_with_0_3_and_25_issues()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        Dictionary<string, (long Id, double Elevation)> levels = await LevelsAsync(client);
        Assert.SkipUnless(levels.ContainsKey("B L00"), "Requires BIMproxy-Test-Building.rvt (level B L00).");
        long level = levels["B L00"].Id;
        long typeId = await WallTypeIdAsync(client, dev);
        long[] existing = await WallIdsAsync(dev);
        double thickness = (await ProbeAsync(dev, [existing[0]])).GetProperty("facts").GetProperty("touchedWalls")[0].GetProperty("thickness").GetDouble();

        var table = new StringBuilder();
        table.AppendLine("| Write | Issues | Check (chars) | Check |");
        table.AppendLine("|---|---|---|---|");
        var cleanup = new List<long>();
        try
        {
            JsonElement healthy = await CallSuccessAsync(client, "create_wall", new Dictionary<string, object?>
            {
                ["points"] = new[] { new[] { 500.0, 100.0 }, new[] { 506.0, 100.0 }, new[] { 506.0, 104.0 }, new[] { 500.0, 104.0 } },
                ["closed"] = true,
                ["typeId"] = typeId,
                ["baseLevelId"] = level,
                ["height"] = 3.0,
                ["idempotencyKey"] = NewKey("write-check-size-healthy"),
            });
            cleanup.AddRange(Created(healthy));
            Row(table, "closed rectangle, 4 walls", healthy);

            foreach ((int count, double x) in new[] { (3, 520.0), (25, 540.0) })
            {
                cleanup.AddRange(await CreateWallsAsync(client, typeId, level, [[x, 100], [x + 30, 100]]));
                object[] steps = [.. Enumerable.Range(0, count).Select(i => (object)new Dictionary<string, object?>
                {
                    ["tool"] = "create_wall",
                    ["arguments"] = new Dictionary<string, object?>
                    {
                        ["points"] = new[] { new[] { x + 1 + (i * 1.0), 104.0 }, new[] { x + 1 + (i * 1.0), 100 + (thickness / 2) + 0.02 } },
                        ["typeId"] = typeId,
                        ["baseLevelId"] = level,
                        ["height"] = 3.0,
                    },
                })];
                JsonElement batch = await CallSuccessAsync(client, "execute_batch", new Dictionary<string, object?>
                {
                    ["operations"] = steps,
                    ["confirm"] = true,
                    ["idempotencyKey"] = NewKey("write-check-size-" + count.ToString(CultureInfo.InvariantCulture)),
                });
                cleanup.AddRange(Created(batch));
                Row(table, count.ToString(CultureInfo.InvariantCulture) + " walls 2 cm short (execute_batch)", batch);
                JsonElement issue = batch.GetProperty("data").GetProperty("check").GetProperty("issues").EnumerateArray()
                    .Single(i => i.GetProperty("code").GetString() == "wall_end_near_miss");
                issue.GetProperty("count").GetInt32().Should().Be(count);
                issue.GetProperty("items").GetArrayLength().Should().Be(System.Math.Min(count, 20), "at most 20 items per report");
            }
        }
        finally
        {
            await DeleteAsync(client, cleanup);
        }

        string path = Path.Combine(TestInstance.OutputFolder, "bimproxy-write-check-size.md");
        File.WriteAllText(path, table.ToString());
        Log(table.ToString());
        Log("written to " + path);
    }

    private static void Row(StringBuilder table, string write, JsonElement response)
    {
        JsonElement check = response.GetProperty("data").GetProperty("check");
        int issues = check.TryGetProperty("issues", out JsonElement list) ? list.EnumerateArray().Sum(i => i.GetProperty("count").GetInt32()) : 0;
        string raw = check.GetRawText();
        table.Append("| ").Append(write)
            .Append(" | ").Append(issues.ToString(CultureInfo.InvariantCulture))
            .Append(" | ").Append(raw.Length.ToString(CultureInfo.InvariantCulture))
            .Append(" | `").Append(raw.Length > 200 ? raw[..200] + "..." : raw).AppendLine("` |");
    }

    private static async Task<(double Ms, string? Check)> TimedWriteAsync(McpClient client, long[] ids)
    {
        var stopwatch = Stopwatch.StartNew();
        JsonElement write = await CallSuccessAsync(client, "set_parameters", new Dictionary<string, object?>
        {
            ["changes"] = ids.Select(id => new Dictionary<string, object?> { ["id"] = id, ["parameter"] = "ALL_MODEL_INSTANCE_COMMENTS", ["value"] = "Write check timing " + System.Guid.NewGuid().ToString("N")[..6] }).ToArray(),
            ["confirm"] = true,
            ["idempotencyKey"] = NewKey("write-check-timing"),
        });
        stopwatch.Stop();
        string? check = write.GetProperty("data").TryGetProperty("check", out JsonElement c) ? c.GetRawText() : null;
        _ = await CallSuccessAsync(client, "undo_action", new Dictionary<string, object?>
        {
            ["callId"] = write.GetProperty("data").GetProperty("undo").GetProperty("callId").GetString(),
            ["confirm"] = true,
            ["idempotencyKey"] = NewKey("write-check-timing-undo"),
        });
        return (stopwatch.Elapsed.TotalMilliseconds, check);
    }

    private static string F(double value) => value.ToString("F0", CultureInfo.InvariantCulture);
}
