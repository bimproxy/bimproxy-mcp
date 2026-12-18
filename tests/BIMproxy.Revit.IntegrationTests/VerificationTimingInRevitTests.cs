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
/// Timing of the verification probes on <c>BIMproxy-Test-Large.rvt</c>: a real write sets the
/// comments of 1 to 1,500 walls, then the probes read its touched walls three times, without sample and without budget, then
/// with the product limits. The table goes to the test log and to <c>bimproxy-verification-timing.md</c> of the test output folder (<see cref="TestInstance.OutputFolder"/>); every write is undone.
/// </summary>
public sealed class VerificationTimingInRevitTests
{
    private static readonly int[] Sizes = [1, 10, 100, 200, 500, 1500];

    [Fact]
    public async Task Probe_time_for_writes_of_1_to_1500_walls_on_the_large_model()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        Dictionary<string, (long Id, double Elevation)> levels = await LevelsAsync(client);
        Assert.SkipUnless(levels.ContainsKey("LM L00"), "Requires BIMproxy-Test-Large.rvt (level LM L00).");
        long[] walls = await WallIdsAsync(dev);
        walls.Length.Should().BeGreaterThanOrEqualTo(Sizes.Max());

        var table = new StringBuilder();
        table.AppendLine("| Walls touched | Write (ms) | Probes, full read: run 1 / 2 / 3 (ms) | Probes, product limits: run 1 / 2 / 3 (ms) | Facts (touched / neighbour walls) | Skipped | Phases, full read (end times) |");
        table.AppendLine("|---|---|---|---|---|---|---|");
        foreach (int size in Sizes)
        {
            long[] ids = walls.Take(size).ToArray();
            var undo = new List<string>();
            try
            {
                // The cumulative threshold (500 elements in 10 minutes) asks for a confirmation: the test confirms, as the user would.
                var stopwatch = Stopwatch.StartNew();
                foreach (long[] chunk in ids.Chunk(500))
                {
                    JsonElement write = await CallSuccessAsync(client, "set_parameters", new Dictionary<string, object?>
                    {
                        ["changes"] = chunk.Select(id => new Dictionary<string, object?> { ["id"] = id, ["parameter"] = "ALL_MODEL_INSTANCE_COMMENTS", ["value"] = "Verification timing" }).ToArray(),
                        ["confirm"] = true,
                        ["idempotencyKey"] = NewKey("timing"),
                    });
                    undo.Add(write.GetProperty("data").GetProperty("undo").GetProperty("callId").GetString()!);
                }

                stopwatch.Stop();
                JsonElement full = await ProbeAsync(dev, [], ids, sampleSize: int.MaxValue, timeBudgetMs: 600_000, repeat: 3);
                JsonElement product = await ProbeAsync(dev, [], ids, repeat: 3);
                JsonElement facts = full.GetProperty("facts");
                string skipped = string.Join(", ", product.GetProperty("facts").GetProperty("samples").EnumerateArray()
                    .Select(s => s.GetProperty("reason").GetString() + " " + s.GetProperty("examined").GetInt32() + "/" + s.GetProperty("total").GetInt32()));
                table.Append("| ").Append(size.ToString(CultureInfo.InvariantCulture))
                    .Append(" | ").Append(stopwatch.Elapsed.TotalMilliseconds.ToString("F0", CultureInfo.InvariantCulture))
                    .Append(" | ").Append(Times(full))
                    .Append(" | ").Append(Times(product))
                    .Append(" | ").Append(facts.GetProperty("touchedWalls").GetArrayLength().ToString(CultureInfo.InvariantCulture))
                    .Append(" / ").Append(facts.GetProperty("neighbourWalls").GetArrayLength().ToString(CultureInfo.InvariantCulture))
                    .Append(" | ").Append(skipped.Length == 0 ? "none" : skipped)
                    .Append(" | ").Append(string.Join(", ", full.GetProperty("phases").EnumerateArray().Select(e => e.GetString())))
                    .AppendLine(" |");
                facts.GetProperty("touchedWalls").GetArrayLength().Should().Be(size);
            }
            finally
            {
                undo.Reverse();
                foreach (string callId in undo)
                {
                    _ = await CallSuccessAsync(client, "undo_action", new Dictionary<string, object?>
                    {
                        ["callId"] = callId,
                        ["confirm"] = true,
                        ["idempotencyKey"] = NewKey("undo-timing"),
                    });
                }
            }
        }

        string path = Path.Combine(TestInstance.OutputFolder, "bimproxy-verification-timing.md");
        File.WriteAllText(path, table.ToString());
        Log(table.ToString());
        Log("written to " + path);
    }

    private static string Times(JsonElement probe) =>
        string.Join(" / ", probe.GetProperty("elapsedMs").EnumerateArray().Select(e => e.GetDouble().ToString("F1", CultureInfo.InvariantCulture)));
}
