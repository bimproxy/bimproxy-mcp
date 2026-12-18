// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Transport.Hosting;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using static BIMproxy.Revit.IntegrationTests.AcceptanceSupport;

namespace BIMproxy.Revit.IntegrationTests;

/// <summary>
/// Revit 2027 integration tests of <c>central_model</c> (ADR 0038). The refusals run on any model. Reload latest and a real
/// synchronization run only on the single-user worksharing fixture of <c>scripts/models/generate-workshared-model.ps1 -SingleUser</c>
/// (<c>BIMPROXY_WORKSHARING_FIXTURE</c>, else its default folder), never on a user file; without it they are skipped.
/// </summary>
public sealed class CentralModelInRevitTests
{
    private const string WorksharingMethod = IpcProtocol.DevMethodPrefix + "worksharing";
    private const string DefaultFixture = @"C:\BIMproxy-models\bimproxy-worksharing\fixture.json";
    private const string ApprovalModeMethod = IpcProtocol.DevMethodPrefix + "approvalMode";

    [Fact]
    public async Task Relinquish_and_synchronize_are_refused_while_the_setting_is_off_and_never_run_in_a_batch()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        await SetCentralActionsAsync(dev, false);

        CallToolResult relinquish = await CallRawAsync(client, new() { ["operation"] = "relinquish", ["confirm"] = true });
        relinquish.IsError.Should().BeTrue();
        Text(relinquish).Should().Contain("invalid_arguments").And.Contain("Synchronize with central");

        CallToolResult sync = await CallRawAsync(client, new() { ["operation"] = "synchronize", ["comment"] = "test", ["confirm"] = true });
        sync.IsError.Should().BeTrue();
        Text(sync).Should().Contain("Synchronize with central");

        // With the setting on, a batch still refuses it.
        await SetCentralActionsAsync(dev, true);
        try
        {
            CallToolResult batch = await client.CallToolRoutedAsync(
                "execute_batch",
                new Dictionary<string, object?>
                {
                    ["operations"] = new object[] { new Dictionary<string, object?> { ["tool"] = "central_model", ["arguments"] = new Dictionary<string, object?> { ["operation"] = "reload_latest" } } },
                    ["confirm"] = true,
                    ["idempotencyKey"] = Key(),
                },
                cancellationToken: Ct);
            batch.IsError.Should().BeTrue();
            Text(batch).Should().Contain("central_model");
        }
        finally
        {
            await SetCentralActionsAsync(dev, false);
        }
    }

    [Fact]
    public async Task A_model_that_is_not_workshared_has_no_central_model_to_reload()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        JsonElement info = await dev.Connection.SendRequestAsync(WorksharingMethod, Json("{\"action\":\"info\"}"), Ct);
        Assert.SkipWhen(info.GetProperty("isWorkshared").GetBoolean(), "The active document is workshared: run this test on the plain Building model.");

        CallToolResult reload = await CallRawAsync(client, new() { ["operation"] = "reload_latest", ["confirm"] = true });

        reload.IsError.Should().BeTrue();
        Text(reload).Should().Contain("not workshared");
    }

    [Fact]
    public async Task Reload_latest_and_an_approved_synchronization_work_on_the_single_user_fixture_and_a_refusal_publishes_nothing()
    {
        string? file = Environment.GetEnvironmentVariable("BIMPROXY_WORKSHARING_FIXTURE");
        if (string.IsNullOrEmpty(file))
        {
            file = DefaultFixture;
        }

        Assert.SkipUnless(!string.IsNullOrEmpty(file) && File.Exists(file), "Requires the workshared fixture: scripts/models/generate-workshared-model.ps1 -SingleUser.");
        using JsonDocument fixture = JsonDocument.Parse(File.ReadAllText(file!));
        Assert.SkipUnless(
            fixture.RootElement.TryGetProperty("mode", out JsonElement mode) && mode.GetString() == "singleUser",
            "Needs the single-user fixture: scripts/models/generate-workshared-model.ps1 -SingleUser.");
        string local = fixture.RootElement.GetProperty("localB").GetString()!;

        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        string originalId = await EnableWorksharingInRevitTests.ActiveDocumentIdAsync(client);
        JsonElement info = await dev.Connection.SendRequestAsync(WorksharingMethod, Json("{\"action\":\"info\"}"), Ct);
        if (!string.Equals(info.GetProperty("path").GetString(), local, StringComparison.OrdinalIgnoreCase))
        {
            _ = await dev.Connection.SendRequestAsync(WorksharingMethod, Json("{\"action\":\"openLocal\",\"path\":" + JsonSerializer.Serialize(local) + "}"), Ct);
        }

        await SetCentralActionsAsync(dev, true);
        try
        {
            // Reload latest: usual confirmation only.
            CallToolResult dry = await CallRawAsync(client, new() { ["operation"] = "reload_latest", ["dryRun"] = true });
            dry.IsError.Should().NotBe(true, Text(dry));
            CallToolResult reload = await CallRawAsync(client, new() { ["operation"] = "reload_latest", ["confirm"] = true, ["idempotencyKey"] = Key() });
            reload.IsError.Should().NotBe(true, Text(reload));

            // Synchronize: the AI's confirm is not enough, the card waits; a refusal changes nothing.
            Task<CallToolResult> refused = CallRawAsync(client, new() { ["operation"] = "synchronize", ["comment"] = "refused test", ["confirm"] = true, ["idempotencyKey"] = Key() });
            _ = await WaitForPendingApprovalAsync(dev);
            _ = await dev.Connection.SendRequestAsync(ApprovalModeMethod, Json("{\"action\":\"refuse\"}"), Ct);
            CallToolResult refusedResult = await refused;
            refusedResult.IsError.Should().BeTrue();
            Text(refusedResult).Should().Contain("confirmation_declined");

            // Approved: it runs, and the result carries the comment and the counts.
            Task<CallToolResult> approved = CallRawAsync(client, new() { ["operation"] = "synchronize", ["comment"] = "BIMproxy fixture sync", ["idempotencyKey"] = Key() });
            _ = await WaitForPendingApprovalAsync(dev);
            _ = await dev.Connection.SendRequestAsync(ApprovalModeMethod, Json("{\"action\":\"approve\"}"), Ct);
            CallToolResult done = await approved;
            done.IsError.Should().NotBe(true, Text(done));
            using JsonDocument result = JsonDocument.Parse(Text(done));
            JsonElement data = result.RootElement.GetProperty("data").GetProperty("data");
            data.GetProperty("done").GetBoolean().Should().BeTrue();
            data.GetProperty("comment").GetString().Should().Contain("fixture sync");
            data.GetProperty("elementsOwned").GetInt32().Should().BeGreaterThanOrEqualTo(0);

            // Relinquish: only what the user owns.
            CallToolResult relinquish = await CallRawAsync(client, new() { ["operation"] = "relinquish", ["confirm"] = true, ["idempotencyKey"] = Key() });
            relinquish.IsError.Should().NotBe(true, Text(relinquish));
        }
        finally
        {
            await SetCentralActionsAsync(dev, false);

            // Nothing left borrowed or unsaved on the fixture, so that closing Revit raises no prompt.
            _ = await dev.Connection.SendRequestAsync(WorksharingMethod, Json("{\"action\":\"release\"}"), Ct);

            // The fixture's local file is closed again, so the run ends on the working copy it started on.
            await EnableWorksharingInRevitTests.CloseEveryOtherDocumentAsync(client, originalId);
        }
    }

    private static async Task SetCentralActionsAsync(ClientSession dev, bool enabled) =>
        _ = await dev.Connection.SendRequestAsync(ApprovalModeMethod, Json("{\"action\":\"configure\",\"centralActions\":" + (enabled ? "true" : "false") + "}"), Ct);

    private static async Task<CallToolResult> CallRawAsync(McpClient client, Dictionary<string, object?> arguments) =>
        await client.CallToolRoutedAsync("central_model", arguments, cancellationToken: Ct);

    private static async Task<JsonElement> WaitForPendingApprovalAsync(ClientSession dev)
    {
        for (int attempt = 0; attempt < 100; attempt++)
        {
            JsonElement status = await dev.Connection.SendRequestAsync(ApprovalModeMethod, Json("{\"action\":\"status\"}"), Ct);
            if (status.GetProperty("pendingCount").GetInt32() > 0)
            {
                return status;
            }

            await Task.Delay(300, Ct);
        }

        throw new TimeoutException("No approval card appeared.");
    }

    private static string Key() => "central-" + Guid.NewGuid().ToString("N");

    private static System.Threading.CancellationToken Ct => TestContext.Current.CancellationToken;
}
