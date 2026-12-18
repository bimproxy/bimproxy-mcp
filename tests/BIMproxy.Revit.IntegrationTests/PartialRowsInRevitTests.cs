// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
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
/// Revit 2027 integration tests for the vertical regions of wall types (<c>manage_types</c> 'set_regions'), the sweeps kept by
/// 'set_layers', analytical member properties and detailed steel connections (<c>create_structural_joint</c>), on
/// <c>BIMproxy-Test-Building.rvt</c>. Every input is built by the test and every write is undone. A part whose prerequisite is
/// missing is skipped with its reason; a test that skipped a part is reported as skipped.
/// </summary>
public sealed class PartialRowsInRevitTests
{
    private const long SourceWallType = 1740;

    [Fact]
    public async Task Wall_type_regions_are_split_assigned_merged_refused_by_revit_and_undone()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        long l01 = await RequireBuildingAsync(client);
        await SaveAsync(dev);
        var pending = new List<JsonElement>();

        try
        {
            // A wall type with two layers (a finish outside the core), used by one wall away from the building.
            long type = await DuplicateAsync(client, pending, "Regions");
            pending.Add(await WriteJsonAsync(client, "manage_types", new()
            {
                ["operation"] = "set_layers",
                ["typeId"] = type,
                ["layers"] = new[] { new Dictionary<string, object?> { ["action"] = "insert", ["index"] = 0, ["thickness"] = 0.02, ["function"] = "finish1" } },
            }));
            pending.Add(await CallJsonAsync(client, "create_wall", new()
            {
                ["points"] = new[] { new[] { 70.0, 10.0 }, new[] { 75.0, 10.0 } },
                ["baseLevelId"] = l01,
                ["height"] = 3.0,
                ["typeId"] = type,
                ["idempotencyKey"] = Key("regions-wall"),
            }));
            await SaveAsync(dev);

            JsonElement first = await LayersAsync(client, type);
            first.GetProperty("editable").GetBoolean().Should().BeTrue();
            first.TryGetProperty("regions", out _).Should().BeFalse("a plain type lists no regions");

            // Refused before Revit: nothing to do, both 'regionId' and 'layer', a line outside every region, an unknown layer or region.
            await ExpectRefusedAsync(client, new() { ["operation"] = "set_regions", ["typeId"] = type });
            await ExpectRefusedAsync(client, new() { ["operation"] = "set_regions", ["typeId"] = type, ["regions"] = new[] { Split(layer: 1, at: 1.0, regionId: 1) } });
            await ExpectRefusedAsync(client, new() { ["operation"] = "set_regions", ["typeId"] = type, ["regions"] = new[] { Split(layer: 1, at: 50) } });
            await ExpectRefusedAsync(client, new() { ["operation"] = "set_regions", ["typeId"] = type, ["regions"] = new[] { Split(layer: 9, at: 1.0) } });
            await ExpectRefusedAsync(client, new() { ["operation"] = "set_regions", ["typeId"] = type, ["regions"] = new[] { new Dictionary<string, object?> { ["action"] = "assign", ["regionId"] = 99999, ["layer"] = 0 } } });
            await ExpectRefusedAsync(client, new() { ["operation"] = "set_regions", ["typeId"] = type, ["regions"] = new[] { new Dictionary<string, object?> { ["action"] = "merge", ["segmentId"] = 99999, ["layer"] = 0 } } });
            (await LayersAsync(client, type)).GetRawText().Should().Be(first.GetRawText());

            // 1. A dry run shows the regions and changes nothing.
            JsonElement dry = await WriteJsonAsync(client, "manage_types", new() { ["operation"] = "set_regions", ["typeId"] = type, ["regions"] = new[] { Split(layer: 1, at: 1.0) }, ["dryRun"] = true });
            dry.GetProperty("data").GetProperty("data").GetProperty("layers").GetProperty("verticalRegions").GetInt32().Should().Be(1);
            (await IsModifiedAsync(dev)).Should().BeFalse("a dry run rolls back");

            // 2. A horizontal split of the core layer: one more region, the type is no longer editable by set_layers.
            JsonElement split = await WriteJsonAsync(client, "manage_types", new() { ["operation"] = "set_regions", ["typeId"] = type, ["regions"] = new[] { Split(layer: 1, at: 1.0) } });
            pending.Add(split);
            JsonElement afterSplit = await LayersAsync(client, type);
            afterSplit.GetProperty("verticalRegions").GetInt32().Should().Be(1);
            afterSplit.GetProperty("editable").GetBoolean().Should().BeFalse();
            afterSplit.GetProperty("sampleHeight").GetDouble().Should().BeGreaterThan(1.0);
            JsonElement[] regions = afterSplit.GetProperty("regions").EnumerateArray().ToArray();
            regions.Should().HaveCount(3);
            regions.Count(r => r.GetProperty("layer").GetInt32() == 1).Should().Be(2);
            afterSplit.GetProperty("segments").EnumerateArray()
                .Should().Contain(s => s.GetProperty("orientation").GetString() == "horizontal" && Math.Abs(s.GetProperty("at").GetDouble() - 1.0) < 1e-3 && s.GetProperty("regions").GetArrayLength() == 2);
            string splitSignature = Signature(afterSplit);
            await ExpectRefusedAsync(client, new()
            {
                ["operation"] = "set_layers",
                ["typeId"] = type,
                ["layers"] = new[] { new Dictionary<string, object?> { ["action"] = "set", ["index"] = 0, ["thickness"] = 0.03 } },
            });

            // 3. The upper part of the core takes the finish layer.
            long upper = regions.Where(r => r.GetProperty("layer").GetInt32() == 1).OrderByDescending(r => r.GetProperty("v0").GetDouble()).First().GetProperty("id").GetInt64();
            JsonElement assigned = await WriteJsonAsync(client, "manage_types", new()
            {
                ["operation"] = "set_regions",
                ["typeId"] = type,
                ["regions"] = new[] { new Dictionary<string, object?> { ["action"] = "assign", ["regionId"] = upper, ["layer"] = 0 } },
            });
            pending.Add(assigned);
            JsonElement afterAssign = await LayersAsync(client, type);
            afterAssign.GetProperty("regions").EnumerateArray().Count(r => r.GetProperty("layer").GetInt32() == 0).Should().Be(2);
            string assignSignature = Signature(afterAssign);

            // 4. Merging the two parts of the core: the type is a plain one again.
            long segment = afterAssign.GetProperty("segments").EnumerateArray()
                .First(s => s.GetProperty("orientation").GetString() == "horizontal" && s.GetProperty("regions").GetArrayLength() == 2 && Math.Abs(s.GetProperty("at").GetDouble() - 1.0) < 1e-3)
                .GetProperty("id").GetInt64();
            JsonElement merged = await WriteJsonAsync(client, "manage_types", new()
            {
                ["operation"] = "set_regions",
                ["typeId"] = type,
                ["regions"] = new[] { new Dictionary<string, object?> { ["action"] = "merge", ["segmentId"] = segment, ["layer"] = 1 } },
            });
            pending.Add(merged);
            JsonElement afterMerge = await LayersAsync(client, type);
            afterMerge.GetProperty("verticalRegions").GetInt32().Should().Be(0);
            afterMerge.GetProperty("editable").GetBoolean().Should().BeTrue();

            // 5. Undo, last first: the split, assigned and merged states come back.
            await UndoAsync(client, merged);
            pending.Remove(merged);
            Signature(await LayersAsync(client, type)).Should().Be(assignSignature);
            await UndoAsync(client, assigned);
            pending.Remove(assigned);
            Signature(await LayersAsync(client, type)).Should().Be(splitSignature);
            await UndoAsync(client, split);
            pending.Remove(split);
            JsonElement restored = await LayersAsync(client, type);
            restored.GetRawText().Should().Be(first.GetRawText());
        }
        finally
        {
            await UndoAllAsync(client, pending);
            await SaveAsync(dev);
        }
    }

    [Fact]
    public async Task Set_layers_keeps_the_sweeps_of_a_wall_type()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        await RequireBuildingAsync(client);
        await SaveAsync(dev);
        var pending = new List<JsonElement>();
        string? previousFolders = null;

        try
        {
            long type = await DuplicateAsync(client, pending, "KeepSweeps");
            string libraries = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Autodesk", "RVT 2027", "Libraries");
            string? profileFile = Directory.Exists(libraries)
                ? Directory.EnumerateFiles(libraries, "*.rfa", SearchOption.AllDirectories)
                    .Where(f => Path.GetRelativePath(libraries, f).Split(Path.DirectorySeparatorChar) is { Length: > 2 } parts
                        && parts[1] is "Profils" or "Profiles" or "Profile" or "Profile (Imperial)")
                    .OrderBy(f => new[] { "relief", "reveal", "sweep" }.Any(k => Path.GetDirectoryName(f)!.Contains(k, StringComparison.OrdinalIgnoreCase)) ? 0 : 1)
                    .ThenBy(f => new FileInfo(f).Length)
                    .Select(f => Path.GetRelativePath(libraries, f).Replace('\\', '/'))
                    .FirstOrDefault()
                : null;
            Assert.SkipWhen(profileFile is null, "Not verified: no profile family under " + libraries + ".");
            previousFolders = await SetFoldersAsync(dev, "[{\"alias\":\"libraries\",\"path\":" + JsonSerializer.Serialize(libraries) + ",\"write\":false}]");
            pending.Add(await WriteJsonAsync(client, "load_family", new() { ["folder"] = "libraries", ["path"] = profileFile }));
            JsonElement? swept = null;
            foreach (long profile in await ProfilesAsync(client))
            {
                CallToolResult attempt = await client.CallToolRoutedAsync("run_write_tool", Gateway("manage_types", new()
                {
                    ["operation"] = "set_sweeps",
                    ["typeId"] = type,
                    ["sweeps"] = new[] { new Dictionary<string, object?> { ["kind"] = "sweep", ["side"] = "exterior", ["distance"] = 0.3, ["profileId"] = profile } },
                    ["idempotencyKey"] = Key("keep-sweep"),
                }), cancellationToken: Ct);
                if (attempt.IsError != true)
                {
                    swept = Json(Text(attempt));
                    break;
                }

                await RearmAsync();
            }

            Assert.SkipWhen(swept is null, "Not verified: the model has no profile family that suits a wall sweep.");
            pending.Add(swept!.Value);
            JsonElement withSweep = await LayersAsync(client, type);
            withSweep.GetProperty("sweeps").GetArrayLength().Should().Be(1);
            withSweep.GetProperty("editable").GetBoolean().Should().BeTrue("a sweep does not stop set_layers");

            JsonElement edited = await WriteJsonAsync(client, "manage_types", new()
            {
                ["operation"] = "set_layers",
                ["typeId"] = type,
                ["layers"] = new[] { new Dictionary<string, object?> { ["action"] = "insert", ["index"] = 0, ["thickness"] = 0.02, ["function"] = "finish1" } },
            });
            pending.Add(edited);
            JsonElement after = await LayersAsync(client, type);
            after.GetProperty("layers").GetArrayLength().Should().Be(withSweep.GetProperty("layers").GetArrayLength() + 1);
            after.GetProperty("sweeps").GetRawText().Should().Be(withSweep.GetProperty("sweeps").GetRawText(), "the sweeps survive set_layers");

            await UndoAsync(client, edited);
            pending.Remove(edited);
            JsonElement undone = await LayersAsync(client, type);
            undone.GetRawText().Should().Be(withSweep.GetRawText());
        }
        finally
        {
            await UndoAllAsync(client, pending);
            if (previousFolders is not null)
            {
                _ = await SetFoldersAsync(dev, previousFolders);
            }

            await SaveAsync(dev);
        }
    }

    [Fact]
    public async Task Analytical_member_properties_are_set_refused_by_revit_and_undone()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        long level = await RequireBuildingAsync(client);
        JsonElement framing = await CallJsonAsync(client, "list_types", new() { ["category"] = "OST_StructuralFraming", ["limit"] = 5 });
        JsonElement[] framingTypes = framing.GetProperty("data").GetProperty("items").EnumerateArray().ToArray();
        Assert.SkipWhen(framingTypes.Length == 0, "Not verified: the model has no structural framing type.");
        long framingType = framingTypes[0].GetProperty("element").GetProperty("id").GetInt64();
        await SaveAsync(dev);
        var pending = new List<JsonElement>();

        try
        {
            JsonElement beam = await WriteJsonAsync(client, "create_beam", new()
            {
                ["start"] = new[] { 120.0, 70.0 },
                ["end"] = new[] { 126.0, 70.0 },
                ["levelId"] = level,
                ["typeId"] = framingType,
            });
            pending.Add(beam);
            long beamId = beam.GetProperty("data").GetProperty("data").GetProperty("beam").GetProperty("id").GetInt64();

            // The beam needs an analytical member: switch the analytical model of the beam on when it is off.
            CallToolResult probe = await client.CallToolRoutedAsync("run_write_tool", Gateway("create_structural_joint", Analytical(beamId, new() { ["rotation"] = 0.0 }, dryRun: true)), cancellationToken: Ct);
            if (probe.IsError == true)
            {
                Text(probe).Should().Contain("no analytical element", "the only accepted refusal is a beam without analytical member");
                await RearmAsync();
                string? toggle = await AnalyticalToggleAsync(client, beamId);
                Assert.SkipWhen(toggle is null, "Not verified: the beam has no analytical member and no parameter that enables it.");
                pending.Add(await CallJsonAsync(client, "set_parameters", new()
                {
                    ["changes"] = new object[] { new Dictionary<string, object?> { ["id"] = beamId, ["parameter"] = toggle, ["value"] = 1 } },
                    ["idempotencyKey"] = Key("analytical-on"),
                }));
                probe = await client.CallToolRoutedAsync("run_write_tool", Gateway("create_structural_joint", Analytical(beamId, new() { ["rotation"] = 0.0 }, dryRun: true)), cancellationToken: Ct);
                Assert.SkipWhen(probe.IsError == true, "Not verified: the beam has no analytical member even with the analytical model switched on (" + Text(probe) + ").");
            }

            JsonElement before = Json(Text(probe)).GetProperty("data").GetProperty("data").GetProperty("analytical");
            before.GetProperty("kind").GetString().Should().Be("member");
            (await IsModifiedAsync(dev)).Should().BeFalse("a dry run rolls back");

            // Refused: nothing to change, a panel property, an unknown role, a rotation out of range, a release given twice, a section that is no type.
            await ExpectRefusedAsync(client, "create_structural_joint", Analytical(beamId, new()));
            await ExpectRefusedAsync(client, "create_structural_joint", Analytical(beamId, new() { ["thickness"] = 0.2 }));
            await ExpectRefusedAsync(client, "create_structural_joint", Analytical(beamId, new() { ["structuralRole"] = "roof" }));
            await ExpectRefusedAsync(client, "create_structural_joint", Analytical(beamId, new() { ["rotation"] = 999.0 }));
            await ExpectRefusedAsync(client, "create_structural_joint", Analytical(beamId, new() { ["startRelease"] = new Dictionary<string, object?> { ["type"] = "pinned", ["released"] = new[] { "mz" } } }));
            await ExpectRefusedAsync(client, "create_structural_joint", Analytical(beamId, new() { ["sectionTypeId"] = beamId }));

            // Releases, rotation and section type.
            int baseline = pending.Count;
            long section = framingTypes.Length > 1 ? framingTypes[1].GetProperty("element").GetProperty("id").GetInt64() : framingType;
            JsonElement edited = await WriteJsonAsync(client, "create_structural_joint", Analytical(beamId, new()
            {
                ["rotation"] = 30.0,
                ["startRelease"] = new Dictionary<string, object?> { ["type"] = "pinned" },
                ["endRelease"] = new Dictionary<string, object?> { ["released"] = new[] { "my", "mz" } },
                ["sectionTypeId"] = section,
            }));
            pending.Add(edited);
            JsonElement info = edited.GetProperty("data").GetProperty("data").GetProperty("analytical");
            info.GetProperty("rotation").GetDouble().Should().BeApproximately(30.0, 1e-3);
            info.GetProperty("startRelease").GetProperty("type").GetString().Should().Be("pinned");
            info.GetProperty("endRelease").GetProperty("type").GetString().Should().Be("user_defined");
            info.GetProperty("endRelease").GetProperty("released").EnumerateArray().Select(r => r.GetString()).Should().BeEquivalentTo(["my", "mz"]);
            info.GetProperty("sectionTypeId").GetInt64().Should().Be(section);

            // The role read from the member is accepted again.
            string? role = info.GetProperty("structuralRole").GetString();
            if (role is not null and not "unset")
            {
                JsonElement same = await WriteJsonAsync(client, "create_structural_joint", Analytical(beamId, new() { ["structuralRole"] = role }));
                pending.Add(same);
                same.GetProperty("data").GetProperty("data").GetProperty("analytical").GetProperty("structuralRole").GetString().Should().Be(role);
            }

            // Undo restores what the member had.
            while (pending.Count > baseline)
            {
                JsonElement last = pending[^1];
                pending.RemoveAt(pending.Count - 1);
                await UndoAsync(client, last);
            }

            JsonElement restored = Json(Text(await client.CallToolRoutedAsync("run_write_tool", Gateway("create_structural_joint", Analytical(beamId, new() { ["rotation"] = 0.0 }, dryRun: true)), cancellationToken: Ct)))
                .GetProperty("data").GetProperty("data").GetProperty("analytical");
            restored.GetRawText().Should().Be(before.GetRawText());
        }
        finally
        {
            await UndoAllAsync(client, pending);
            await SaveAsync(dev);
        }
    }

    [Fact]
    public async Task Connection_types_of_the_project_are_tried_and_a_detailed_one_is_refused_with_revits_message()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        long level = await RequireBuildingAsync(client);
        JsonElement framing = await CallJsonAsync(client, "list_types", new() { ["category"] = "OST_StructuralFraming", ["limit"] = 1 });
        JsonElement[] framingTypes = framing.GetProperty("data").GetProperty("items").EnumerateArray().ToArray();
        Assert.SkipWhen(framingTypes.Length == 0, "Not verified: the model has no structural framing type.");
        long framingType = framingTypes[0].GetProperty("element").GetProperty("id").GetInt64();
        await SaveAsync(dev);
        var pending = new List<JsonElement>();
        var skipped = new List<string>();

        try
        {
            var beams = new List<long>();
            foreach (double y in new[] { 130.0, 132.0 })
            {
                JsonElement beam = await WriteJsonAsync(client, "create_beam", new()
                {
                    ["start"] = new[] { 120.0, y },
                    ["end"] = new[] { 126.0, y },
                    ["levelId"] = level,
                    ["typeId"] = framingType,
                });
                pending.Add(beam);
                beams.Add(beam.GetProperty("data").GetProperty("data").GetProperty("beam").GetProperty("id").GetInt64());
            }

            // The generic connection always exists.
            JsonElement generic = await WriteJsonAsync(client, "create_structural_joint", new() { ["kind"] = "connection", ["ids"] = beams });
            pending.Add(generic);

            // Every connection type of the project: a detailed one is placed when the Steel Connections service is there, otherwise Revit refuses it.
            CallToolResult types = await client.CallToolRoutedAsync("list_types", new Dictionary<string, object?> { ["category"] = "OST_StructConnections", ["limit"] = 50 }, cancellationToken: Ct);
            long[] connectionTypes = types.IsError == true
                ? []
                : Json(Text(types)).GetProperty("data").GetProperty("items").EnumerateArray().Select(i => i.GetProperty("element").GetProperty("id").GetInt64()).ToArray();
            if (connectionTypes.Length == 0)
            {
                skipped.Add("detailed connection: the project holds no structural connection type (the Steel Connections add-in loads them)");
            }

            foreach (long connectionType in connectionTypes)
            {
                CallToolResult attempt = await client.CallToolRoutedAsync("run_write_tool", Gateway("create_structural_joint", new()
                {
                    ["kind"] = "connection",
                    ["ids"] = beams,
                    ["connectionTypeId"] = connectionType,
                    ["idempotencyKey"] = Key("typed-connection"),
                }), cancellationToken: Ct);
                if (attempt.IsError == true)
                {
                    Text(attempt).Should().Contain("Revit refused", "the refusal keeps Revit's message");
                    skipped.Add("detailed connection: Revit refused type " + connectionType.ToString(CultureInfo.InvariantCulture));
                    await RearmAsync();
                }
                else
                {
                    pending.Add(Json(Text(attempt)));
                }
            }
        }
        finally
        {
            await UndoAllAsync(client, pending);
            await SaveAsync(dev);
        }

        Assert.SkipWhen(skipped.Count > 0, "Not verified: " + string.Join("; ", skipped));
    }

    // The parameter that switches the analytical model of an element on, found by its name in any Revit language.
    private static async Task<string?> AnalyticalToggleAsync(McpClient client, long id)
    {
        JsonElement all = await CallJsonAsync(client, "get_parameters", new() { ["id"] = id });
        foreach (JsonElement item in all.GetProperty("data").GetProperty("items").EnumerateArray())
        {
            JsonElement parameter = item.GetProperty("parameter");
            string? builtIn = parameter.TryGetProperty("builtIn", out JsonElement b) && b.ValueKind == JsonValueKind.String ? b.GetString() : null;
            string name = parameter.TryGetProperty("name", out JsonElement n) ? (n.ValueKind == JsonValueKind.String ? n.GetString() : n.GetRawText()) ?? string.Empty : string.Empty;
            bool analytical = (builtIn ?? string.Empty).Contains("ANALYTICAL", StringComparison.OrdinalIgnoreCase)
                || name.Contains("analytical", StringComparison.OrdinalIgnoreCase)
                || name.Contains("analytique", StringComparison.OrdinalIgnoreCase);
            if (analytical && item.TryGetProperty("isReadOnly", out JsonElement ro) && ro.ValueKind == JsonValueKind.False)
            {
                return builtIn ?? name;
            }
        }

        return null;
    }

    private static Dictionary<string, object?> Split(int? layer = null, double at = 1.0, long? regionId = null, string direction = "horizontal")
    {
        var edit = new Dictionary<string, object?> { ["action"] = "split", ["direction"] = direction, ["at"] = at };
        if (layer is { } l)
        {
            edit["layer"] = l;
        }

        if (regionId is { } r)
        {
            edit["regionId"] = r;
        }

        return edit;
    }

    private static Dictionary<string, object?> Analytical(long hostId, Dictionary<string, object?> edit, bool dryRun = false)
    {
        var arguments = new Dictionary<string, object?> { ["kind"] = "analytical_properties", ["hostId"] = hostId, ["analytical"] = edit, ["idempotencyKey"] = Key("analytical") };
        if (dryRun)
        {
            arguments["dryRun"] = true;
        }

        return arguments;
    }

    // The regions as layer and corners, without ids: Revit renumbers regions when they are split, merged or restored.
    private static string Signature(JsonElement layers) =>
        string.Join(
            ";",
            layers.GetProperty("regions").EnumerateArray()
                .Select(r => string.Join("|", r.GetProperty("layer").GetInt32(), Round(r, "u0"), Round(r, "u1"), Round(r, "v0"), Round(r, "v1")))
                .OrderBy(s => s, StringComparer.Ordinal));

    private static string Round(JsonElement region, string name) =>
        Math.Round(region.GetProperty(name).GetDouble(), 3).ToString("0.###", CultureInfo.InvariantCulture);

    private static async Task<long> RequireBuildingAsync(McpClient client)
    {
        JsonElement levels = await CallJsonAsync(client, "list_levels", new());
        JsonElement[] items = levels.GetProperty("data").GetProperty("items").EnumerateArray().ToArray();
        Assert.SkipUnless(items.Any(l => l.GetProperty("name").GetString() == "B L01"), "Requires BIMproxy-Test-Building.rvt.");
        return items.First(l => l.GetProperty("name").GetString() == "B L01").GetProperty("element").GetProperty("id").GetInt64();
    }

    private static async Task<long> DuplicateAsync(McpClient client, List<JsonElement> pending, string label)
    {
        JsonElement duplicated = await WriteJsonAsync(client, "manage_types", new() { ["operation"] = "duplicate", ["typeId"] = SourceWallType, ["newName"] = "BIMproxy " + label + " " + Guid.NewGuid().ToString("N")[..6] });
        pending.Add(duplicated);
        return duplicated.GetProperty("data").GetProperty("data").GetProperty("types")[0].GetProperty("id").GetInt64();
    }

    private static async Task<JsonElement> LayersAsync(McpClient client, long typeId)
    {
        JsonElement types = await CallJsonAsync(client, "list_types", new() { ["category"] = "OST_Walls", ["includeLayers"] = true, ["limit"] = 500 });
        return types.GetProperty("data").GetProperty("items").EnumerateArray()
            .First(t => t.GetProperty("element").GetProperty("id").GetInt64() == typeId)
            .GetProperty("layers").Clone();
    }

    private static async Task<List<long>> ProfilesAsync(McpClient client)
    {
        CallToolResult result = await client.CallToolRoutedAsync("list_types", new Dictionary<string, object?> { ["category"] = "OST_ProfileFamilies", ["limit"] = 200 }, cancellationToken: Ct);
        return result.IsError == true
            ? []
            : Json(Text(result)).GetProperty("data").GetProperty("items").EnumerateArray().Select(i => i.GetProperty("element").GetProperty("id").GetInt64()).ToList();
    }

    private static Task ExpectRefusedAsync(McpClient client, Dictionary<string, object?> arguments) => ExpectRefusedAsync(client, "manage_types", arguments);

    // Deliberate refusals in a row would trip the circuit breaker.
    private static async Task ExpectRefusedAsync(McpClient client, string tool, Dictionary<string, object?> arguments)
    {
        arguments["idempotencyKey"] = Key("refused");
        CallToolResult result = await client.CallToolRoutedAsync("run_write_tool", Gateway(tool, arguments), cancellationToken: Ct);
        result.IsError.Should().BeTrue(tool + " must refuse: " + Text(result));
        await RearmAsync();
    }

    private static async Task RearmAsync()
    {
        using ClientSession dev = await ConnectDevAsync();
        _ = await dev.Connection.SendRequestAsync(IpcProtocol.DevMethodPrefix + "circuitBreaker", Json("{\"action\":\"rearm\"}"), Ct);
    }

    private static async Task UndoAsync(McpClient client, JsonElement write) =>
        _ = await CallJsonAsync(client, "undo_action", new() { ["callId"] = UndoId(write), ["idempotencyKey"] = Key("undo") });

    private static async Task UndoAllAsync(McpClient client, List<JsonElement> pending)
    {
        for (int i = pending.Count - 1; i >= 0; i--)
        {
            _ = await client.CallToolRoutedAsync("undo_action", new Dictionary<string, object?> { ["callId"] = UndoId(pending[i]), ["idempotencyKey"] = Key("cleanup") }, cancellationToken: Ct);
        }
    }

    private static async Task<bool> IsModifiedAsync(ClientSession dev)
    {
        JsonElement raw = await dev.Connection.SendRequestAsync(IpcProtocol.HostStatusMethod, Json("{}"), Ct);
        HostStatusResult status = raw.Deserialize(ContractsJsonContext.Default.HostStatusResult)!;
        return status.Documents.Single(d => d.IsActive).IsModified;
    }
}
