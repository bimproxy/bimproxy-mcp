// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using static BIMproxy.Revit.IntegrationTests.AcceptanceSupport;

namespace BIMproxy.Revit.IntegrationTests;

/// <summary>
/// <c>find_duplicates</c> on a model with rooms (<c>BIMproxy-Test-Building.rvt</c>, 6 rooms): Revit throws on
/// <c>LocationPoint.Rotation</c> for rooms, so rooms are left out of the comparison instead of failing the whole call.
/// </summary>
public sealed class FindDuplicatesRoomsInRevitTests
{
    [Fact]
    public async Task Find_duplicates_over_every_category_succeeds_on_a_model_with_rooms()
    {
        await using McpClient client = await StartServerAsync();
        JsonElement levels = await ReadAsync(client, "list_levels", []);
        Assert.SkipUnless(
            levels.GetProperty("data").GetProperty("items").EnumerateArray().Any(l => l.GetProperty("name").GetString() == "B L00"),
            "Requires BIMproxy-Test-Building.rvt (it has rooms).");

        JsonElement all = await ReadAsync(client, "find_duplicates", []);
        all.GetProperty("data").GetProperty("scannedCount").GetInt32().Should().BeGreaterThan(0);

        JsonElement rooms = await ReadAsync(client, "find_duplicates", new() { ["categories"] = new[] { "OST_Rooms" } });
        rooms.GetProperty("data").GetProperty("scannedCount").GetInt32().Should().Be(0, "rooms are not compared");
        rooms.GetProperty("data").GetProperty("totalCount").GetInt32().Should().Be(0);
    }

    private static async Task<JsonElement> ReadAsync(McpClient client, string tool, Dictionary<string, object?> arguments)
    {
        CallToolResult result = await client.CallToolRoutedAsync(tool, arguments, cancellationToken: TestContext.Current.CancellationToken);
        string text = result.Content.OfType<TextContentBlock>().Single().Text;
        result.IsError.Should().NotBe(true, text);
        using JsonDocument document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }
}
