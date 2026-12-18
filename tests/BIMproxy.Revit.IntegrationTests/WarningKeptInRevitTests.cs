// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Contracts.Tools.Expert;
using BIMproxy.Transport.Hosting;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using static BIMproxy.Revit.IntegrationTests.AcceptanceSupport;
using static BIMproxy.Revit.IntegrationTests.VerificationSupport;

namespace BIMproxy.Revit.IntegrationTests;

/// <summary>
/// Revit 2027: a warning of Revit stays in the model and comes back with its name; only an error rolls back; a call can ask for
/// the strict behaviour (ADR 0037 section 1). Runs on <c>BIMproxy-Test-Building.rvt</c>, far from the building; everything created
/// is removed. The warning is found by its GUID, never by its text, so the tests do not depend on the language of Revit.
/// </summary>
public sealed class WarningKeptInRevitTests
{
    private const string L00 = "B L00";
    private const string ExpertModeMethod = IpcProtocol.DevMethodPrefix + "expertMode";
    private const string RoomsInRegionName = "RoomFailures.RoomsInSameRegionRooms";

    private const string RoomsInRegionGuidScript = "ctx.Return(BuiltInFailures.RoomFailures.RoomsInSameRegionRooms.Guid.ToString(\"D\"));";

    [Fact]
    public async Task Deleting_the_wall_between_two_rooms_keeps_the_warning_in_the_model_and_returns_it_by_name()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        var cleanup = new List<long>();
        _ = await dev.Connection.SendRequestAsync(ExpertModeMethod, Parse("{\"mode\":\"trust\"}"), TestContext.Current.CancellationToken);
        try
        {
            string guid = await ReturnedAsync(client, RoomsInRegionGuidScript);
            Scene scene = await BuildSceneAsync(client, dev, 400, cleanup);
            (await WarningCountAsync(client, guid)).Should().Be(0, "the two rooms are separated");

            JsonElement response = await CallSuccessAsync(client, "delete_elements", Delete(scene.Partition));
            cleanup.Remove(scene.Partition);

            (await WallIdsAsync(dev)).Should().NotContain(scene.Partition, "the write is applied");
            JsonElement warning = WarningsOf(response).Single(w => w.GetProperty("failureId").GetString() == guid);
            warning.GetProperty("code").GetString().Should().Be("revit_warning");
            warning.GetProperty("failureName").GetString().Should().Be(RoomsInRegionName);
            warning.GetProperty("elementIds").EnumerateArray().Select(e => e.GetInt64()).Intersect(scene.Rooms).Should().NotBeEmpty("the warning names the rooms");

            // No dialog waited for the user: a dialog would have failed the call with revit_dialog_open.
            JsonElement lastWrite = await CallSuccessAsync(client, "qa_check", new Dictionary<string, object?> { ["check"] = "last_write" });
            lastWrite.GetRawText().Should().Contain("revit_warning_kept");
            (await WarningCountAsync(client, guid)).Should().BeGreaterThan(0, "Revit keeps this warning in Document.GetWarnings()");
        }
        finally
        {
            _ = await dev.Connection.SendRequestAsync(ExpertModeMethod, Parse("{\"mode\":\"off\"}"), TestContext.Current.CancellationToken);
            await DeleteAsync(client, cleanup);
        }
    }

    [Fact]
    public async Task With_rollback_the_same_delete_changes_nothing_and_names_the_failure_unless_the_name_is_accepted()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        var cleanup = new List<long>();
        _ = await dev.Connection.SendRequestAsync(ExpertModeMethod, Parse("{\"mode\":\"trust\"}"), TestContext.Current.CancellationToken);
        try
        {
            string guid = await ReturnedAsync(client, RoomsInRegionGuidScript);
            Scene scene = await BuildSceneAsync(client, dev, 420, cleanup);

            Dictionary<string, object?> strict = Delete(scene.Partition);
            strict["onWarning"] = "rollback";
            (bool isError, JsonElement error) = await CallRawAsync(client, "delete_elements", strict);

            isError.Should().BeTrue();
            error.GetProperty("error").GetProperty("code").GetString().Should().Be("revit_failure");
            error.GetProperty("error").GetProperty("details").GetProperty("failureName").GetString().Should().Be(RoomsInRegionName);
            (await WallIdsAsync(dev)).Should().Contain(scene.Partition, "nothing changed");
            (await WarningCountAsync(client, guid)).Should().Be(0);

            // The name is accepted: the write is applied and the warning comes back.
            Dictionary<string, object?> accepted = Delete(scene.Partition);
            accepted["onWarning"] = "rollback";
            accepted["acceptWarnings"] = new[] { RoomsInRegionName };
            JsonElement response = await CallSuccessAsync(client, "delete_elements", accepted);
            cleanup.Remove(scene.Partition);
            (await WallIdsAsync(dev)).Should().NotContain(scene.Partition);
            WarningsOf(response).Should().Contain(w => w.GetProperty("failureName").GetString() == RoomsInRegionName);
        }
        finally
        {
            _ = await dev.Connection.SendRequestAsync(ExpertModeMethod, Parse("{\"mode\":\"off\"}"), TestContext.Current.CancellationToken);
            await DeleteAsync(client, cleanup);
        }
    }

    [Fact]
    public async Task An_unknown_warning_name_is_invalid_arguments_with_the_closest_names()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        (long level, long typeId) = await SetUpAsync(client, dev);
        List<long> walls = await CreateWallsAsync(client, typeId, level, [[440, 100], [446, 100]]);
        try
        {
            Dictionary<string, object?> arguments = Delete(walls[0]);
            arguments["dryRun"] = true;
            arguments["onWarning"] = "rollback";
            arguments["acceptWarnings"] = new[] { "RoomFailures.RoomsInSameRegionRoom" };
            (bool isError, JsonElement error) = await CallRawAsync(client, "delete_elements", arguments);

            isError.Should().BeTrue();
            error.GetProperty("error").GetProperty("code").GetString().Should().Be("invalid_arguments");
            error.GetProperty("error").GetProperty("hint").GetString().Should().Contain(RoomsInRegionName);
        }
        finally
        {
            await DeleteAsync(client, walls);
        }
    }

    [Fact]
    public async Task In_a_batch_the_warning_names_its_step_and_a_dry_run_returns_it_and_leaves_nothing()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        var cleanup = new List<long>();
        try
        {
            Scene scene = await BuildSceneAsync(client, dev, 460, cleanup);
            long[] before = await WallIdsAsync(dev);
            Dictionary<string, object?> batch = BatchOfThree(scene, typeId: scene.TypeId, level: scene.Level);

            batch["dryRun"] = true;
            JsonElement dry = await CallSuccessAsync(client, "execute_batch", batch);
            WarningsOf(dry).Should().Contain(w => w.GetProperty("failureName").GetString() == RoomsInRegionName && w.GetProperty("message").GetString()!.StartsWith("step 2", StringComparison.Ordinal));
            (await WallIdsAsync(dev)).Should().Equal(before, "a dry run leaves nothing");

            batch["dryRun"] = false;
            batch["confirm"] = true;
            batch["idempotencyKey"] = NewKey("batch");
            JsonElement applied = await CallSuccessAsync(client, "execute_batch", batch);
            cleanup.Remove(scene.Partition);
            cleanup.AddRange(Created(applied));
            JsonElement warning = WarningsOf(applied).Single(w => w.GetProperty("failureName").GetString() == RoomsInRegionName);
            warning.GetProperty("message").GetString().Should().StartWith("step 2");
            (await WallIdsAsync(dev)).Should().NotContain(scene.Partition);

            JsonElement lastWrite = await CallSuccessAsync(client, "qa_check", new Dictionary<string, object?> { ["check"] = "last_write" });
            lastWrite.GetRawText().Should().Contain("revit_warning_kept").And.Contain("step 2");
        }
        finally
        {
            await DeleteAsync(client, cleanup);
        }
    }

    [Fact]
    public async Task A_name_in_an_element_does_not_reach_the_warning_text()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        var cleanup = new List<long>();
        _ = await dev.Connection.SendRequestAsync(ExpertModeMethod, Parse("{\"mode\":\"trust\"}"), TestContext.Current.CancellationToken);
        try
        {
            Scene scene = await BuildSceneAsync(client, dev, 480, cleanup);
            string rename = "var room = (Autodesk.Revit.DB.Architecture.Room)ctx.Document.GetElement(new ElementId(" + scene.Rooms[0].ToString(CultureInfo.InvariantCulture) + "L));"
                + " using (var t = new Transaction(ctx.Document, \"canary\")) { t.Start(); room.Name = \"Canary Tower\"; t.Commit(); }";
            _ = await CallSuccessAsync(client, ExecuteCsharpTool.Name, new Dictionary<string, object?>
            {
                ["code"] = rename,
                ["purpose"] = "Name a room for the privacy check.",
                ["mode"] = "write",
                ["idempotencyKey"] = NewKey("canary"),
            });

            CallToolResult result = await client.CallToolRoutedAsync("delete_elements", Delete(scene.Partition), cancellationToken: TestContext.Current.CancellationToken);
            string text = result.Content.OfType<TextContentBlock>().Single().Text;
            cleanup.Remove(scene.Partition);
            result.IsError.Should().NotBe(true, text);
            using JsonDocument document = JsonDocument.Parse(text);
            Assert.SkipWhen(document.RootElement.GetProperty("privacy").GetString() == "open", "The Open privacy level shows real names.");
            text.Should().NotContain("Canary Tower");
        }
        finally
        {
            _ = await dev.Connection.SendRequestAsync(ExpertModeMethod, Parse("{\"mode\":\"off\"}"), TestContext.Current.CancellationToken);
            await DeleteAsync(client, cleanup);
        }
    }

    private static Dictionary<string, object?> BatchOfThree(Scene scene, long typeId, long level) => new()
    {
        ["operations"] = new object[]
        {
            new Dictionary<string, object?>
            {
                ["tool"] = "create_wall",
                ["arguments"] = new Dictionary<string, object?> { ["points"] = new[] { new[] { 460.0, 120.0 }, new[] { 466.0, 120.0 } }, ["typeId"] = typeId, ["baseLevelId"] = level, ["height"] = 3.0 },
            },
            new Dictionary<string, object?>
            {
                ["tool"] = "delete_elements",
                ["arguments"] = new Dictionary<string, object?> { ["ids"] = new[] { scene.Partition } },
            },
            new Dictionary<string, object?>
            {
                ["tool"] = "create_wall",
                ["arguments"] = new Dictionary<string, object?> { ["points"] = new[] { new[] { 460.0, 124.0 }, new[] { 466.0, 124.0 } }, ["typeId"] = typeId, ["baseLevelId"] = level, ["height"] = 3.0 },
            },
        },
        ["confirm"] = true,
    };

    private static Dictionary<string, object?> Delete(long id) => new()
    {
        ["ids"] = new[] { id },
        ["confirm"] = true,
        ["idempotencyKey"] = NewKey("delete-partition"),
    };

    private static IEnumerable<JsonElement> WarningsOf(JsonElement response) =>
        response.TryGetProperty("warnings", out JsonElement warnings)
            ? warnings.EnumerateArray().Where(w => w.GetProperty("code").GetString() == "revit_warning")
            : [];

    private static async Task<(long Level, long TypeId)> SetUpAsync(McpClient client, ClientSession dev)
    {
        Dictionary<string, (long Id, double Elevation)> levels = await LevelsAsync(client);
        Assert.SkipUnless(levels.ContainsKey(L00), "Requires BIMproxy-Test-Building.rvt (level B L00).");
        return (levels[L00].Id, await WallTypeIdAsync(client, dev));
    }

    // A closed 6 m by 6 m rectangle cut in two by a partition, with a room on each side.
    private static async Task<Scene> BuildSceneAsync(McpClient client, ClientSession dev, double x, List<long> cleanup)
    {
        (long level, long typeId) = await SetUpAsync(client, dev);
        List<long> outer = await CreateWallsAsync(client, typeId, level, [[x, 100], [x + 6, 100], [x + 6, 106], [x, 106]], closed: true);
        cleanup.AddRange(outer);
        List<long> partition = await CreateWallsAsync(client, typeId, level, [[x + 3, 100], [x + 3, 106]]);
        cleanup.AddRange(partition);
        var rooms = new List<long>();
        foreach (double offset in new[] { 1.5, 4.5 })
        {
            JsonElement room = await CallSuccessAsync(client, "create_room", new Dictionary<string, object?>
            {
                ["levelId"] = level,
                ["point"] = new[] { x + offset, 103.0 },
                ["idempotencyKey"] = NewKey("room"),
            });
            rooms.Add(room.GetProperty("data").GetProperty("data").GetProperty("rooms")[0].GetProperty("element").GetProperty("id").GetInt64());
        }

        cleanup.AddRange(rooms);
        return new Scene(level, typeId, partition[0], [.. rooms]);
    }

    private static async Task<(bool IsError, JsonElement Json)> CallRawAsync(McpClient client, string tool, Dictionary<string, object?> arguments)
    {
        CallToolResult result = await client.CallToolRoutedAsync(tool, arguments, cancellationToken: TestContext.Current.CancellationToken);
        using JsonDocument document = JsonDocument.Parse(result.Content.OfType<TextContentBlock>().Single().Text);
        return (result.IsError == true, document.RootElement.Clone());
    }

    private static async Task<string> ReturnedAsync(McpClient client, string code)
    {
        JsonElement response = await CallSuccessAsync(client, ExecuteCsharpTool.Name, new Dictionary<string, object?>
        {
            ["code"] = code,
            ["purpose"] = "Read a value of the model.",
            ["mode"] = "read",
            ["idempotencyKey"] = NewKey("read"),
        });
        string json = response.GetProperty("data").GetProperty("data").GetProperty("result").GetString()!;
        using JsonDocument returned = JsonDocument.Parse(json);
        return returned.RootElement.ValueKind == JsonValueKind.String ? returned.RootElement.GetString()! : returned.RootElement.GetRawText();
    }

    private static async Task<int> WarningCountAsync(McpClient client, string guid)
    {
        string count = await ReturnedAsync(
            client,
            "int n = 0; foreach (var w in ctx.Document.GetWarnings()) { if (w.GetFailureDefinitionId().Guid.ToString(\"D\") == \"" + guid + "\") { n++; } } ctx.Return(n);");
        return int.Parse(count, CultureInfo.InvariantCulture);
    }

    private sealed record Scene(long Level, long TypeId, long Partition, long[] Rooms);
}
