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
/// Revit 2027 integration tests of the elements a session created (they do not count in the confirmation thresholds) and of the
/// active document check that costs no call. Run on <c>BIMproxy-Test-Building.rvt</c>. Nothing here depends on the language of
/// Revit: only error codes, counts and tool names are checked.
/// </summary>
public sealed class OwnElementsInRevitTests
{
    private const int WallCount = 60;
    private const string ListTestWallsMethod = IpcProtocol.DevMethodPrefix + "listTestWalls";
    private const string ResetWriteWindowMethod = IpcProtocol.DevMethodPrefix + "resetWriteWindow";
    private const string FamilyDocumentMethod = IpcProtocol.DevMethodPrefix + "familyDocument";
    private const string JournalMethod = IpcProtocol.DevMethodPrefix + "reveal";
    private const string ApprovalModeMethod = IpcProtocol.DevMethodPrefix + "approvalMode";

    [Fact]
    public async Task Walls_the_session_created_are_deleted_without_confirmation()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        Fixture fx = await ResolveFixtureAsync(client, dev);
        var cleanup = new List<long>();

        try
        {
            long[] ids = await CreateWallsAsync(client, fx, WallCount, 300.0);
            cleanup.AddRange(ids);

            CallToolResult deleted = await DeleteAsync(client, ids);

            deleted.IsError.Should().NotBe(true, Text(deleted));
            _ = cleanup.RemoveAll(ids.Contains);
            using JsonDocument document = JsonDocument.Parse(Text(deleted));
            document.RootElement.GetProperty("data").GetProperty("deleted").GetArrayLength().Should().BeGreaterThanOrEqualTo(WallCount);
        }
        finally
        {
            await CleanupAsync(client, dev, cleanup);
        }
    }

    [Fact]
    public async Task The_same_walls_asked_from_another_session_need_a_confirmation_as_in_0_3()
    {
        await using McpClient creator = await StartServerAsync();
        await using McpClient other = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        Fixture fx = await ResolveFixtureAsync(creator, dev);
        var cleanup = new List<long>();

        try
        {
            long[] ids = await CreateWallsAsync(creator, fx, WallCount, 310.0);
            cleanup.AddRange(ids);

            CallToolResult refused = await DeleteAsync(other, ids);

            refused.IsError.Should().BeTrue();
            JsonElement error = ErrorOf(refused);
            error.GetProperty("code").GetString().Should().Be("confirmation_required");
            error.GetProperty("details").GetProperty("deleteCount").GetString().Should().Be(WallCount.ToString(System.Globalization.CultureInfo.InvariantCulture));
            error.GetProperty("details").TryGetProperty("ownDeleteCount", out _).Should().BeFalse("the second session owns nothing");

            // The session that created them still owns them.
            CallToolResult own = await DeleteAsync(creator, ids);
            own.IsError.Should().NotBe(true, Text(own));
            _ = cleanup.RemoveAll(ids.Contains);
        }
        finally
        {
            await CleanupAsync(creator, dev, cleanup);
        }
    }

    [Fact]
    public async Task Walls_of_a_session_that_ended_count_as_the_users()
    {
        await using McpClient other = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        Fixture fx = await ResolveFixtureAsync(other, dev);
        var cleanup = new List<long>();

        try
        {
            long[] ids;
            await using (McpClient creator = await StartServerAsync())
            {
                ids = await CreateWallsAsync(creator, fx, WallCount, 320.0);
                cleanup.AddRange(ids);
            }

            // The server of the first session is gone: what it created is now the user's work as far as the thresholds go.
            CallToolResult refused = await DeleteAsync(other, ids);

            refused.IsError.Should().BeTrue();
            ErrorOf(refused).GetProperty("code").GetString().Should().Be("confirmation_required");
        }
        finally
        {
            await CleanupAsync(other, dev, cleanup);
        }
    }

    [Fact]
    public async Task A_mixed_deletion_counts_only_the_walls_the_session_did_not_create_and_gives_both_numbers()
    {
        await using McpClient creator = await StartServerAsync();
        await using McpClient other = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        Fixture fx = await ResolveFixtureAsync(creator, dev);
        var cleanup = new List<long>();

        try
        {
            long[] foreign = await CreateWallsAsync(creator, fx, WallCount, 330.0);
            cleanup.AddRange(foreign);
            long[] own = await CreateWallsAsync(other, fx, 20, 340.0);
            cleanup.AddRange(own);

            CallToolResult refused = await DeleteAsync(other, [.. foreign, .. own]);

            refused.IsError.Should().BeTrue();
            JsonElement error = ErrorOf(refused);
            error.GetProperty("code").GetString().Should().Be("confirmation_required");
            JsonElement details = error.GetProperty("details");
            details.GetProperty("deleteCount").GetString().Should().Be((WallCount + 20).ToString(System.Globalization.CultureInfo.InvariantCulture));
            details.GetProperty("ownDeleteCount").GetString().Should().Be("20");
            details.GetProperty("ownModifyCount").GetString().Should().Be("0");

            // Only what the session created, on the other hand, goes through.
            CallToolResult ownOnly = await DeleteAsync(other, own);
            ownOnly.IsError.Should().NotBe(true, Text(ownOnly));
            _ = cleanup.RemoveAll(own.Contains);
        }
        finally
        {
            await CleanupAsync(creator, dev, cleanup);
        }
    }

    [Fact]
    public async Task Rebuilding_ones_own_walls_several_times_never_asks_for_a_confirmation()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        Fixture fx = await ResolveFixtureAsync(client, dev);
        var cleanup = new List<long>();

        try
        {
            long[] ids = await CreateWallsAsync(client, fx, WallCount, 350.0);
            cleanup.AddRange(ids);

            // Four rebuilds: 240 deletions in the cumulative window, all of them the session's own.
            for (int round = 0; round < 4; round++)
            {
                CallToolResult deleted = await DeleteAsync(client, ids);
                deleted.IsError.Should().NotBe(true, Text(deleted));
                _ = cleanup.RemoveAll(ids.Contains);

                ids = await CreateWallsAsync(client, fx, WallCount, 350.0);
                cleanup.AddRange(ids);
            }
        }
        finally
        {
            await CleanupAsync(client, dev, cleanup);
        }
    }

    [Fact]
    public async Task A_level_the_session_created_is_deleted_by_delete_elements_with_no_card_and_says_own_elements()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        _ = await ResolveFixtureAsync(client, dev);
        var cleanup = new List<long>();
        ApprovalState previous = await ReadApprovalAsync(dev);

        try
        {
            await ConfigureApprovalAsync(dev, enabled: true);
            (long levelId, JsonElement created) = await CreateLevelAsync(client, 140.0);
            cleanup.Add(levelId);
            created.GetProperty("data").GetProperty("authorization").GetString().Should().Be("direct");

            // Destructive changes go to the card in Revit: this one must not, the level and everything Revit made with it is ours.
            CallToolResult deleted = await DeleteAsync(client, [levelId]);

            deleted.IsError.Should().NotBe(true, Text(deleted));
            _ = cleanup.Remove(levelId);
            using JsonDocument document = JsonDocument.Parse(Text(deleted));
            JsonElement data = document.RootElement.GetProperty("data");
            data.GetProperty("authorization").GetString().Should().Be("own_elements");
            data.GetProperty("summary").GetString().Should().Contain("created by this session");
            data.GetProperty("deleted").GetArrayLength().Should().BeGreaterThan(1, "the floor plan view and the other elements Revit made with the level go with it");
            (await ReadApprovalAsync(dev)).PendingCount.Should().Be(0);
        }
        finally
        {
            await RestoreApprovalAsync(dev, previous);
            await CleanupAsync(client, dev, cleanup);
        }
    }

    [Fact]
    public async Task A_level_the_session_created_is_deleted_by_delete_level_with_no_card_and_says_own_elements()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        _ = await ResolveFixtureAsync(client, dev);
        var cleanup = new List<long>();
        ApprovalState previous = await ReadApprovalAsync(dev);

        try
        {
            await ConfigureApprovalAsync(dev, enabled: true);
            (long levelId, _) = await CreateLevelAsync(client, 141.0);
            cleanup.Add(levelId);

            CallToolResult deleted = await client.CallToolRoutedAsync(
                "delete_level",
                new Dictionary<string, object?>
                {
                    ["id"] = levelId,
                    ["idempotencyKey"] = "own-elements-delete-level-" + Guid.NewGuid().ToString("N"),
                },
                cancellationToken: TestContext.Current.CancellationToken);

            deleted.IsError.Should().NotBe(true, Text(deleted));
            _ = cleanup.Remove(levelId);
            using JsonDocument document = JsonDocument.Parse(Text(deleted));
            document.RootElement.GetProperty("data").GetProperty("authorization").GetString().Should().Be("own_elements");
            (await ReadApprovalAsync(dev)).PendingCount.Should().Be(0);
        }
        finally
        {
            await RestoreApprovalAsync(dev, previous);
            await CleanupAsync(client, dev, cleanup);
        }
    }

    [Fact]
    public async Task A_level_of_the_model_is_not_own_work_so_its_dry_run_says_nothing_about_the_session_and_it_asks_for_the_card()
    {
        await using McpClient creator = await StartServerAsync();
        await using McpClient other = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        Fixture fx = await ResolveFixtureAsync(creator, dev);
        var cleanup = new List<long>();
        ApprovalState previous = await ReadApprovalAsync(dev);

        try
        {
            // A level of the Building model: a dry run is enough, nothing is deleted and nothing is asked.
            CallToolResult preview = await creator.CallToolRoutedAsync(
                "delete_level",
                new Dictionary<string, object?> { ["id"] = fx.LevelId, ["dryRun"] = true },
                cancellationToken: TestContext.Current.CancellationToken);
            preview.IsError.Should().NotBe(true, Text(preview));
            using (JsonDocument document = JsonDocument.Parse(Text(preview)))
            {
                JsonElement data = document.RootElement.GetProperty("data");
                data.GetProperty("dryRun").GetBoolean().Should().BeTrue();
                data.GetProperty("summary").GetString().Should().NotContain("created by this session");
                data.TryGetProperty("authorization", out _).Should().BeFalse("a dry run applies nothing, so nothing was authorized");
            }

            // The card: a level another session created is not this session's work. Refused, so nothing changes.
            await ConfigureApprovalAsync(dev, enabled: true);
            (long levelId, _) = await CreateLevelAsync(creator, 142.0);
            cleanup.Add(levelId);

            Task<CallToolResult> asked = DeleteAsync(other, [levelId]);
            JsonElement status = await WaitForPendingApprovalAsync(dev);
            status.GetProperty("activeTool").GetString().Should().Be("delete_elements");
            await DecideAsync(dev, "refuse");

            CallToolResult refused = await asked.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            refused.IsError.Should().BeTrue();
            ErrorOf(refused).GetProperty("code").GetString().Should().Be("confirmation_declined");
        }
        finally
        {
            await RestoreApprovalAsync(dev, previous);
            await CleanupAsync(creator, dev, cleanup);
        }
    }

    [Fact]
    public async Task One_wall_the_session_did_not_create_is_deleted_only_after_the_users_click()
    {
        await using McpClient creator = await StartServerAsync();
        await using McpClient other = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        Fixture fx = await ResolveFixtureAsync(creator, dev);
        var cleanup = new List<long>();
        ApprovalState previous = await ReadApprovalAsync(dev);

        try
        {
            // The settings of a new install.
            await ConfigureApprovalAsync(dev, enabled: true);
            long[] walls = await CreateWallsAsync(creator, fx, 2, 370.0);
            cleanup.AddRange(walls);
            long[] one = [walls[0]];

            // Refused: the wall stays, even though the AI sent confirm: true.
            Task<CallToolResult> asked = DeleteAsync(other, one, confirm: true);
            JsonElement status = await WaitForPendingApprovalAsync(dev);
            status.GetProperty("activeTool").GetString().Should().Be("delete_elements");
            status.GetProperty("deleteCount").GetInt32().Should().Be(1);
            await DecideAsync(dev, "refuse");
            CallToolResult refused = await asked.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            refused.IsError.Should().BeTrue();
            ErrorOf(refused).GetProperty("code").GetString().Should().Be("confirmation_declined");
            _ = await CallSuccessAsync(other, "get_element", new Dictionary<string, object?> { ["ids"] = one });

            // Approved: the wall is deleted, and the response says who allowed it.
            asked = DeleteAsync(other, one);
            _ = await WaitForPendingApprovalAsync(dev);
            await DecideAsync(dev, "approve");
            CallToolResult approved = await asked.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            approved.IsError.Should().NotBe(true, Text(approved));
            _ = cleanup.Remove(walls[0]);
            using (JsonDocument document = JsonDocument.Parse(Text(approved)))
            {
                document.RootElement.GetProperty("data").GetProperty("authorization").GetString().Should().Be("approved_in_revit");
            }

            // The session that created the other wall deletes it freely.
            CallToolResult own = await DeleteAsync(creator, [walls[1]]);
            own.IsError.Should().NotBe(true, Text(own));
            _ = cleanup.Remove(walls[1]);
            (await ReadApprovalAsync(dev)).PendingCount.Should().Be(0);
        }
        finally
        {
            await RestoreApprovalAsync(dev, previous);
            await CleanupAsync(creator, dev, cleanup);
        }
    }

    [Fact]
    public async Task A_level_with_a_wall_the_session_did_not_create_on_it_still_asks_for_the_card()
    {
        await using McpClient creator = await StartServerAsync();
        await using McpClient other = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        Fixture fx = await ResolveFixtureAsync(creator, dev);
        var cleanup = new List<long>();
        var otherCleanup = new List<long>();
        ApprovalState previous = await ReadApprovalAsync(dev);

        try
        {
            (long levelId, _) = await CreateLevelAsync(creator, 143.0);
            cleanup.Add(levelId);

            // Another session builds a wall on the level: one of the elements the deletion removes is not the creator's.
            JsonElement wall = await CallSuccessAsync(other, "create_wall", new Dictionary<string, object?>
            {
                ["points"] = new[] { new[] { 0.0, 360.0 }, new[] { 3.0, 360.0 } },
                ["typeId"] = fx.WallTypeId,
                ["baseLevelId"] = levelId,
                ["height"] = 3.2,
                ["idempotencyKey"] = "own-elements-wall-" + Guid.NewGuid().ToString("N"),
            });
            otherCleanup.AddRange(wall.GetProperty("data").GetProperty("data").GetProperty("walls").EnumerateArray()
                .Select(w => w.GetProperty("element").GetProperty("id").GetInt64()));

            await ConfigureApprovalAsync(dev, enabled: true);
            Task<CallToolResult> asked = DeleteAsync(creator, [levelId]);
            JsonElement status = await WaitForPendingApprovalAsync(dev);
            status.GetProperty("activeTool").GetString().Should().Be("delete_elements");
            status.GetProperty("deleteCount").GetInt32().Should().BeGreaterThan(1);
            await DecideAsync(dev, "refuse");

            CallToolResult refused = await asked.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            refused.IsError.Should().BeTrue();
            ErrorOf(refused).GetProperty("code").GetString().Should().Be("confirmation_declined");
        }
        finally
        {
            // Everything created here is deleted again: the wall by its own session, then the level, all of it own work.
            await RestoreApprovalAsync(dev, previous);
            await CleanupAsync(other, dev, otherCleanup);
            await CleanupAsync(creator, dev, cleanup);
        }
    }

    [Fact]
    public async Task A_write_after_the_active_document_changed_is_refused_with_one_journal_entry_and_no_probe()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        _ = await ResolveFixtureAsync(client, dev);
        string levelName = "BIMproxy Own Elements " + Guid.NewGuid().ToString("N");

        // The first read of the session sets the baseline: the project is the active document.
        JsonElement baseline = await CallSuccessAsync(client, "list_documents", new Dictionary<string, object?>());
        string projectId = baseline.GetProperty("document").GetProperty("documentId").GetString()!;
        string? familyPath = null;
        string? projectPath = null;
        try
        {
            JsonElement opened = await dev.Connection.SendRequestAsync(
                FamilyDocumentMethod,
                Json("{\"action\":\"open\"}"),
                TestContext.Current.CancellationToken);
            familyPath = opened.GetProperty("familyPath").GetString()!;
            projectPath = opened.GetProperty("projectPath").GetString()!;
            string familyId = opened.GetProperty("familyDocumentId").GetString()!;

            (int levelWritesBefore, int listDocumentsBefore) = await JournalCountsAsync(dev);

            CallToolResult refused = await client.CallToolRoutedAsync(
                "create_level",
                new Dictionary<string, object?>
                {
                    ["name"] = levelName,
                    ["elevation"] = 91.0,
                    ["idempotencyKey"] = "own-elements-" + Guid.NewGuid().ToString("N"),
                },
                cancellationToken: TestContext.Current.CancellationToken);

            refused.IsError.Should().BeTrue();
            JsonElement error = ErrorOf(refused);
            error.GetProperty("code").GetString().Should().Be("invalid_arguments");

            // The check runs before the call resolves a document, so the details are masked; the hint names the active one.
            error.GetProperty("hint").GetString().Should().Contain(familyId);
            error.GetProperty("details").TryGetProperty("previousDocumentId", out _).Should().BeTrue();
            projectId.Should().NotBe(familyId);

            (int levelWritesAfter, int listDocumentsAfter) = await JournalCountsAsync(dev);
            (levelWritesAfter - levelWritesBefore).Should().Be(1, "one journal entry per write, refused or not");
            (listDocumentsAfter - listDocumentsBefore).Should().Be(0, "the server no longer probes the active document");

            // Nothing was changed in the project.
            JsonElement levels = await CallSuccessAsync(client, "list_levels", new Dictionary<string, object?> { ["documentId"] = projectId });
            levels.GetProperty("data").GetProperty("items").EnumerateArray()
                .Select(l => l.GetProperty("name").GetString())
                .Should().NotContain(levelName);
        }
        finally
        {
            if (familyPath is not null && projectPath is not null)
            {
                string closeJson = JsonSerializer.Serialize(new Dictionary<string, string>
                {
                    ["action"] = "close",
                    ["projectPath"] = projectPath,
                    ["familyPath"] = familyPath,
                });
                _ = await dev.Connection.SendRequestAsync(
                    FamilyDocumentMethod,
                    Json(closeJson),
                    TestContext.Current.CancellationToken);
            }

            _ = await dev.Connection.SendRequestAsync(ResetWriteWindowMethod, Json("{}"), TestContext.Current.CancellationToken);
        }
    }

    private static async Task<long[]> CreateWallsAsync(McpClient client, Fixture fx, int count, double y)
    {
        // One polyline of count + 1 points gives count walls, far from the fixture walls.
        double[][] points = [.. Enumerable.Range(0, count + 1).Select(i => new[] { i * 1.0, y })];
        JsonElement created = await CallSuccessAsync(client, "create_wall", new Dictionary<string, object?>
        {
            ["points"] = points,
            ["typeId"] = fx.WallTypeId,
            ["baseLevelId"] = fx.LevelId,
            ["height"] = 3.2,
            ["idempotencyKey"] = "own-elements-wall-" + Guid.NewGuid().ToString("N"),
        });
        long[] ids = [.. created.GetProperty("data").GetProperty("data").GetProperty("walls").EnumerateArray()
            .Select(w => w.GetProperty("element").GetProperty("id").GetInt64())];
        ids.Should().HaveCount(count);
        return ids;
    }

    private static async Task<CallToolResult> DeleteAsync(McpClient client, long[] ids, bool confirm = false) =>
        await client.CallToolRoutedAsync(
            "delete_elements",
            new Dictionary<string, object?>
            {
                ["ids"] = ids,
                ["confirm"] = confirm,
                ["idempotencyKey"] = "own-elements-delete-" + Guid.NewGuid().ToString("N"),
            },
            cancellationToken: TestContext.Current.CancellationToken);

    private static async Task<(long LevelId, JsonElement Response)> CreateLevelAsync(McpClient client, double elevation)
    {
        JsonElement created = await CallSuccessAsync(client, "create_level", new Dictionary<string, object?>
        {
            ["name"] = "OWN-FREE-" + Guid.NewGuid().ToString("N")[..6],
            ["elevation"] = elevation,
            ["idempotencyKey"] = "own-elements-level-" + Guid.NewGuid().ToString("N"),
        });
        long id = created.GetProperty("data").GetProperty("data").GetProperty("level").GetProperty("element").GetProperty("id").GetInt64();
        return (id, created);
    }

    private static async Task<ApprovalState> ReadApprovalAsync(ClientSession dev)
    {
        JsonElement status = await dev.Connection.SendRequestAsync(ApprovalModeMethod, Json("{\"action\":\"status\"}"), TestContext.Current.CancellationToken);
        return new ApprovalState(
            status.GetProperty("enabled").GetBoolean(),
            status.GetProperty("write").GetBoolean(),
            status.GetProperty("destructive").GetBoolean(),
            status.GetProperty("script").GetBoolean(),
            status.GetProperty("pendingCount").GetInt32());
    }

    /// <summary>Approval in Revit on for destructive changes and scripts, off for ordinary writes: what a new install has.</summary>
    private static async Task ConfigureApprovalAsync(ClientSession dev, bool enabled) =>
        _ = await dev.Connection.SendRequestAsync(
            ApprovalModeMethod,
            Json("{\"action\":\"configure\",\"enabled\":" + (enabled ? "true" : "false") + ",\"write\":false,\"destructive\":true,\"script\":true}"),
            TestContext.Current.CancellationToken);

    private static async Task RestoreApprovalAsync(ClientSession dev, ApprovalState previous) =>
        _ = await dev.Connection.SendRequestAsync(
            ApprovalModeMethod,
            Json(
                "{\"action\":\"configure\",\"enabled\":" + Flag(previous.Enabled) + ",\"write\":" + Flag(previous.Write)
                + ",\"destructive\":" + Flag(previous.Destructive) + ",\"script\":" + Flag(previous.Script) + "}"),
            TestContext.Current.CancellationToken);

    private static string Flag(bool value) => value ? "true" : "false";

    private static async Task DecideAsync(ClientSession dev, string action)
    {
        JsonElement decided = await dev.Connection.SendRequestAsync(ApprovalModeMethod, Json("{\"action\":\"" + action + "\"}"), TestContext.Current.CancellationToken);
        decided.GetProperty("acted").GetBoolean().Should().BeTrue();
    }

    private static async Task<JsonElement> WaitForPendingApprovalAsync(ClientSession dev)
    {
        for (int attempt = 0; attempt < 100; attempt++)
        {
            ApprovalState state = await ReadApprovalAsync(dev);
            if (state.PendingCount > 0)
            {
                return await dev.Connection.SendRequestAsync(ApprovalModeMethod, Json("{\"action\":\"status\"}"), TestContext.Current.CancellationToken);
            }

            await Task.Delay(200, TestContext.Current.CancellationToken);
        }

        throw new TimeoutException("No approval card appeared.");
    }

    private static async Task<(int LevelWrites, int ListDocuments)> JournalCountsAsync(ClientSession dev)
    {
        JsonElement journal = await dev.Connection.SendRequestAsync(
            JournalMethod,
            Json("{\"action\":\"recentJournal\"}"),
            TestContext.Current.CancellationToken);
        JsonElement[] entries = [.. journal.GetProperty("recentJournal").EnumerateArray()];
        return (
            entries.Count(e => e.GetProperty("tool").GetString() == "create_level"),
            entries.Count(e => e.GetProperty("tool").GetString() == "list_documents"));
    }

    private static async Task<Fixture> ResolveFixtureAsync(McpClient client, ClientSession dev)
    {
        // The cumulative window is in memory: start every test with an empty one.
        _ = await dev.Connection.SendRequestAsync(ResetWriteWindowMethod, Json("{}"), TestContext.Current.CancellationToken);
        JsonElement levels = await CallSuccessAsync(client, "list_levels", new Dictionary<string, object?>());
        JsonElement[] items = [.. levels.GetProperty("data").GetProperty("items").EnumerateArray()];
        Assert.SkipWhen(items.Length == 0, "Requires BIMproxy-Test-Building.rvt (at least one level).");
        long levelId = items[0].GetProperty("element").GetProperty("id").GetInt64();

        JsonElement result = await dev.Connection.SendRequestAsync(ListTestWallsMethod, Json("{}"), TestContext.Current.CancellationToken);
        JsonElement[] walls = [.. result.GetProperty("walls").EnumerateArray()];
        Assert.SkipWhen(walls.Length == 0, "Requires BIMproxy-Test-Building.rvt (fixture walls).");
        long wallId = walls[0].GetProperty("id").GetInt64();
        JsonElement meta = await CallSuccessAsync(client, "get_element", new Dictionary<string, object?> { ["ids"] = new[] { wallId } });
        long wallTypeId = meta.GetProperty("data").GetProperty("elements")[0].GetProperty("typeId").GetInt64();
        return new Fixture(levelId, wallTypeId);
    }

    private static async Task CleanupAsync(McpClient client, ClientSession dev, List<long> ids)
    {
        if (ids.Count > 0)
        {
            _ = await client.CallToolRoutedAsync(
                "delete_elements",
                new Dictionary<string, object?>
                {
                    ["ids"] = ids.Distinct().ToArray(),
                    ["confirm"] = true,
                    ["idempotencyKey"] = "own-elements-cleanup-" + Guid.NewGuid().ToString("N"),
                },
                cancellationToken: TestContext.Current.CancellationToken);
        }

        _ = await dev.Connection.SendRequestAsync(ResetWriteWindowMethod, Json("{}"), TestContext.Current.CancellationToken);
        _ = await dev.Connection.SendRequestAsync(MutateLevelMethod, Json("{\"action\":\"save\"}"), TestContext.Current.CancellationToken);
    }

    private static JsonElement ErrorOf(CallToolResult result)
    {
        using JsonDocument document = JsonDocument.Parse(Text(result));
        return document.RootElement.GetProperty("error").Clone();
    }

    private static async Task<JsonElement> CallSuccessAsync(McpClient client, string tool, Dictionary<string, object?> arguments)
    {
        CallToolResult result = await client.CallToolRoutedAsync(tool, arguments, cancellationToken: TestContext.Current.CancellationToken);
        string text = Text(result);
        result.IsError.Should().NotBe(true, text);
        using JsonDocument document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    private sealed record Fixture(long LevelId, long WallTypeId);

    private sealed record ApprovalState(bool Enabled, bool Write, bool Destructive, bool Script, int PendingCount);
}
