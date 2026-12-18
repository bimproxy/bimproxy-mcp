// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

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
/// End-to-end Revit 2027 integration tests for <c>delete_elements</c> and confirmation thresholds.
/// </summary>
public sealed class DeleteElementsInRevitTests
{
    [Fact]
    public async Task Delete_level_requires_confirmation_and_dry_run_skips_confirmation()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession devSession = await ConnectDevAsync();

        await SaveAsync(devSession);
        long tempLevelId = 0;
        bool levelStillExists = false;
        try
        {
            // A temporary level, so that no fixture level is touched.
            JsonElement created = await devSession.Connection.SendRequestAsync(
                MutateLevelMethod,
                Json("{\"action\":\"create\",\"name\":\"BIMproxy Delete Test Level\",\"elevationMetres\":42.0}"),
                TestContext.Current.CancellationToken);
            tempLevelId = created.GetProperty("id").GetInt64();
            levelStillExists = true;

            // 1. Dry run on a level does NOT ask for confirmation and leaves the level intact.
            CallToolResult dryRun = await client.CallToolRoutedAsync(
                "delete_elements",
                new Dictionary<string, object?> { ["ids"] = new[] { tempLevelId }, ["dryRun"] = true },
                cancellationToken: TestContext.Current.CancellationToken);
            dryRun.IsError.Should().NotBe(true);
            using (JsonDocument doc = JsonDocument.Parse(dryRun.Content.OfType<TextContentBlock>().Single().Text))
            {
                doc.RootElement.GetProperty("data").GetProperty("dryRun").GetBoolean().Should().BeTrue();
                doc.RootElement.GetProperty("data").GetProperty("deleted").EnumerateArray()
                    .Select(e => e.GetProperty("id").GetInt64())
                    .Should().Contain(tempLevelId);
            }

            // 2. Real call without confirm: true returns confirmation_required with reversible = false.
            CallToolResult unconfirmed = await client.CallToolRoutedAsync(
                "delete_elements",
                new Dictionary<string, object?> { ["ids"] = new[] { tempLevelId } },
                cancellationToken: TestContext.Current.CancellationToken);
            unconfirmed.IsError.Should().BeTrue();
            using (JsonDocument doc = JsonDocument.Parse(unconfirmed.Content.OfType<TextContentBlock>().Single().Text))
            {
                JsonElement error = doc.RootElement.GetProperty("error");
                error.GetProperty("code").GetString().Should().Be("confirmation_required");
                error.GetProperty("details").GetProperty("reversible").GetString().Should().Be("false");
            }

            // 3. Real call with confirm: true succeeds and reports undo.available = false.
            CallToolResult confirmed = await client.CallToolRoutedAsync(
                "delete_elements",
                new Dictionary<string, object?> { ["ids"] = new[] { tempLevelId }, ["confirm"] = true },
                cancellationToken: TestContext.Current.CancellationToken);
            confirmed.IsError.Should().NotBe(true);
            levelStillExists = false;
            using (JsonDocument doc = JsonDocument.Parse(confirmed.Content.OfType<TextContentBlock>().Single().Text))
            {
                JsonElement data = doc.RootElement.GetProperty("data");
                data.GetProperty("deleted").EnumerateArray().Select(e => e.GetProperty("id").GetInt64()).Should().Contain(tempLevelId);
                data.GetProperty("undo").GetProperty("available").GetBoolean().Should().BeFalse();
                data.GetProperty("undo").GetProperty("reason").GetString().Should().Be("deletions are restored with Ctrl+Z in Revit");
            }
        }
        finally
        {
            if (levelStillExists && tempLevelId > 0)
            {
                await devSession.Connection.SendRequestAsync(
                    MutateLevelMethod,
                    Json("{\"action\":\"delete\",\"id\":" + tempLevelId + "}"),
                    TestContext.Current.CancellationToken);
            }

            await SaveAsync(devSession);
        }
    }
}
