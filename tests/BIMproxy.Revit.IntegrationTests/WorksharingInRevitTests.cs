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
/// Revit 2027 integration tests of worksharing ownership: a write on an element borrowed by another user is refused with
/// <c>element_owned_by_other</c> and nothing is changed. They run on the local copy of "user B" built by
/// <c>scripts/generate-workshared-model.ps1</c> (two walls borrowed by user A, synchronized without relinquishing); the path of the
/// fixture file is in the environment variable <c>BIMPROXY_WORKSHARING_FIXTURE</c>. Without it the workshared tests are skipped.
/// </summary>
public sealed class WorksharingInRevitTests
{
    private const int MaxMessageBytes = 16 * 1024 * 1024;
    private const string WorksharingMethod = IpcProtocol.DevMethodPrefix + "worksharing";
    private const string Comment = "ALL_MODEL_INSTANCE_COMMENTS";

    [Fact]
    public async Task A_write_on_an_element_borrowed_by_another_user_is_refused_cleanly()
    {
        Fixture fixture = Fixture.Load();
        Assert.SkipWhen(fixture.SingleUser, "Single-user fixture: the refusal by another user is covered by the unit tests only (Revit takes the user name from the Autodesk account).");
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        await ActivateAsync(dev, fixture.LocalB);
        long owned = fixture.OwnedWallIds[0];
        long other = fixture.OwnedWallIds[1];
        long free = fixture.FreeWallId;

        string before = await CommentOfAsync(client, owned);

        // 1. The refusal: code, reason, the wall id; the owner is an alias at the default (Protected) level.
        CallToolResult refused = await RawWriteAsync(client, "set_parameters", SetComment(owned, "should not be written"));
        refused.IsError.Should().BeTrue();
        string text = Text(refused);
        using (JsonDocument doc = JsonDocument.Parse(text))
        {
            JsonElement error = doc.RootElement.GetProperty("error");
            error.GetProperty("code").GetString().Should().Be("element_owned_by_other");
            JsonElement details = error.GetProperty("details");
            details.GetProperty("reason").GetString().Should().Be("owned_by_other");
            details.GetProperty("elementIds").GetString().Should().Contain(owned.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        text.Should().NotContain(fixture.OwnerUserName, "the owner is a Person alias at the Protected level");
        (await CommentOfAsync(client, owned)).Should().Be(before, "nothing was modified (a failed call saves no undo record)");

        // 2. A dry run on the same wall: the same refusal.
        CallToolResult dry = await RawWriteAsync(client, "set_parameters", SetComment(owned, "dry", dryRun: true));
        dry.IsError.Should().BeTrue();
        Text(dry).Should().Contain("element_owned_by_other");

        // 3. A batch of two writes, the second on a borrowed wall: the whole batch is rolled back.
        CallToolResult batch = await RawWriteAsync(
            client,
            "execute_batch",
            new()
            {
                ["operations"] = new object[]
                {
                    new Dictionary<string, object?> { ["tool"] = "set_parameters", ["arguments"] = SetComment(free, "batch first", withKey: false) },
                    new Dictionary<string, object?> { ["tool"] = "set_parameters", ["arguments"] = SetComment(other, "batch second", withKey: false) },
                },
                ["confirm"] = true,
            });
        batch.IsError.Should().BeTrue();
        Text(batch).Should().Contain("element_owned_by_other");
        (await CommentOfAsync(client, free)).Should().NotBe("batch first", "the first step was rolled back with the second");
        (await CommentOfAsync(client, other)).Should().NotBe("batch second");

        // 4. The same write on a wall nobody owns succeeds.
        string stamp = "P33-" + Guid.NewGuid().ToString("N")[..6];
        CallToolResult ok = await RawWriteAsync(client, "set_parameters", SetComment(free, stamp));
        ok.IsError.Should().NotBe(true, Text(ok));
        (await CommentOfAsync(client, free)).Should().Be(stamp);
    }

    [Fact]
    public async Task With_one_user_writes_on_unowned_and_self_borrowed_elements_succeed()
    {
        Fixture fixture = Fixture.LoadSingleUser();
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        await ActivateAsync(dev, fixture.LocalB);
        try
        {
            // (b) setup: the current user borrows two walls (the fixture relinquished everything so that closing it raises no dialog).
            long[] got = await DevIdsAsync(dev, "checkout", fixture.OwnedWallIds);
            got.Should().BeEquivalentTo(fixture.OwnedWallIds, "the current user borrows the two walls");

            // (a) an element nobody owns: the write succeeds (and Revit borrows it for the current user).
            string freeStamp = "P33-a-" + Guid.NewGuid().ToString("N")[..6];
            CallToolResult free = await RawWriteAsync(client, "set_parameters", SetComment(fixture.FreeWallId, freeStamp));
            free.IsError.Should().NotBe(true, Text(free));
            (await CommentOfAsync(client, fixture.FreeWallId)).Should().Contain(freeStamp);

            // (b) elements already borrowed by the current user: the write succeeds, no false refusal.
            foreach (long id in fixture.OwnedWallIds)
            {
                string stamp = "P33-b-" + Guid.NewGuid().ToString("N")[..6];
                CallToolResult mine = await RawWriteAsync(client, "set_parameters", SetComment(id, stamp));
                mine.IsError.Should().NotBe(true, Text(mine));
                (await CommentOfAsync(client, id)).Should().Contain(stamp);
            }
        }
        finally
        {
            _ = await dev.Connection.SendRequestAsync(WorksharingMethod, Json("{\"action\":\"release\"}"), Ct);
        }
    }

    [Fact]
    public async Task A_dry_run_and_a_refused_write_leave_no_element_newly_borrowed()
    {
        Fixture fixture = Fixture.LoadSingleUser();
        fixture.TimingIds.Length.Should().BeGreaterThanOrEqualTo(2, "the fixture lists free walls (timingIds)");
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        await ActivateAsync(dev, fixture.LocalB);
        _ = await dev.Connection.SendRequestAsync(WorksharingMethod, Json("{\"action\":\"release\"}"), Ct);
        long dryId = fixture.TimingIds[0];
        long failId = fixture.TimingIds[1];
        (await BorrowedAmongAsync(dev, [dryId, failId])).Should().BeEmpty("the two walls start free");

        // A dry run on a free wall.
        CallToolResult dry = await RawWriteAsync(client, "set_parameters", SetComment(dryId, "P33-dry", dryRun: true));
        dry.IsError.Should().NotBe(true, Text(dry));
        long[] borrowedByDryRun = await BorrowedAmongAsync(dev, [dryId]);

        // A write that fails after the check: an unknown parameter on the same call is refused before any change.
        CallToolResult refused = await RawWriteAsync(
            client,
            "set_parameters",
            new()
            {
                ["changes"] = new object[] { new Dictionary<string, object?> { ["id"] = failId, ["parameter"] = "NO_SUCH_PARAMETER_P33", ["value"] = "x" } },
                ["confirm"] = true,
                ["idempotencyKey"] = Key(),
            });
        refused.IsError.Should().BeTrue();

        (await BorrowedAmongAsync(dev, [failId])).Should().BeEmpty("a refused write must not borrow an element");

        // Observation, not an assertion: Revit borrows an element when a transaction modifies it, and rolling the dry run back does not
        // give it up. It is what Revit does without BIMproxy's check too (the check only reads statuses), and BIMproxy never relinquishes.
        // Same dry run on a second free wall with the pre-check turned off (Debug switch): is the borrow older than the check?
        _ = await dev.Connection.SendRequestAsync(WorksharingMethod, Json("{\"action\":\"checkOff\"}"), Ct);
        long[] borrowedWithoutCheck;
        try
        {
            long noCheckId = fixture.TimingIds[2];
            CallToolResult dryOff = await RawWriteAsync(client, "set_parameters", SetComment(noCheckId, "P33-dry-off", dryRun: true));
            dryOff.IsError.Should().NotBe(true, Text(dryOff));
            borrowedWithoutCheck = await BorrowedAmongAsync(dev, [noCheckId]);
        }
        finally
        {
            _ = await dev.Connection.SendRequestAsync(WorksharingMethod, Json("{\"action\":\"checkOn\"}"), Ct);
        }

        string observation = "{\"dryRunBorrowedTheElement\":" + (borrowedByDryRun.Length > 0 ? "true" : "false") + ",\"dryRunWithoutTheCheckBorrowedTheElement\":" + (borrowedWithoutCheck.Length > 0 ? "true" : "false") + "}";
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(fixture.LocalB)!, "dryrun-observation.json"), observation);
        TestContext.Current.SendDiagnosticMessage(observation);
        _ = await dev.Connection.SendRequestAsync(WorksharingMethod, Json("{\"action\":\"release\"}"), Ct);
    }

    [Fact]
    public async Task Timing_of_a_write_of_up_to_200_elements_with_and_without_worksharing()
    {
        Fixture fixture = Fixture.LoadSingleUser();
        long[] ids = [.. fixture.TimingIds.Skip(2)];
        ids.Length.Should().BeGreaterThan(0, "the fixture lists free walls (timingIds); use -BaseModel BIMproxy-Test-Large.rvt for 200");
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();

        await ActivateAsync(dev, fixture.LocalB);
        System.Diagnostics.Stopwatch workshared = System.Diagnostics.Stopwatch.StartNew();
        CallToolResult a = await RawWriteAsync(client, "set_parameters", SetCommentMany(ids, "P33-t-" + Guid.NewGuid().ToString("N")[..6]));
        workshared.Stop();
        a.IsError.Should().NotBe(true, Text(a));

        // Same write again: the elements are now borrowed by the current user, so Revit makes no checkout round trip and the time
        // left is the check plus the write.
        System.Diagnostics.Stopwatch again = System.Diagnostics.Stopwatch.StartNew();
        CallToolResult a2 = await RawWriteAsync(client, "set_parameters", SetCommentMany(ids, "P33-t2-" + Guid.NewGuid().ToString("N")[..6]));
        again.Stop();
        a2.IsError.Should().NotBe(true, Text(a2));
        JsonElement afterInfo = await dev.Connection.SendRequestAsync(WorksharingMethod, Json("{\"action\":\"info\"}"), Ct);
        long statusReads = afterInfo.GetProperty("statusReads").GetInt64();
        _ = await dev.Connection.SendRequestAsync(WorksharingMethod, Json("{\"action\":\"release\"}"), Ct);

        await ActivateAsync(dev, fixture.PlainPath);
        _ = await CallAsync(client, "list_documents", new());
        System.Diagnostics.Stopwatch plain = System.Diagnostics.Stopwatch.StartNew();
        CallToolResult b = await RawWriteAsync(client, "set_parameters", SetCommentMany(ids, "P33-t-" + Guid.NewGuid().ToString("N")[..6]));
        plain.Stop();
        b.IsError.Should().NotBe(true, Text(b));
        _ = await dev.Connection.SendRequestAsync(WorksharingMethod, Json("{\"action\":\"save\"}"), Ct);

        // Recorded for the report; the only assertion is that the check does not make a write dramatically slower.
        string line = $"{{\"elements\":{ids.Length},\"workshared_first_ms\":{workshared.ElapsedMilliseconds},\"workshared_again_ms\":{again.ElapsedMilliseconds},\"status_reads\":{statusReads},\"plain_ms\":{plain.ElapsedMilliseconds}}}";
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(fixture.LocalB)!, "timing.json"), line);
        TestContext.Current.SendDiagnosticMessage(line);
        again.ElapsedMilliseconds.Should().BeLessThan((plain.ElapsedMilliseconds * 3) + 5000, "the check reads cached statuses only: " + line);
    }

    [Fact]
    public async Task A_document_that_is_not_workshared_makes_no_worksharing_call()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        JsonElement info = await dev.Connection.SendRequestAsync(WorksharingMethod, Json("{\"action\":\"info\"}"), Ct);
        Assert.SkipWhen(info.GetProperty("isWorkshared").GetBoolean(), "The active document is workshared: run this test on the plain Building model.");
        long reads = info.GetProperty("statusReads").GetInt64();

        long[] walls = await WallIdsAsync(client);
        walls.Should().NotBeEmpty();
        CallToolResult ok = await RawWriteAsync(client, "set_parameters", SetComment(walls[0], "P33-plain-" + Guid.NewGuid().ToString("N")[..6]));
        ok.IsError.Should().NotBe(true, Text(ok));
        try
        {
            JsonElement after = await dev.Connection.SendRequestAsync(WorksharingMethod, Json("{\"action\":\"info\"}"), Ct);
            after.GetProperty("statusReads").GetInt64().Should().Be(reads, "the check does nothing in a document that is not workshared");
        }
        finally
        {
            // This test runs on the shared default model, where the first wall listed is W-01, whose comment
            // ElementParametersSelectionInRevitTests reads: the write is undone whatever happens.
            using JsonDocument written = JsonDocument.Parse(Text(ok));
            string undoCallId = written.RootElement.GetProperty("data").GetProperty("undo").GetProperty("callId").GetString()!;
            _ = await CallAsync(client, "undo_action", new() { ["callId"] = undoCallId, ["confirm"] = true, ["idempotencyKey"] = Key() });
        }
    }

    private static Dictionary<string, object?> SetCommentMany(IEnumerable<long> ids, string value) =>
        new()
        {
            ["changes"] = ids.Select(id => (object)new Dictionary<string, object?> { ["id"] = id, ["parameter"] = Comment, ["value"] = value }).ToArray(),
            ["confirm"] = true,
            ["idempotencyKey"] = Key(),
        };

    private static async Task<long[]> DevIdsAsync(ClientSession dev, string action, long[] ids)
    {
        JsonElement result = await dev.Connection.SendRequestAsync(
            WorksharingMethod,
            Json("{\"action\":\"" + action + "\",\"ids\":[" + string.Join(",", ids) + "]}"),
            Ct);
        return [.. result.GetProperty("ids").EnumerateArray().Select(e => e.GetInt64())];
    }

    private static async Task<long[]> BorrowedAmongAsync(ClientSession dev, long[] ids)
    {
        JsonElement result = await dev.Connection.SendRequestAsync(
            WorksharingMethod,
            Json("{\"action\":\"borrowed\",\"ids\":[" + string.Join(",", ids) + "]}"),
            Ct);
        return [.. result.GetProperty("ids").EnumerateArray().Select(e => e.GetInt64())];
    }

    private static Dictionary<string, object?> SetComment(long id, string value, bool dryRun = false, bool withKey = true)
    {
        var arguments = new Dictionary<string, object?>
        {
            ["changes"] = new object[] { new Dictionary<string, object?> { ["id"] = id, ["parameter"] = Comment, ["value"] = value } },
            ["confirm"] = true,
        };
        if (dryRun)
        {
            arguments["dryRun"] = true;
        }

        if (withKey)
        {
            arguments["idempotencyKey"] = Key();
        }

        return arguments;
    }

    private static string Key() => "p33-" + Guid.NewGuid().ToString("N");

    private static System.Threading.CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Text(CallToolResult result) => result.Content.OfType<TextContentBlock>().Single().Text;

    // set_parameters and execute_batch are always available: they are called directly, not through run_write_tool.
    private static async Task<CallToolResult> RawWriteAsync(McpClient client, string tool, Dictionary<string, object?> arguments) =>
        await client.CallToolRoutedAsync(tool, arguments, cancellationToken: Ct);

    private static async Task<JsonElement> CallAsync(McpClient client, string tool, Dictionary<string, object?> arguments)
    {
        CallToolResult result = await client.CallToolRoutedAsync(tool, arguments, cancellationToken: Ct);
        result.IsError.Should().NotBe(true, tool + ": " + Text(result));
        using JsonDocument document = JsonDocument.Parse(Text(result));
        return document.RootElement.Clone();
    }

    private static async Task<long[]> WallIdsAsync(McpClient client)
    {
        JsonElement result = await CallAsync(client, "query_elements", new() { ["categories"] = new[] { "OST_Walls" }, ["fields"] = Array.Empty<string>(), ["limit"] = 5 });
        return result.GetProperty("data").GetProperty("items").EnumerateArray().Select(i => i.GetProperty("element").GetProperty("id").GetInt64()).ToArray();
    }

    private static async Task<string> CommentOfAsync(McpClient client, long id)
    {
        JsonElement result = await CallAsync(client, "get_parameters", new() { ["id"] = id, ["parameters"] = new[] { Comment } });
        return result.GetRawText();
    }

    private static async Task ActivateAsync(ClientSession dev, string target)
    {
        JsonElement info = await dev.Connection.SendRequestAsync(WorksharingMethod, Json("{\"action\":\"info\"}"), Ct);
        string? path = info.TryGetProperty("path", out JsonElement p) ? p.GetString() : null;
        if (!string.Equals(path, target, StringComparison.OrdinalIgnoreCase))
        {
            _ = await dev.Connection.SendRequestAsync(WorksharingMethod, Json("{\"action\":\"openLocal\",\"path\":" + JsonSerializer.Serialize(target) + "}"), Ct);
        }
    }

    private static JsonElement Json(string text)
    {
        using JsonDocument document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    private static async Task<ClientSession> ConnectDevAsync()
    {
        IReadOnlyList<SessionInfo> sessions = new SessionStore().ListLive();
        sessions.Should().NotBeEmpty("Revit 2027 must be running with the deployed Debug add-in");
        return await PipeClient.ConnectAsync(sessions[0], "BIMproxy.IntegrationTests", "0", MaxMessageBytes, TimeSpan.FromSeconds(10), NullLogger.Instance, Ct);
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
        return McpClient.CreateAsync(transport, cancellationToken: Ct);
    }

    private sealed record Fixture(string LocalB, long[] OwnedWallIds, long FreeWallId, string OwnerUserName, bool SingleUser, long[] TimingIds, string PlainPath)
    {
        public static Fixture LoadSingleUser()
        {
            Fixture fixture = Load();
            Assert.SkipUnless(fixture.SingleUser, "Needs the single-user fixture: scripts/generate-workshared-model.ps1 -SingleUser.");
            return fixture;
        }

        public static Fixture Load()
        {
            string? file = Environment.GetEnvironmentVariable("BIMPROXY_WORKSHARING_FIXTURE");
            Assert.SkipUnless(
                !string.IsNullOrEmpty(file) && File.Exists(file),
                "Requires the workshared fixture: run scripts/generate-workshared-model.ps1 and set BIMPROXY_WORKSHARING_FIXTURE to its fixture.json.");
            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(file!));
            JsonElement root = doc.RootElement;
            return new Fixture(
                root.GetProperty("localB").GetString()!,
                root.GetProperty("ownedWallIds").EnumerateArray().Select(e => e.GetInt64()).ToArray(),
                root.GetProperty("freeWallId").GetInt64(),
                root.GetProperty("ownerUserName").GetString()!,
                root.TryGetProperty("mode", out JsonElement mode) && mode.GetString() == "singleUser",
                root.TryGetProperty("timingIds", out JsonElement timing) ? [.. timing.EnumerateArray().Select(e => e.GetInt64())] : [],
                root.TryGetProperty("plainPath", out JsonElement plain) ? plain.GetString()! : string.Empty);
        }
    }
}
