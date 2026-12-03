// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools.Elements;
using BIMproxy.Contracts.Tools.Meta;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Idempotency;
using BIMproxy.Core.Privacy;

namespace BIMproxy.Core.Tests.Idempotency;

public sealed class IdempotencyCoordinatorTests
{
    private static readonly DateTimeOffset BaseTime = new(2026, 11, 27, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Same_key_and_arguments_replay_with_replayed_true_and_confirm_is_ignored_in_hash()
    {
        DateTimeOffset now = BaseTime;
        var store = new InMemoryIdempotencyStore();
        var egress = EgressFilter.ForServer();
        var coordinator = new IdempotencyCoordinator(store, egress, () => now);
        int executions = 0;

        JsonElement firstArgs = Parse("{\"ids\":[101],\"idempotencyKey\":\"k-1\",\"confirm\":false}");
        ToolCallResult first = await coordinator.ExecuteAsync(
            "delete_elements",
            firstArgs,
            "c1",
            _ =>
            {
                executions++;
                return Task.FromResult(SuccessWriteResult(egress));
            },
            TestContext.Current.CancellationToken);

        first.IsError.Should().BeFalse();
        first.Content[0].Text.Should().NotContain("\"replayed\":true");

        // Retry with confirm: true and different property order -> still same hash, replayed without executing again.
        JsonElement secondArgs = Parse("{\"confirm\":true,\"idempotencyKey\":\"k-1\",\"ids\":[101]}");
        ToolCallResult second = await coordinator.ExecuteAsync(
            "delete_elements",
            secondArgs,
            "c2",
            _ =>
            {
                executions++;
                return Task.FromResult(SuccessWriteResult(egress));
            },
            TestContext.Current.CancellationToken);

        executions.Should().Be(1);
        second.IsError.Should().BeFalse();
        using JsonDocument doc = JsonDocument.Parse(second.Content[0].Text!);
        doc.RootElement.GetProperty("data").GetProperty("replayed").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task A_dry_run_is_never_stored_or_replayed_and_does_not_reserve_the_key_of_the_real_call_that_follows()
    {
        var store = new InMemoryIdempotencyStore();
        var coordinator = new IdempotencyCoordinator(store, EgressFilter.ForServer(), () => BaseTime);
        var egress = EgressFilter.ForServer();
        int executions = 0;
        Task<ToolCallResult> Run(string json) => coordinator.ExecuteAsync(
            "modify_elements",
            Parse(json),
            "c" + executions,
            _ =>
            {
                executions++;
                return Task.FromResult(SuccessWriteResult(egress));
            },
            TestContext.Current.CancellationToken);

        // The same dry run twice executes twice: nothing is replayed, nothing is stored.
        (await Run("{\"ids\":[1],\"operation\":\"move\",\"dryRun\":true,\"idempotencyKey\":\"k-dry\"}")).Content[0].Text.Should().NotContain("\"replayed\":true");
        (await Run("{\"ids\":[1],\"operation\":\"move\",\"dryRun\":true,\"idempotencyKey\":\"k-dry\"}")).Content[0].Text.Should().NotContain("\"replayed\":true");
        (await Run("{\"ids\":[9],\"operation\":\"move\",\"dryRun\":true}")).IsError.Should().BeFalse();
        (await Run("{\"ids\":[9],\"operation\":\"move\",\"dryRun\":true}")).Content[0].Text.Should().NotContain("\"replayed\":true");
        executions.Should().Be(4);
        store.TryGet("k-dry", BaseTime).Should().BeNull();
        store.TryGet("k-dry#dry-run", BaseTime).Should().BeNull();

        // A dry run with another argument under the key is not a conflict either.
        (await Run("{\"ids\":[2],\"operation\":\"move\",\"dryRun\":true,\"idempotencyKey\":\"k-dry\"}")).IsError.Should().BeFalse();

        // The real call runs, and keeps its protection: same key and arguments replay, different arguments conflict.
        (await Run("{\"ids\":[1],\"operation\":\"move\",\"idempotencyKey\":\"k-dry\"}")).IsError.Should().BeFalse("the real call runs, it is not a conflict");
        executions.Should().Be(6);
        (await Run("{\"ids\":[1],\"operation\":\"move\",\"idempotencyKey\":\"k-dry\"}")).Content[0].Text.Should().Contain("\"replayed\":true");
        (await Run("{\"ids\":[2],\"operation\":\"move\",\"idempotencyKey\":\"k-dry\"}")).Content[0].Text.Should().Contain("idempotency_conflict");
        executions.Should().Be(6);
    }

    [Fact]
    public async Task Same_key_with_different_arguments_returns_idempotency_conflict()
    {
        var store = new InMemoryIdempotencyStore();
        var egress = EgressFilter.ForServer();
        var coordinator = new IdempotencyCoordinator(store, egress, () => BaseTime);

        _ = await coordinator.ExecuteAsync(
            "delete_elements",
            Parse("{\"ids\":[101],\"idempotencyKey\":\"k-conflict\"}"),
            "c1",
            _ => Task.FromResult(SuccessWriteResult(egress)),
            TestContext.Current.CancellationToken);

        ToolCallResult conflict = await coordinator.ExecuteAsync(
            "delete_elements",
            Parse("{\"ids\":[202],\"idempotencyKey\":\"k-conflict\"}"),
            "c2",
            _ => throw new InvalidOperationException("Must not execute on conflict."),
            TestContext.Current.CancellationToken);

        conflict.IsError.Should().BeTrue();
        conflict.Content[0].Text.Should().Contain(ErrorCodes.IdempotencyConflict);
    }

    [Fact]
    public async Task Concurrent_calls_with_same_key_await_first_execution_and_mark_second_replayed()
    {
        var store = new InMemoryIdempotencyStore();
        var egress = EgressFilter.ForServer();
        var coordinator = new IdempotencyCoordinator(store, egress, () => BaseTime);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int executions = 0;

        JsonElement args = Parse("{\"ids\":[101],\"idempotencyKey\":\"k-inflight\"}");

        Task<ToolCallResult> task1 = coordinator.ExecuteAsync(
            "delete_elements",
            args,
            "c1",
            async _ =>
            {
                Interlocked.Increment(ref executions);
                started.TrySetResult();
                await release.Task.ConfigureAwait(false);
                return SuccessWriteResult(egress);
            },
            TestContext.Current.CancellationToken);

        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Task<ToolCallResult> task2 = coordinator.ExecuteAsync(
            "delete_elements",
            args,
            "c2",
            _ =>
            {
                Interlocked.Increment(ref executions);
                return Task.FromResult(SuccessWriteResult(egress));
            },
            TestContext.Current.CancellationToken);

        release.TrySetResult();
        ToolCallResult[] results = await Task.WhenAll(task1, task2);

        executions.Should().Be(1);
        results[0].Content[0].Text.Should().NotContain("\"replayed\":true");
        results[1].Content[0].Text.Should().Contain("\"replayed\":true");
    }

    [Fact]
    public async Task Record_expires_after_24_hours_and_derived_key_after_its_window()
    {
        DateTimeOffset now = BaseTime;
        var store = new InMemoryIdempotencyStore();
        var egress = EgressFilter.ForServer();
        var coordinator = new IdempotencyCoordinator(store, egress, () => now);
        int executions = 0;

        JsonElement explicitArgs = Parse("{\"ids\":[101],\"idempotencyKey\":\"k-exp\"}");
        _ = await coordinator.ExecuteAsync("delete_elements", explicitArgs, "c1", _ => { executions++; return Task.FromResult(SuccessWriteResult(egress)); }, TestContext.Current.CancellationToken);

        now = BaseTime + TimeSpan.FromHours(24) + TimeSpan.FromSeconds(1);
        _ = await coordinator.ExecuteAsync("delete_elements", explicitArgs, "c2", _ => { executions++; return Task.FromResult(SuccessWriteResult(egress)); }, TestContext.Current.CancellationToken);
        executions.Should().Be(2);

        // Derived key (no idempotencyKey): replays for the whole window (3 minutes by default), then executes again.
        now = BaseTime;
        int derivedExecutions = 0;
        JsonElement autoArgs = Parse("{\"ids\":[303]}");
        Task<ToolCallResult> RunAuto(string callId) => coordinator.ExecuteAsync("delete_elements", autoArgs, callId, _ => { derivedExecutions++; return Task.FromResult(SuccessWriteResult(egress)); }, TestContext.Current.CancellationToken);

        _ = await RunAuto("a1");
        ToolCallResult autoReplay = await RunAuto("a2");
        derivedExecutions.Should().Be(1);
        autoReplay.Content[0].Text.Should().Contain("\"replayed\":true");

        now = BaseTime + TimeSpan.FromSeconds(119);
        (await RunAuto("a3")).Content[0].Text.Should().Contain("\"replayed\":true", "a retry after the 120 s call timeout still replays");
        derivedExecutions.Should().Be(1);

        now = BaseTime + TimeSpan.FromMinutes(3) + TimeSpan.FromSeconds(1);
        _ = await RunAuto("a4");
        derivedExecutions.Should().Be(2);
    }

    [Fact]
    public async Task A_derived_key_stays_stable_for_at_least_the_timeout_given_by_the_caller_whatever_the_clock_bucket()
    {
        DateTimeOffset now = BaseTime + TimeSpan.FromSeconds(59);
        var egress = EgressFilter.ForServer();
        var coordinator = new IdempotencyCoordinator(new InMemoryIdempotencyStore(), egress, () => now);
        int executions = 0;
        JsonElement args = Parse("{\"ids\":[7]}");
        Task<ToolCallResult> Run() => coordinator.ExecuteAsync(
            "export",
            args,
            "c",
            _ => { executions++; return Task.FromResult(SuccessWriteResult(egress)); },
            TestContext.Current.CancellationToken,
            TimeSpan.FromMinutes(11));

        _ = await Run();

        // A long running tool (10 minute timeout) is retried after almost 10 minutes: replayed, never applied twice.
        now = BaseTime + TimeSpan.FromSeconds(59) + TimeSpan.FromMinutes(10);
        (await Run()).Content[0].Text.Should().Contain("\"replayed\":true");
        executions.Should().Be(1);

        now = BaseTime + TimeSpan.FromSeconds(59) + TimeSpan.FromMinutes(11) + TimeSpan.FromSeconds(1);
        _ = await Run();
        executions.Should().Be(2);
    }

    [Fact]
    public async Task Errors_including_confirmation_required_are_not_cached_so_retry_after_confirmation_runs()
    {
        var store = new InMemoryIdempotencyStore();
        var egress = EgressFilter.ForServer();
        var coordinator = new IdempotencyCoordinator(store, egress, () => BaseTime);
        int executions = 0;

        ToolCallResult first = await coordinator.ExecuteAsync(
            "delete_elements",
            Parse("{\"ids\":[101],\"idempotencyKey\":\"k-confirm\"}"),
            "c1",
            _ =>
            {
                executions++;
                return Task.FromResult(egress.Failure(new BimproxyException(ErrorCodes.ConfirmationRequired, "Confirm."), "c1"));
            },
            TestContext.Current.CancellationToken);

        first.IsError.Should().BeTrue();

        ToolCallResult second = await coordinator.ExecuteAsync(
            "delete_elements",
            Parse("{\"ids\":[101],\"idempotencyKey\":\"k-confirm\",\"confirm\":true}"),
            "c2",
            _ =>
            {
                executions++;
                return Task.FromResult(SuccessWriteResult(egress));
            },
            TestContext.Current.CancellationToken);

        executions.Should().Be(2);
        second.IsError.Should().BeFalse();
        second.Content[0].Text.Should().NotContain("\"replayed\":true");
    }

    [Fact]
    public async Task An_automatic_key_is_per_document_and_per_model_version()
    {
        var egress = EgressFilter.ForServer();
        var coordinator = new IdempotencyCoordinator(new InMemoryIdempotencyStore(), egress, () => BaseTime);
        int executions = 0;
        Task<ToolCallResult> Run(string json, string? scope) => coordinator.ExecuteAsync(
            "delete_elements",
            Parse(json),
            "c" + executions,
            _ =>
            {
                executions++;
                return Task.FromResult(SuccessWriteResult(egress));
            },
            TestContext.Current.CancellationToken,
            scope: scope);

        _ = await Run("{\"ids\":[7]}", "doc-a");
        _ = await Run("{\"ids\":[7]}", "doc-a");
        executions.Should().Be(1, "the same call on the same document is a retry");

        _ = await Run("{\"ids\":[7]}", "doc-b");
        executions.Should().Be(2, "the same call on another document is another call");

        _ = await Run("{\"ids\":[7],\"modelVersion\":\"v2\"}", "doc-a");
        executions.Should().Be(3, "the same call against another model version is another call");
    }

    [Fact]
    public async Task Invalidating_the_automatic_keys_makes_a_call_repeated_after_an_undo_run_again_but_keeps_supplied_keys()
    {
        var egress = EgressFilter.ForServer();
        var coordinator = new IdempotencyCoordinator(new InMemoryIdempotencyStore(), egress, () => BaseTime);
        int executions = 0;
        Task<ToolCallResult> Run(string json) => coordinator.ExecuteAsync(
            "delete_elements",
            Parse(json),
            "c" + executions,
            _ =>
            {
                executions++;
                return Task.FromResult(SuccessWriteResult(egress));
            },
            TestContext.Current.CancellationToken,
            scope: "doc-a");

        _ = await Run("{\"ids\":[7]}");
        _ = await Run("{\"ids\":[8],\"idempotencyKey\":\"mine\"}");
        executions.Should().Be(2);

        coordinator.InvalidateAutoKeys();

        _ = await Run("{\"ids\":[7]}");
        executions.Should().Be(3, "after an undo the same call is a new change");
        _ = await Run("{\"ids\":[8],\"idempotencyKey\":\"mine\"}");
        executions.Should().Be(3, "a key the caller chose still replays");
    }

    [Fact]
    public async Task A_repeated_undo_replays_even_after_the_automatic_keys_were_invalidated()
    {
        var egress = EgressFilter.ForServer();
        var coordinator = new IdempotencyCoordinator(new InMemoryIdempotencyStore(), egress, () => BaseTime);
        int executions = 0;
        Task<ToolCallResult> Run(string json) => coordinator.ExecuteAsync(
            UndoActionTool.Name,
            Parse(json),
            "c" + executions,
            _ =>
            {
                executions++;
                return Task.FromResult(SuccessWriteResult(egress));
            },
            TestContext.Current.CancellationToken,
            scope: "doc-a");

        _ = await Run("{\"callId\":\"abc\"}");
        coordinator.InvalidateAutoKeys();

        _ = await Run("{\"callId\":\"abc\"}");
        executions.Should().Be(1, "retrying the same undo is a retry, not a new undo");
    }

    private static ToolCallResult SuccessWriteResult(EgressFilter egress)
    {
        var response = new ToolResponse<WriteResult<DeleteElementsResult>>(
            new WriteResult<DeleteElementsResult>(
                new DeleteElementsResult([101L], 1),
                DryRun: false,
                Summary: "Delete 1 element(s).",
                Created: [],
                Modified: [],
                Deleted: [new DeletedElement(101L)],
                Changes: [],
                TotalChanges: 0,
                Undo: UndoAvailability.Unavailable("deletions are restored with Ctrl+Z in Revit")),
            new DocumentRef("d1", new ModelText("Model.rvt", false, DataClass.FilePath, Aliases.File), true),
            "d1.e.1",
            null,
            DeleteElementsTool.Descriptor.UntrustedFields,
            []);
        return egress.Success(response, ContractsJsonContext.Default.ToolResponseWriteResultDeleteElementsResult);
    }

    private static JsonElement Parse(string json)
    {
        using JsonDocument doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }
}
