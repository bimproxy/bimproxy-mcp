// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools.Documents;
using BIMproxy.Core;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Privacy;
using BIMproxy.Server.Revit;
using BIMproxy.Server.Tools;
using BIMproxy.Transport.Discovery;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace BIMproxy.Server.Tests;

/// <summary>Detection and injection of the <c>active_document_changed</c> warning (pure logic, no Revit).</summary>
public sealed class ActiveDocumentWatchTests
{
    private static readonly EgressFilter Egress = new(PrivacyLevel.Protected, new AliasTable());

    [Fact]
    public void First_observation_is_a_baseline_and_leaves_the_response_untouched()
    {
        var watch = new ActiveDocumentWatch();

        watch.Annotate(Envelope("doc-a", isActive: true)).Should().BeNull();
    }

    [Fact]
    public void Same_active_document_adds_no_warning()
    {
        var watch = new ActiveDocumentWatch();
        _ = watch.Annotate(Envelope("doc-a", isActive: true));

        watch.Annotate(Envelope("doc-a", isActive: true)).Should().BeNull();
    }

    [Fact]
    public void A_new_active_document_adds_one_warning_with_its_id_and_changes_nothing_else()
    {
        var watch = new ActiveDocumentWatch();
        _ = watch.Annotate(Envelope("doc-a", isActive: true));
        string second = Envelope("doc-b", isActive: true);

        string? annotated = watch.Annotate(second);

        annotated.Should().NotBeNull();
        using JsonDocument json = JsonDocument.Parse(annotated!);
        JsonElement warnings = json.RootElement.GetProperty("warnings");
        warnings.GetArrayLength().Should().Be(1);
        warnings[0].GetProperty("code").GetString().Should().Be("active_document_changed");
        warnings[0].GetProperty("message").GetString().Should().Contain("'doc-b'");

        // Everything before the warnings and after them is byte for byte the add-in's content.
        int warningsStart = second.IndexOf("\"warnings\":[", StringComparison.Ordinal);
        annotated.Should().StartWith(second[..(warningsStart + "\"warnings\":[".Length)]);
        annotated.Should().EndWith("],\"privacy\":\"protected\"}");
        JsonObject withoutWarning = JsonNode.Parse(annotated!)!.AsObject();
        withoutWarning["warnings"]!.AsArray().Clear();
        JsonNode.DeepEquals(withoutWarning, JsonNode.Parse(second)).Should().BeTrue();
    }

    [Fact]
    public void The_warning_is_reported_once_then_the_new_document_is_the_baseline()
    {
        var watch = new ActiveDocumentWatch();
        _ = watch.Annotate(Envelope("doc-a", isActive: true));

        watch.Annotate(Envelope("doc-b", isActive: true)).Should().NotBeNull();
        watch.Annotate(Envelope("doc-b", isActive: true)).Should().BeNull();
        watch.Annotate(Envelope("doc-a", isActive: true)).Should().NotBeNull("switching back is a change too");
    }

    [Fact]
    public void Existing_warnings_are_kept_before_the_new_one()
    {
        var watch = new ActiveDocumentWatch();
        _ = watch.Annotate(Envelope("doc-a", isActive: true));

        string? annotated = watch.Annotate(Envelope("doc-b", isActive: true, new ToolWarning("not_workshared", "Not workshared.")));

        using JsonDocument json = JsonDocument.Parse(annotated!);
        json.RootElement.GetProperty("warnings").EnumerateArray().Select(w => w.GetProperty("code").GetString())
            .Should().Equal("not_workshared", "active_document_changed");
    }

    [Fact]
    public void Responses_about_a_document_that_is_not_active_neither_warn_nor_reset_the_baseline()
    {
        var watch = new ActiveDocumentWatch();
        _ = watch.Annotate(Envelope("doc-a", isActive: true));

        watch.Annotate(Envelope("doc-b", isActive: false)).Should().BeNull();
        watch.Annotate(Envelope("doc-a", isActive: true)).Should().BeNull();
    }

    [Theory]
    [InlineData("{\"error\":{\"code\":\"no_document\",\"message\":\"m\",\"hint\":\"h\"}}")]
    [InlineData("{\"data\":{},\"document\":null}")]
    [InlineData("{\"document\":{\"documentId\":7,\"isActive\":true}}")]
    [InlineData("{\"document\":{\"documentId\":\"has space\",\"isActive\":true}}")]
    [InlineData("not json at all")]
    [InlineData("[]")]
    public void Payloads_that_do_not_describe_an_active_document_are_ignored(string text)
    {
        var watch = new ActiveDocumentWatch();
        _ = watch.Annotate(Envelope("doc-a", isActive: true));

        watch.Annotate(text).Should().BeNull();
        watch.Annotate(Envelope("doc-a", isActive: true)).Should().BeNull("the baseline is untouched");
    }

    [Fact]
    public void The_refusal_of_the_add_in_gives_the_id_of_the_document_that_is_now_active()
    {
        string text = "{\"error\":{\"code\":\"invalid_arguments\",\"message\":\"m\",\"hint\":\"h\",\"details\":{\"tool\":\"delete_elements\",\"activeDocumentId\":\"doc-b\",\"previousDocumentId\":\"doc-a\"}}}";

        ActiveDocumentWatch.TryReadRefusal(new ToolCallResult([BIMproxy.Contracts.Ipc.ContentBlock.FromText(text)], IsError: true)).Should().Be("doc-b");
        ActiveDocumentWatch.TryReadRefusal(new ToolCallResult([BIMproxy.Contracts.Ipc.ContentBlock.FromText(text)], IsError: false)).Should().BeNull();
        ActiveDocumentWatch.TryReadRefusal(new ToolCallResult([BIMproxy.Contracts.Ipc.ContentBlock.FromText("{\"error\":{\"code\":\"invalid_arguments\"}}")], IsError: true)).Should().BeNull();
        ActiveDocumentWatch.TryReadRefusal(new ToolCallResult([BIMproxy.Contracts.Ipc.ContentBlock.FromText("not json")], IsError: true)).Should().BeNull();
    }

    [Fact]
    public void Sessions_are_independent()
    {
        var first = new ActiveDocumentWatch();
        var second = new ActiveDocumentWatch();
        _ = first.Annotate(Envelope("doc-a", isActive: true));

        second.Annotate(Envelope("doc-b", isActive: true)).Should().BeNull("a session starts with no baseline");
        first.Annotate(Envelope("doc-b", isActive: true)).Should().NotBeNull();
    }

    internal static string Envelope(string documentId, bool isActive, params ToolWarning[] warnings)
    {
        ToolResponse<Page<BIMproxy.Contracts.Tools.Levels.LevelInfo>> response = FakeRevitHost.CannedLevels with
        {
            Document = new DocumentRef(documentId, new ModelText("Fake model", false, DataClass.FilePath), isActive),
            Warnings = warnings,
        };
        return Egress.Success(response, ContractsJsonContext.Default.ToolResponsePageLevelInfo).Content[0].Text!;
    }
}

/// <summary>Listing of the Revit instances from the session store (a fake folder of session files, real processes for liveness).</summary>
public sealed class RevitInstanceListingTests : IDisposable
{
    private readonly string _sessions = FakeRevitHost.NewSessionsDirectory();
    private readonly List<Process> _children = [];

    public void Dispose()
    {
        foreach (Process child in _children)
        {
            if (!child.HasExited)
            {
                child.Kill(entireProcessTree: true);
            }

            child.Dispose();
        }

        if (Directory.Exists(_sessions))
        {
            Directory.Delete(_sessions, recursive: true);
        }
    }

    [Fact]
    public async Task Without_session_files_there_is_no_instance()
    {
        using RevitGateway gateway = CreateGateway();

        (await gateway.ListInstancesAsync(TestContext.Current.CancellationToken)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_single_live_instance_is_listed_and_is_the_one_the_server_will_use()
    {
        await using var host = new FakeRevitHost(_sessions, hostVersion: "2027");
        using RevitGateway gateway = CreateGateway();

        IReadOnlyList<RevitInstanceInfo> instances = await gateway.ListInstancesAsync(TestContext.Current.CancellationToken);

        instances.Should().Equal(new RevitInstanceInfo(Environment.ProcessId, "2027", IsConnected: true));
    }

    [Fact]
    public async Task Dead_sessions_are_not_listed_and_their_files_are_removed()
    {
        Process dead = StartChild();
        int deadPid = dead.Id;
        DateTime deadStart = dead.StartTime.ToUniversalTime();
        dead.Kill();
        dead.WaitForExit();
        Publish("dead", deadPid, deadStart, "2026");
        await using var alive = new FakeRevitHost(_sessions, hostVersion: "2027");
        using RevitGateway gateway = CreateGateway();

        IReadOnlyList<RevitInstanceInfo> instances = await gateway.ListInstancesAsync(TestContext.Current.CancellationToken);

        instances.Select(i => i.RevitVersion).Should().Equal("2027");
        File.Exists(Path.Combine(_sessions, "dead.json")).Should().BeFalse();
    }

    [Fact]
    public async Task A_reused_process_id_with_another_start_time_is_not_listed()
    {
        Publish("stale", Environment.ProcessId, CurrentStartTime().AddHours(-1), "2025");
        using RevitGateway gateway = CreateGateway();

        (await gateway.ListInstancesAsync(TestContext.Current.CancellationToken)).Should().BeEmpty();
    }

    [Fact]
    public async Task Sessions_with_an_incompatible_protocol_or_host_kind_are_not_listed()
    {
        Publish("future", Environment.ProcessId, CurrentStartTime(), "2027", protocolVersion: IpcProtocol.Version + 1);
        Publish("other", Environment.ProcessId, CurrentStartTime(), "2027", hostKind: "other");
        using RevitGateway gateway = CreateGateway();

        (await gateway.ListInstancesAsync(TestContext.Current.CancellationToken)).Should().BeEmpty();
    }

    [Fact]
    public async Task Alive_process_whose_pipe_is_unreachable_or_rejects_handshake_is_excluded()
    {
        // Pipe does not exist at all: process is alive, handshake cannot succeed.
        Publish("unreachable", Environment.ProcessId, CurrentStartTime(), "2027");
        // Pipe exists, but the token in the session file is wrong: handshake is rejected with Unauthorized.
        await using var wrongToken = new FakeRevitHost(_sessions, hostVersion: "2026", publishedTokenOverride: "wrong-token");
        using RevitGateway gateway = CreateGateway();

        (await gateway.ListInstancesAsync(TestContext.Current.CancellationToken)).Should().BeEmpty();
    }

    [Fact]
    public async Task Several_instances_are_listed_by_process_id_and_none_is_connected_without_a_selection()
    {
        Process other = StartChild();
        await using var first = new FakeRevitHost(_sessions, hostVersion: "2027");
        await using var second = new FakeRevitHost(_sessions, processId: other.Id, processStartTimeUtc: other.StartTime.ToUniversalTime(), hostVersion: "2026");
        using RevitGateway gateway = CreateGateway();

        IReadOnlyList<RevitInstanceInfo> instances = await gateway.ListInstancesAsync(TestContext.Current.CancellationToken);

        instances.Select(i => i.Pid).Should().Equal(new[] { Environment.ProcessId, other.Id }.Order());
        instances.Should().OnlyContain(i => !i.IsConnected);
    }

    [Fact]
    public async Task The_listing_never_exposes_more_than_pid_version_and_connection()
    {
        await using var host = new FakeRevitHost(_sessions, hostVersion: "2027");
        using RevitGateway gateway = CreateGateway();

        IReadOnlyList<RevitInstanceInfo> instances = await gateway.ListInstancesAsync(TestContext.Current.CancellationToken);
        string json = JsonSerializer.Serialize(instances.Single(), ContractsJsonContext.Default.RevitInstanceInfo);

        JsonDocument.Parse(json).RootElement.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo("pid", "revitVersion", "isConnected");
    }

    private RevitGateway CreateGateway() =>
        new(new SessionStore(_sessions), BimproxyLimits.Default, EgressFilter.ForServer(), NullLogger<RevitGateway>.Instance);

    private void Publish(string id, int pid, DateTime startUtc, string version, int? protocolVersion = null, string hostKind = "revit") =>
        new SessionStore(_sessions).Publish(new SessionInfo(
            SessionInfo.CurrentSchemaVersion,
            id,
            "pipe-" + id,
            "token-" + id,
            pid,
            startUtc,
            hostKind,
            version,
            protocolVersion ?? IpcProtocol.Version));

    private static DateTime CurrentStartTime()
    {
        using Process self = Process.GetCurrentProcess();
        return self.StartTime.ToUniversalTime();
    }

    private Process StartChild()
    {
        var info = new ProcessStartInfo("ping.exe", "-n 60 127.0.0.1")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
        };
        Process child = Process.Start(info) ?? throw new InvalidOperationException("Cannot start the helper process.");
        _children.Add(child);
        return child;
    }
}

/// <summary>The real server process over stdio against a fake Revit: instances listing and the active document warning.</summary>
public sealed class InstancesAndActiveDocumentEndToEndTests : IAsyncLifetime
{
    private readonly string _sessions = FakeRevitHost.NewSessionsDirectory();
    private readonly string _logs = FakeRevitHost.NewSessionsDirectory();
    private readonly List<Process> _children = [];

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public ValueTask DisposeAsync()
    {
        foreach (Process child in _children)
        {
            if (!child.HasExited)
            {
                child.Kill(entireProcessTree: true);
            }

            child.Dispose();
        }

        foreach (string directory in new[] { _sessions, _logs })
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }

        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task List_revit_instances_works_without_revit_and_is_an_empty_list()
    {
        await using McpClient client = await StartServerAsync();

        using JsonDocument json = await CallAsync(client, "list_revit_instances");

        json.RootElement.TryGetProperty("document", out _).Should().BeFalse();
        json.RootElement.GetProperty("privacy").GetString().Should().Be("strict");
        json.RootElement.GetProperty("data").GetProperty("totalCount").GetInt32().Should().Be(0);
        json.RootElement.GetProperty("data").GetProperty("items").GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task List_revit_instances_reports_the_instance_the_server_talks_to()
    {
        await using var revit = new FakeRevitHost(_sessions);
        await using McpClient client = await StartServerAsync();

        using JsonDocument before = await CallAsync(client, "list_revit_instances");
        _ = await client.CallToolAsync("list_levels", new Dictionary<string, object?>(), cancellationToken: TestContext.Current.CancellationToken);
        using JsonDocument after = await CallAsync(client, "list_revit_instances");

        foreach (JsonDocument json in new[] { before, after })
        {
            JsonElement item = json.RootElement.GetProperty("data").GetProperty("items").EnumerateArray().Single();
            item.GetProperty("pid").GetInt32().Should().Be(Environment.ProcessId);
            item.GetProperty("revitVersion").GetString().Should().Be("fake");
            item.GetProperty("isConnected").GetBoolean().Should().BeTrue();
            json.RootElement.GetProperty("warnings").GetArrayLength().Should().Be(0);
        }
    }

    [Fact]
    public async Task List_revit_instances_with_several_instances_marks_only_the_pinned_one()
    {
        await using var revit = new FakeRevitHost(_sessions);
        Process other = StartChild();
        await using var otherHost = new FakeRevitHost(
            _sessions,
            processId: other.Id,
            processStartTimeUtc: other.StartTime.ToUniversalTime(),
            hostVersion: "2026");

        await using (McpClient unpinned = await StartServerAsync())
        {
            using JsonDocument json = await CallAsync(unpinned, "list_revit_instances");
            JsonElement[] items = json.RootElement.GetProperty("data").GetProperty("items").EnumerateArray().ToArray();
            items.Should().HaveCount(2);
            items.Should().OnlyContain(i => !i.GetProperty("isConnected").GetBoolean());
        }

        await using (McpClient pinned = await StartServerAsync(pinnedPid: other.Id))
        {
            using JsonDocument json = await CallAsync(pinned, "list_revit_instances");
            JsonElement[] items = json.RootElement.GetProperty("data").GetProperty("items").EnumerateArray().ToArray();
            items.Single(i => i.GetProperty("isConnected").GetBoolean()).GetProperty("pid").GetInt32().Should().Be(other.Id);
        }
    }

    [Fact]
    public async Task One_empty_and_one_instance_with_a_document_picks_the_one_with_the_document_and_warns_once()
    {
        Process other = StartChild();
        await using var empty = new FakeRevitHost(_sessions, openDocuments: 0);
        await using var withDocument = new FakeRevitHost(
            _sessions,
            processId: other.Id,
            processStartTimeUtc: other.StartTime.ToUniversalTime(),
            hostVersion: "2026",
            openDocuments: 1);
        await using McpClient client = await StartServerAsync();

        string first = await CallTextAsync(client, "list_levels");
        string second = await CallTextAsync(client, "list_levels");

        using (JsonDocument json = JsonDocument.Parse(first))
        {
            JsonElement warning = json.RootElement.GetProperty("warnings").EnumerateArray().Single();
            warning.GetProperty("code").GetString().Should().Be("revit_instance_auto_selected");
            warning.GetProperty("message").GetString().Should().Contain("only one with an open document").And.Contain(other.Id.ToString(CultureInfo.InvariantCulture));
        }

        withDocument.Calls.Should().HaveCount(2);
        empty.Calls.Should().BeEmpty();
        second.Should().Be(FakeRevitHost.CannedResultText(), "the warning is added once");
    }

    [Fact]
    public async Task Two_instances_with_documents_are_still_refused_as_ambiguous()
    {
        Process other = StartChild();
        await using var first = new FakeRevitHost(_sessions, openDocuments: 1);
        await using var second = new FakeRevitHost(_sessions, processId: other.Id, processStartTimeUtc: other.StartTime.ToUniversalTime(), openDocuments: 2);
        await using McpClient client = await StartServerAsync();

        CallToolResult result = await client.CallToolAsync("list_levels", new Dictionary<string, object?>(), cancellationToken: TestContext.Current.CancellationToken);

        result.IsError.Should().BeTrue();
        result.Content.OfType<TextContentBlock>().Single().Text.Should().Contain("revit_instance_ambiguous");
    }

    [Fact]
    public async Task Two_empty_instances_are_still_refused_as_ambiguous()
    {
        Process other = StartChild();
        await using var first = new FakeRevitHost(_sessions, openDocuments: 0);
        await using var second = new FakeRevitHost(_sessions, processId: other.Id, processStartTimeUtc: other.StartTime.ToUniversalTime(), openDocuments: 0);
        await using McpClient client = await StartServerAsync();

        CallToolResult result = await client.CallToolAsync("list_levels", new Dictionary<string, object?>(), cancellationToken: TestContext.Current.CancellationToken);

        result.IsError.Should().BeTrue();
        result.Content.OfType<TextContentBlock>().Single().Text.Should().Contain("revit_instance_ambiguous");
    }

    [Fact]
    public async Task An_instance_that_cannot_report_its_documents_is_never_guessed()
    {
        Process other = StartChild();
        await using var unknown = new FakeRevitHost(_sessions);
        await using var withDocument = new FakeRevitHost(_sessions, processId: other.Id, processStartTimeUtc: other.StartTime.ToUniversalTime(), openDocuments: 1);
        await using McpClient client = await StartServerAsync();

        CallToolResult result = await client.CallToolAsync("list_levels", new Dictionary<string, object?>(), cancellationToken: TestContext.Current.CancellationToken);

        result.IsError.Should().BeTrue();
        result.Content.OfType<TextContentBlock>().Single().Text.Should().Contain("revit_instance_ambiguous");
    }

    [Fact]
    public async Task An_explicit_pid_wins_over_the_instance_with_documents_and_adds_no_warning()
    {
        Process other = StartChild();
        await using var pinnedEmpty = new FakeRevitHost(_sessions, openDocuments: 0);
        await using var withDocument = new FakeRevitHost(_sessions, processId: other.Id, processStartTimeUtc: other.StartTime.ToUniversalTime(), openDocuments: 1);
        await using McpClient client = await StartServerAsync(pinnedPid: Environment.ProcessId);

        string text = await CallTextAsync(client, "list_levels");

        text.Should().Be(FakeRevitHost.CannedResultText());
        pinnedEmpty.Calls.Should().HaveCount(1);
        withDocument.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task List_revit_instances_refuses_arguments()
    {
        await using McpClient client = await StartServerAsync();

        CallToolResult result = await client.CallToolAsync(
            "run_tool",
            new Dictionary<string, object?> { ["tool"] = "list_revit_instances", ["arguments"] = new Dictionary<string, object?> { ["pid"] = 1 } },
            cancellationToken: TestContext.Current.CancellationToken);

        result.IsError.Should().BeTrue();
        result.Content.OfType<TextContentBlock>().Single().Text.Should().Contain("invalid_arguments");
    }

    [Fact]
    public async Task The_warning_reaches_the_ai_once_after_the_active_document_changed()
    {
        int call = 0;
        await using var revit = new FakeRevitHost(_sessions, _ =>
        {
            int n = Interlocked.Increment(ref call);
            return new ToolCallResult([BIMproxy.Contracts.Ipc.ContentBlock.FromText(ActiveDocumentWatchTests.Envelope(n == 1 ? "doc-a" : "doc-b", isActive: true))], IsError: false);
        });
        await using McpClient client = await StartServerAsync();

        string first = await CallTextAsync(client, "list_levels");
        string second = await CallTextAsync(client, "list_levels");
        string third = await CallTextAsync(client, "list_levels");

        first.Should().Be(ActiveDocumentWatchTests.Envelope("doc-a", isActive: true), "the first call of a session only sets the baseline");
        using (JsonDocument json = JsonDocument.Parse(second))
        {
            JsonElement warning = json.RootElement.GetProperty("warnings").EnumerateArray().Single();
            warning.GetProperty("code").GetString().Should().Be("active_document_changed");
            warning.GetProperty("message").GetString().Should().Contain("'doc-b'");
            json.RootElement.GetProperty("document").GetProperty("documentId").GetString().Should().Be("doc-b");
        }

        third.Should().Be(ActiveDocumentWatchTests.Envelope("doc-b", isActive: true), "the change is reported once");
    }

    [Fact]
    public async Task Each_mcp_session_has_its_own_baseline()
    {
        int call = 0;
        await using var revit = new FakeRevitHost(_sessions, _ =>
        {
            int n = Interlocked.Increment(ref call);
            return new ToolCallResult([BIMproxy.Contracts.Ipc.ContentBlock.FromText(ActiveDocumentWatchTests.Envelope(n == 1 ? "doc-a" : "doc-b", isActive: true))], IsError: false);
        });
        await using McpClient firstSession = await StartServerAsync();
        await using McpClient secondSession = await StartServerAsync();

        _ = await CallTextAsync(firstSession, "list_levels");
        string other = await CallTextAsync(secondSession, "list_levels");

        other.Should().Be(ActiveDocumentWatchTests.Envelope("doc-b", isActive: true), "the second session never saw doc-a: no warning");
    }

    [Fact]
    public async Task A_live_write_carries_the_expected_active_document_and_the_server_never_probes()
    {
        await using var revit = new FakeRevitHost(_sessions, _ =>
            new ToolCallResult([BIMproxy.Contracts.Ipc.ContentBlock.FromText(ActiveDocumentWatchTests.Envelope("doc-a", isActive: true))], IsError: false));
        await using McpClient client = await StartServerAsync();

        _ = await CallToolTextAsync(client, "delete_elements", new Dictionary<string, object?> { ["ids"] = new[] { 1L } });
        _ = await CallToolTextAsync(client, "list_levels", new Dictionary<string, object?>());
        _ = await CallToolTextAsync(client, "delete_elements", new Dictionary<string, object?> { ["ids"] = new[] { 2L } });
        _ = await CallToolTextAsync(client, "delete_elements", new Dictionary<string, object?> { ["ids"] = new[] { 3L }, ["documentId"] = "doc-a" });
        _ = await CallToolTextAsync(client, "delete_elements", new Dictionary<string, object?> { ["ids"] = new[] { 4L }, ["dryRun"] = true });

        ToolCallParams[] calls = revit.Calls.ToArray();
        calls.Select(call => call.Tool).Should().Equal("delete_elements", "list_levels", "delete_elements", "delete_elements", "delete_elements");
        calls.Select(call => call.ExpectedActiveDocumentId).Should().Equal(
            [null, null, "doc-a", null, null],
            "only a live write that names no document carries the id, and only once the session has seen an active document");
    }

    [Fact]
    public async Task A_refusal_of_the_add_in_becomes_the_new_baseline_and_nothing_else_is_asked()
    {
        int writes = 0;
        await using var revit = new FakeRevitHost(_sessions, call =>
        {
            if (call.Tool == "list_levels")
            {
                return new ToolCallResult([BIMproxy.Contracts.Ipc.ContentBlock.FromText(ActiveDocumentWatchTests.Envelope("doc-a", isActive: true))], IsError: false);
            }

            if (Interlocked.Increment(ref writes) == 1)
            {
                var egress = new EgressFilter(PrivacyLevel.Protected, new AliasTable());
                return egress.Failure(
                    new BimproxyException(
                        ErrorCodes.InvalidArguments,
                        "The active Revit document changed since your last call; nothing was changed.",
                        "Pass 'documentId'.",
                        ErrorDetails.Technical(("tool", call.Tool), ("activeDocumentId", "doc-b"), ("previousDocumentId", "doc-a"))),
                    call.CallId);
            }

            return new ToolCallResult([BIMproxy.Contracts.Ipc.ContentBlock.FromText("{\"data\":{}}")], IsError: false);
        });
        await using McpClient client = await StartServerAsync();

        _ = await CallToolTextAsync(client, "list_levels", new Dictionary<string, object?>());
        CallToolResult refused = await client.CallToolAsync("delete_elements", new Dictionary<string, object?> { ["ids"] = new[] { 1L } }, cancellationToken: TestContext.Current.CancellationToken);
        _ = await CallToolTextAsync(client, "delete_elements", new Dictionary<string, object?> { ["ids"] = new[] { 1L } });

        refused.IsError.Should().BeTrue();
        revit.Calls.Select(call => call.Tool).Should().Equal("list_levels", "delete_elements", "delete_elements");
        revit.Calls.Select(call => call.ExpectedActiveDocumentId).Should().Equal([null, "doc-a", "doc-b"]);
    }

    private static async Task<string> CallToolTextAsync(McpClient client, string tool, Dictionary<string, object?> arguments)
    {
        CallToolResult result = await client.CallToolAsync(tool, arguments, cancellationToken: TestContext.Current.CancellationToken);
        string text = result.Content.OfType<TextContentBlock>().Single().Text;
        result.IsError.Should().NotBe(true, text);
        return text;
    }

    private static async Task<JsonDocument> CallAsync(McpClient client, string tool)
    {
        string text = await CallTextAsync(client, tool);
        return JsonDocument.Parse(text);
    }

    private static async Task<string> CallTextAsync(McpClient client, string tool)
    {
        // list_revit_instances is an optional tool: it runs through the read gateway, like the AI calls it.
        CallToolResult result = tool == "list_revit_instances"
            ? await client.CallToolAsync(
                "run_tool",
                new Dictionary<string, object?> { ["tool"] = tool, ["arguments"] = new Dictionary<string, object?>() },
                cancellationToken: TestContext.Current.CancellationToken)
            : await client.CallToolAsync(tool, new Dictionary<string, object?>(), cancellationToken: TestContext.Current.CancellationToken);
        string text = result.Content.OfType<TextContentBlock>().Single().Text;
        result.IsError.Should().NotBe(true, text);
        return text;
    }

    private Process StartChild()
    {
        var info = new ProcessStartInfo("ping.exe", "-n 60 127.0.0.1")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
        };
        Process child = Process.Start(info) ?? throw new InvalidOperationException("Cannot start the helper process.");
        _children.Add(child);
        return child;
    }

    private Task<McpClient> StartServerAsync(int? pinnedPid = null)
    {
        var environment = new Dictionary<string, string?>
        {
            ["BIMPROXY_SESSIONS_DIR"] = _sessions,
            ["BIMPROXY_LOG_DIR"] = _logs,
            [RevitGateway.TargetProcessVariable] = pinnedPid?.ToString(CultureInfo.InvariantCulture),
        };
        var transport = new StdioClientTransport(new StdioClientTransportOptions
        {
            Name = "bimproxy-test",
            Command = "dotnet",
            Arguments = [Path.Combine(AppContext.BaseDirectory, "BIMproxy.Server.dll")],
            EnvironmentVariables = environment,
        });
        return McpClient.CreateAsync(transport, cancellationToken: TestContext.Current.CancellationToken);
    }
}
