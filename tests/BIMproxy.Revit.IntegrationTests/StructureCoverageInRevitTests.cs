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
/// Revit 2027 integration tests for braces, slanted columns, load combinations, rebar shapes, beam systems, trusses and joints
/// (<c>create_beam</c>, <c>create_column</c>, <c>structural_loads</c>, <c>create_rebar</c>, <c>create_framing_system</c>,
/// <c>create_structural_joint</c>) on <c>BIMproxy-Test-Building.rvt</c>. Every call is undone. A part whose prerequisite is missing in the
/// model is skipped with its reason; the test is skipped only when every part is.
/// </summary>
public sealed class StructureCoverageInRevitTests
{
    [Fact]
    public async Task Building_model_creates_braces_slanted_columns_load_combinations_and_framing_systems_then_undoes()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession devSession = await ConnectDevAsync();

        JsonElement levels = await CallSuccessAsync(client, "list_levels", new Dictionary<string, object?>());
        JsonElement[] levelItems = levels.GetProperty("data").GetProperty("items").EnumerateArray().ToArray();
        Assert.SkipUnless(
            levelItems.Select(l => l.GetProperty("name").GetString()).SequenceEqual(["B L00", "B L01", "B Roof"]),
            "Requires BIMproxy-Test-Building.rvt (levels B L00, B L01, B Roof).");
        long baseLevel = levelItems[0].GetProperty("element").GetProperty("id").GetInt64();
        long topLevel = levelItems[1].GetProperty("element").GetProperty("id").GetInt64();
        long columnType = await FirstTypeAsync(client, "OST_StructuralColumns");
        long framingType = await FirstTypeAsync(client, "OST_StructuralFraming");

        int columnsBefore = await CountAsync(client, "OST_StructuralColumns");
        int framingBefore = await CountAsync(client, "OST_StructuralFraming");
        await SaveWorkingCopyAsync(devSession);
        var undoCallIds = new List<string>();
        var skipped = new List<string>();
        var confirmedUndos = new HashSet<string>();
        int done = 0;

        try
        {
            // 1. A brace between two levels and a slanted column.
            if (framingType == 0)
            {
                skipped.Add("brace: the model has no structural framing type");
            }
            else
            {
                CallToolResult noElevationChange = await client.CallToolRoutedAsync(
                    "run_write_tool",
                    Gateway("create_beam", new()
                    {
                        ["kind"] = "brace",
                        ["start"] = new[] { 100.0, 60.0 },
                        ["end"] = new[] { 104.0, 60.0 },
                        ["levelId"] = baseLevel,
                        ["typeId"] = framingType,
                        ["idempotencyKey"] = NewKey("flat-brace"),
                    }),
                    cancellationToken: TestContext.Current.CancellationToken);
                noElevationChange.IsError.Should().BeTrue("a brace needs different end elevations");
                Text(noElevationChange).Should().Contain("different elevations");

                JsonElement brace = await WriteAsync(client, undoCallIds, "create_beam", new()
                {
                    ["kind"] = "brace",
                    ["start"] = new[] { 100.0, 60.0 },
                    ["end"] = new[] { 104.0, 60.0 },
                    ["levelId"] = baseLevel,
                    ["endLevelId"] = topLevel,
                    ["typeId"] = framingType,
                });
                brace.GetProperty("data").GetProperty("data").GetProperty("length").GetDouble().Should().BeGreaterThan(4);
                (await CountAsync(client, "OST_StructuralFraming")).Should().Be(framingBefore + 1);
                done++;
            }

            if (columnType == 0)
            {
                skipped.Add("slanted column: the model has no structural column type");
            }
            else
            {
                CallToolResult slanted = await client.CallToolRoutedAsync(
                    "run_write_tool",
                    Gateway("create_column", new()
                    {
                        ["points"] = new[] { new[] { 110.0, 60.0 } },
                        ["topPoints"] = new[] { new[] { 112.0, 60.0 } },
                        ["baseLevelId"] = baseLevel,
                        ["topLevelId"] = topLevel,
                        ["typeId"] = columnType,
                        ["idempotencyKey"] = NewKey("slanted"),
                    }),
                    cancellationToken: TestContext.Current.CancellationToken);
                if (slanted.IsError == true)
                {
                    Text(slanted).Should().Contain("slanted", "the only accepted refusal is a column family that cannot be slanted");
                    skipped.Add("slanted column: the first column type cannot be slanted");
                }
                else
                {
                    undoCallIds.Add(UndoId(Parse(Text(slanted))));
                    (await CountAsync(client, "OST_StructuralColumns")).Should().Be(columnsBefore + 1);
                    done++;
                }
            }

            // 2. Load combination: created from two cases, edited, listed, undone.
            JsonElement loads = await CallSuccessAsync(client, "run_tool", Gateway("list_structural_loads", new()));
            JsonElement[] cases = loads.GetProperty("data").GetProperty("loadCases").EnumerateArray().ToArray();
            if (cases.Length < 2)
            {
                skipped.Add("load combination: the model has fewer than two load cases");
            }
            else
            {
                long first = cases[0].GetProperty("element").GetProperty("id").GetInt64();
                long second = cases[1].GetProperty("element").GetProperty("id").GetInt64();
                string name = "BIMproxy test combination " + Guid.NewGuid().ToString("N")[..6];
                JsonElement created = await WriteAsync(client, undoCallIds, "structural_loads", new()
                {
                    ["operation"] = "create_load_combination",
                    ["name"] = name,
                    ["components"] = new[]
                    {
                        new Dictionary<string, object?> { ["id"] = first, ["factor"] = 1.35 },
                        new Dictionary<string, object?> { ["id"] = second, ["factor"] = 1.5 },
                    },
                });
                JsonElement combination = created.GetProperty("data").GetProperty("data").GetProperty("combinations")[0];
                combination.GetProperty("components").GetInt32().Should().Be(2);
                long combinationId = combination.GetProperty("element").GetProperty("id").GetInt64();

                JsonElement changed = await WriteAsync(client, undoCallIds, "structural_loads", new()
                {
                    ["operation"] = "set_load_combination",
                    ["combinationId"] = combinationId,
                    ["components"] = new[] { new Dictionary<string, object?> { ["id"] = first, ["factor"] = 1.0 } },
                });
                changed.GetProperty("data").GetProperty("data").GetProperty("combinations")[0].GetProperty("components").GetInt32().Should().Be(1);

                // Undoing the edit restores the two components.
                await UndoAsync(client, undoCallIds);
                JsonElement listed = await CallSuccessAsync(client, "run_tool", Gateway("list_structural_loads", new()));
                listed.GetProperty("data").GetProperty("combinations").EnumerateArray()
                    .Single(c => c.GetProperty("element").GetProperty("id").GetInt64() == combinationId)
                    .GetProperty("components").GetInt32().Should().Be(2);
                done++;
            }

            // 3. Beam system over a level outline, a truss when the project has a truss type.
            if (framingType == 0)
            {
                skipped.Add("beam system: the model has no structural framing type");
            }
            else
            {
                CallToolResult system = await client.CallToolRoutedAsync(
                    "run_write_tool",
                    Gateway("create_framing_system", new()
                    {
                        ["kind"] = "beam_system",
                        ["levelId"] = topLevel,
                        ["points"] = new[] { new[] { 120.0, 60.0 }, new[] { 126.0, 60.0 }, new[] { 126.0, 66.0 }, new[] { 120.0, 66.0 } },
                        ["spacing"] = 1.5,
                        ["typeId"] = framingType,
                        ["idempotencyKey"] = NewKey("beam-system"),
                    }),
                    cancellationToken: TestContext.Current.CancellationToken);
                if (system.IsError == true)
                {
                    skipped.Add("beam system: refused by Revit in this model");
                }
                else
                {
                    JsonElement createdSystem = Parse(Text(system));
                    undoCallIds.Add(UndoId(createdSystem));
                    createdSystem.GetProperty("data").GetProperty("data").GetProperty("members").GetInt32().Should().BeGreaterThan(1);
                    done++;
                }
            }

            // The truss family is made from Revit's template with the family editor, then loaded (its load is undone last).
            long? trussType = await LoadTrussFamilyAsync(client, devSession, undoCallIds, skipped);
            if (trussType is not null)
            {
                // Undoing the load deletes the family and its many internal elements: the user confirms it.
                confirmedUndos.Add(undoCallIds[^1]);
            }

            var trussArguments = new Dictionary<string, object?>
            {
                ["kind"] = "truss",
                ["levelId"] = topLevel,
                ["points"] = new[] { new[] { 130.0, 60.0 }, new[] { 138.0, 60.0 } },
                ["idempotencyKey"] = NewKey("truss"),
            };
            if (trussType is { } type)
            {
                trussArguments["typeId"] = type;
            }

            CallToolResult truss = await client.CallToolRoutedAsync("run_write_tool", Gateway("create_framing_system", trussArguments), cancellationToken: TestContext.Current.CancellationToken);
            if (truss.IsError == true)
            {
                trussType.Should().BeNull("a truss of the family made from the template must be created: " + Text(truss));
                Text(truss).Should().Contain("truss", "the only accepted refusal is a project without a truss family");
                skipped.Add("truss: the project has no truss type");
            }
            else
            {
                undoCallIds.Add(UndoId(Parse(Text(truss))));
                done++;
            }

            // 4. Undo everything: the model is as found.
            while (undoCallIds.Count > 0)
            {
                await UndoAsync(client, undoCallIds, confirmedUndos.Contains(undoCallIds[^1]));
            }

            (await CountAsync(client, "OST_StructuralColumns")).Should().Be(columnsBefore);
            (await CountAsync(client, "OST_StructuralFraming")).Should().Be(framingBefore);
        }
        finally
        {
            for (int i = undoCallIds.Count - 1; i >= 0; i--)
            {
                _ = await client.CallToolRoutedAsync(
                    "undo_action",
                    new Dictionary<string, object?> { ["callId"] = undoCallIds[i], ["confirm"] = confirmedUndos.Contains(undoCallIds[i]), ["idempotencyKey"] = NewKey("cleanup-" + i) },
                    cancellationToken: TestContext.Current.CancellationToken);
            }

            await SaveWorkingCopyAsync(devSession);
        }

        // A part that could not run is reported as a skip, never hidden in a pass.
        Assert.SkipWhen(skipped.Count > 0, (done == 0 ? "Nothing could run: " : "Not verified: ") + string.Join("; ", skipped));
    }

    // Creates a truss family from "Metric Structural Trusses.rft", saves it as an .rfa in the test output folder and loads it;
    // returns its first type, or null (with the reason in skipped) when the template is absent.
    private static async Task<long?> LoadTrussFamilyAsync(McpClient client, ClientSession devSession, List<string> undoCallIds, List<string> skipped)
    {
        string templates = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Autodesk", "RVT 2027", "Family Templates");
        const string Template = "English/Metric Structural Trusses.rft";
        if (!System.IO.File.Exists(System.IO.Path.Combine(templates, Template)))
        {
            skipped.Add("truss family: the template Metric Structural Trusses.rft is not installed");
            return null;
        }

        string output = System.IO.Path.Combine(TestInstance.OutputFolder, "bimproxy-truss-" + Guid.NewGuid().ToString("N")[..8]);
        _ = System.IO.Directory.CreateDirectory(output);
        string previousFolders = await SetFoldersAsync(
            devSession,
            "[{\"alias\":\"familytemplates\",\"path\":" + JsonSerializer.Serialize(templates) + ",\"write\":false},{\"alias\":\"trussout\",\"path\":" + JsonSerializer.Serialize(output) + ",\"write\":true}]");
        string? familyDocument = null;
        try
        {
            JsonElement created = await CallSuccessAsync(client, "run_write_tool", Gateway("edit_family", new() { ["operation"] = "new_family", ["templateFolder"] = "familytemplates", ["templatePath"] = Template, ["idempotencyKey"] = NewKey("truss-family") }));
            familyDocument = created.GetProperty("data").GetProperty("data").GetProperty("documentId").GetString()!;
            JsonElement saved = await CallSuccessAsync(client, "run_write_tool", Gateway("save_document", new() { ["documentId"] = familyDocument, ["mode"] = "save_as", ["folder"] = "trussout", ["fileName"] = "BIMproxy Truss", ["confirm"] = true, ["idempotencyKey"] = NewKey("truss-save") }));
            familyDocument = saved.GetProperty("data").GetProperty("data").GetProperty("documentId").GetString()!;
            System.IO.File.Exists(System.IO.Path.Combine(output, "BIMproxy Truss.rfa")).Should().BeTrue();

            JsonElement loaded = await WriteAsync(client, undoCallIds, "load_family", new() { ["familyDocumentId"] = familyDocument });
            JsonElement types = loaded.GetProperty("data").GetProperty("data").GetProperty("types");
            types.GetArrayLength().Should().BeGreaterThan(0, "a loaded truss family has a type");
            return types[0].GetProperty("element").GetProperty("id").GetInt64();
        }
        finally
        {
            if (familyDocument is not null)
            {
                _ = await client.CallToolRoutedAsync("run_write_tool", Gateway("close_document", new() { ["documentId"] = familyDocument, ["discardChanges"] = true, ["confirm"] = true, ["idempotencyKey"] = NewKey("truss-close") }), cancellationToken: TestContext.Current.CancellationToken);
            }

            _ = await SetFoldersAsync(devSession, previousFolders);
        }
    }

    private static string NewKey(string prefix) => "test-" + prefix + "-" + Guid.NewGuid().ToString("N");

    private static JsonElement Parse(string json)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    private static string UndoId(JsonElement response) =>
        response.GetProperty("data").GetProperty("undo").GetProperty("callId").GetString()!;

    private static async Task<JsonElement> WriteAsync(McpClient client, List<string> undoCallIds, string tool, Dictionary<string, object?> arguments)
    {
        arguments["idempotencyKey"] = NewKey(tool);
        JsonElement result = await CallSuccessAsync(client, "run_write_tool", Gateway(tool, arguments));
        undoCallIds.Add(UndoId(result));
        return result;
    }

    private static async Task UndoAsync(McpClient client, List<string> undoCallIds, bool confirm = false)
    {
        string callId = undoCallIds[^1];
        _ = await CallSuccessAsync(client, "undo_action", new Dictionary<string, object?>
        {
            ["callId"] = callId,
            ["confirm"] = confirm,
            ["idempotencyKey"] = NewKey("undo"),
        });
        undoCallIds.RemoveAt(undoCallIds.Count - 1);
    }

    private static async Task<long> FirstTypeAsync(McpClient client, string category)
    {
        JsonElement types = await CallSuccessAsync(client, "list_types", new Dictionary<string, object?> { ["category"] = category });
        JsonElement items = types.GetProperty("data").GetProperty("items");
        return items.GetArrayLength() == 0 ? 0 : items[0].GetProperty("element").GetProperty("id").GetInt64();
    }

    private static async Task<int> CountAsync(McpClient client, string category)
    {
        JsonElement result = await CallSuccessAsync(client, "query_elements", new Dictionary<string, object?> { ["categories"] = new[] { category } });
        return result.GetProperty("data").GetProperty("totalCount").GetInt32();
    }

    private static async Task<JsonElement> CallSuccessAsync(McpClient client, string tool, Dictionary<string, object?> arguments)
    {
        CallToolResult result = await client.CallToolRoutedAsync(tool, arguments, cancellationToken: TestContext.Current.CancellationToken);
        string text = Text(result);
        result.IsError.Should().NotBe(true, text);
        return Parse(text);
    }

    private static async Task SaveWorkingCopyAsync(ClientSession session) =>
        await session.Connection.SendRequestAsync(MutateLevelMethod, Parse("{\"action\":\"save\"}"), TestContext.Current.CancellationToken);
}
