// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Transport.Hosting;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using static BIMproxy.Revit.IntegrationTests.VerificationSupport;

namespace BIMproxy.Revit.IntegrationTests;

/// <summary>
/// Revit 2027: the practice charter (version 2 of <c>bimproxy.rules.json</c>, ADR 0034). The rules file is written
/// next to the working copy of <c>BIMproxy-Test-Building.rvt</c>. A wall with a type outside the charter is reported as
/// <c>off_charter</c> and kept; a type created outside the charter asks for confirmation; a version 1 file answers as before;
/// <c>check_naming</c> lists the off-charter types in use. Everything created is removed.
/// </summary>
public sealed class CharterInRevitTests
{
    private const string AllowedName = "BIMproxy Charter Allowed";
    private const string OtherName = "BIMproxy Charter Other";
    private const string MutateLevelMethod = IpcProtocol.DevMethodPrefix + "mutateLevel";
    private const string CharterJson = "{ \"version\": 2, \"allowedTypes\": [ { \"category\": \"OST_Walls\", \"names\": [\"" + AllowedName + "\"] } ], \"allowedViewTemplates\": { \"pattern\": \"^TPL .+$\" } }";
    private const string V1Json = "{ \"version\": 1, \"naming\": [ { \"kind\": \"views\", \"viewType\": \"FloorPlan\", \"pattern\": \"^Niveau .+$\" } ], \"guidance\": \"Names in French.\" }";

    [Fact]
    public async Task A_charter_reports_off_charter_walls_asks_before_creating_types_and_lists_off_charter_types_in_use()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        string rulesPath = Path.Combine(RepositoryRoot(), "tests", "models", ".work", "bimproxy.rules.json");
        Dictionary<string, (long Id, double Elevation)> levels = await LevelsAsync(client);
        Assert.SkipUnless(levels.ContainsKey("B L00"), "Requires BIMproxy-Test-Building.rvt.");
        long level = levels["B L00"].Id;
        long originalType = await WallTypeIdAsync(client, dev);
        File.Delete(rulesPath);
        await SaveAsync(dev);
        var walls = new List<long>();
        var types = new List<long>();
        try
        {
            File.WriteAllText(rulesPath, CharterJson);

            // The charter is read back, with its source.
            JsonElement rules = (await CallSuccessAsync(client, "run_tool", Gateway("get_project_rules", new()))).GetProperty("data");
            rules.GetProperty("valid").GetBoolean().Should().BeTrue(rules.GetRawText());
            rules.GetProperty("allowedTypes")[0].GetProperty("category").GetString().Should().Be("OST_Walls");
            rules.GetProperty("allowedTypesSource").GetString().Should().Be("project");
            rules.GetProperty("allowedViewTemplates").GetProperty("pattern").GetString().Should().Be("^TPL .+$");

            // Creating a type outside the charter asks; confirm lets it through; an allowed name needs no question.
            CallToolResult refused = await client.CallToolRoutedAsync("run_write_tool", Gateway("manage_types", new() { ["operation"] = "duplicate", ["typeId"] = originalType, ["newName"] = OtherName, ["idempotencyKey"] = NewKey("other") }), cancellationToken: TestContext.Current.CancellationToken);
            refused.IsError.Should().BeTrue();
            Text(refused).Should().Contain("confirmation_required").And.Contain("practice charter");
            long allowed = TypeId(await WriteAsync(client, "manage_types", new() { ["operation"] = "duplicate", ["typeId"] = originalType, ["newName"] = AllowedName }));
            types.Add(allowed);
            long other = TypeId(await WriteAsync(client, "manage_types", new() { ["operation"] = "duplicate", ["typeId"] = originalType, ["newName"] = OtherName, ["confirm"] = true }));
            types.Add(other);

            // A wall with a type outside the charter: written, and reported as off_charter with its id and no type name.
            JsonElement off = await CallSuccessAsync(client, "create_wall", new() { ["points"] = new[] { new[] { 300.0, 100.0 }, new[] { 306.0, 100.0 } }, ["typeId"] = other, ["baseLevelId"] = level, ["height"] = 3.0, ["idempotencyKey"] = NewKey("off") });
            List<long> offWall = Created(off);
            walls.AddRange(offWall);
            JsonElement issue = off.GetProperty("data").GetProperty("check").GetProperty("issues").EnumerateArray().Single(i => i.GetProperty("code").GetString() == "off_charter");
            issue.GetProperty("items")[0].GetProperty("ids").EnumerateArray().Select(e => e.GetInt64()).Should().Equal(offWall);
            issue.GetRawText().Should().NotContain(OtherName);
            (await WallIdsAsync(dev)).Should().Contain(offWall[0]);

            // A wall with an allowed type: no off_charter.
            JsonElement ok = await CallSuccessAsync(client, "create_wall", new() { ["points"] = new[] { new[] { 320.0, 100.0 }, new[] { 326.0, 100.0 } }, ["typeId"] = allowed, ["baseLevelId"] = level, ["height"] = 3.0, ["idempotencyKey"] = NewKey("ok") });
            walls.AddRange(Created(ok));
            ok.GetProperty("data").GetProperty("check").TryGetProperty("issues", out JsonElement okIssues).Should().BeFalse(ok.GetRawText());
            _ = okIssues;

            // check_naming (types) lists the off-charter type in use.
            JsonElement naming = (await CallSuccessAsync(client, "run_tool", Gateway("check_naming", new() { ["kinds"] = new[] { "types" }, ["limit"] = 200 }))).GetProperty("data");
            naming.GetProperty("items").EnumerateArray()
                .Where(o => o.GetProperty("reasons").EnumerateArray().Any(r => r.GetString() == "off_charter"))
                .Select(o => o.GetProperty("element").GetProperty("id").GetInt64())
                .Should().Contain(other);

            // A version 1 file next to the model: get_project_rules answers as before the lot (the two sources are the only addition).
            File.WriteAllText(rulesPath, V1Json);
            JsonElement v1 = (await CallSuccessAsync(client, "run_tool", Gateway("get_project_rules", new()))).GetProperty("data");
            v1.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo("present", "valid", "errors", "naming", "requiredParameters", "guidance", "namingSource");
            v1.GetProperty("naming")[0].GetProperty("pattern").GetString().Should().Be("^Niveau .+$");
            (await WriteAsync(client, "manage_types", new() { ["operation"] = "rename", ["typeId"] = other, ["newName"] = OtherName + " 2" }))
                .GetProperty("data").GetProperty("data").GetProperty("types")[0].GetProperty("id").GetInt64().Should().Be(other);
        }
        finally
        {
            File.Delete(rulesPath);
            await DeleteAsync(client, walls);
            foreach (long type in types)
            {
                _ = await client.CallToolRoutedAsync("run_write_tool", Gateway("manage_types", new() { ["operation"] = "delete", ["typeIds"] = new[] { type }, ["confirm"] = true, ["idempotencyKey"] = NewKey("cleanup") }), cancellationToken: TestContext.Current.CancellationToken);
            }

            await SaveAsync(dev);
        }
    }

    // Measurement, not a check: it deletes 250 walls, which the cumulative confirmation window of the next tests would count.
    // Run it alone: BIMPROXY_CHARTER_COST=1 and --filter-method "*Cost_of_the_charter*".
    [Fact]
    public async Task Cost_of_the_charter_rule_on_a_create_wall_of_50_segments()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("BIMPROXY_CHARTER_COST") == "1", "Measurement: set BIMPROXY_CHARTER_COST=1 and run it alone.");
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        string rulesPath = Path.Combine(RepositoryRoot(), "tests", "models", ".work", "bimproxy.rules.json");
        Dictionary<string, (long Id, double Elevation)> levels = await LevelsAsync(client);
        Assert.SkipUnless(levels.ContainsKey("B L00"), "Requires BIMproxy-Test-Building.rvt.");
        long level = levels["B L00"].Id;
        long typeId = await WallTypeIdAsync(client, dev);
        double[][] points = Enumerable.Range(0, 51).Select(i => new[] { 400.0 + (i * 2), 100.0 + ((i % 2) * 0.0) }).ToArray();
        File.Delete(rulesPath);
        var timings = new Dictionary<string, List<double>> { ["no charter"] = [], ["charter, walls off charter"] = [] };
        try
        {
            for (int round = 0; round < 6; round++)
            {
                foreach (string mode in timings.Keys)
                {
                    if (mode == "no charter")
                    {
                        File.Delete(rulesPath);
                    }
                    else
                    {
                        File.WriteAllText(rulesPath, "{ \"version\": 2, \"allowedTypes\": [ { \"category\": \"OST_Walls\", \"names\": [\"No such wall type\"] } ] }");
                    }

                    var watch = System.Diagnostics.Stopwatch.StartNew();
                    JsonElement write = await CallSuccessAsync(client, "create_wall", new() { ["points"] = points, ["typeId"] = typeId, ["baseLevelId"] = level, ["height"] = 3.0, ["idempotencyKey"] = NewKey("cost") });
                    watch.Stop();
                    List<long> created = Created(write);
                    created.Should().HaveCount(50);
                    string check = write.GetProperty("data").GetProperty("check").GetRawText();
                    (mode == "no charter").Should().Be(!check.Contains("off_charter", StringComparison.Ordinal), mode);
                    if (round > 0)
                    {
                        timings[mode].Add(watch.Elapsed.TotalMilliseconds);
                    }

                    await DeleteAsync(client, created);
                }
            }

            foreach ((string mode, List<double> values) in timings)
            {
                Log("COST create_wall x50, " + mode + ": median " + values.OrderBy(v => v).ElementAt(values.Count / 2).ToString("F0", System.Globalization.CultureInfo.InvariantCulture) + " ms of " + string.Join(", ", values.Select(v => v.ToString("F0", System.Globalization.CultureInfo.InvariantCulture))));
            }
        }
        finally
        {
            File.Delete(rulesPath);
            await SaveAsync(dev);
        }
    }

    private static long TypeId(JsonElement write) => write.GetProperty("data").GetProperty("data").GetProperty("types")[0].GetProperty("id").GetInt64();

    private static async Task<JsonElement> WriteAsync(McpClient client, string tool, Dictionary<string, object?> arguments)
    {
        arguments["idempotencyKey"] = NewKey(tool);
        CallToolResult result = await client.CallToolRoutedAsync("run_write_tool", Gateway(tool, arguments), cancellationToken: TestContext.Current.CancellationToken);
        string text = Text(result);
        result.IsError.Should().NotBe(true, tool + ": " + text);
        using JsonDocument document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    private static Dictionary<string, object?> Gateway(string tool, Dictionary<string, object?> arguments) =>
        new() { ["tool"] = tool, ["arguments"] = arguments };

    private static string Text(CallToolResult result) => result.Content.OfType<TextContentBlock>().Single().Text;

    private static async Task SaveAsync(ClientSession session) =>
        await session.Connection.SendRequestAsync(MutateLevelMethod, Parse("{\"action\":\"save\"}"), TestContext.Current.CancellationToken);

    private static string RepositoryRoot()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "BIMproxy.slnx")))
        {
            directory = directory.Parent;
        }

        return directory!.FullName;
    }
}
