// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using BIMproxy.Transport.Hosting;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using static BIMproxy.Revit.IntegrationTests.AcceptanceSupport;

namespace BIMproxy.Revit.IntegrationTests;

/// <summary>
/// Text oracles (ADR 0016): a rename, a filter or a search that compares part of a hidden value, or its order, never
/// tells the AI anything about the hidden text. Uses the canaries of <see cref="CanaryScope"/> (level "L01 Canary Tower").
/// </summary>
public sealed class TextOracleInRevitTests
{
    [Fact]
    public async Task Rename_by_find_takes_an_alias_whole_or_leaves_it_alone()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        await using var canaries = new CanaryScope(client, dev);
        await canaries.SetupAsync(null);
        (long levelId, string shown, _) = await CanaryLevelAsync(client);
        string alias = shown.Substring("L01 ".Length);

        // Part of the alias: refused, without any value.
        CallToolResult partial = await client.CallToolRoutedAsync("rename_elements", Rename(levelId, alias.Substring(0, alias.Length - 1), "X"), cancellationToken: Ct);
        partial.IsError.Should().BeTrue();
        ErrorCode(Text(partial)).Should().Be("invalid_arguments");
        AssertNoCanary(Text(partial), "rename_elements");

        // Part of the hidden value: no match, the name the AI sees stays the same.
        JsonElement inside = await CallJsonAsync(client, "rename_elements", Rename(levelId, "nary To", "X"));
        NewName(inside).Should().Be(shown);

        // The whole alias: replaced.
        JsonElement whole = await CallJsonAsync(client, "rename_elements", Rename(levelId, alias, "Lobby"));
        NewName(whole).Should().Be("L01 Lobby");
    }

    [Fact]
    public async Task Query_part_and_order_filters_never_test_the_hidden_text()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        await using var canaries = new CanaryScope(client, dev);
        await canaries.SetupAsync(null);
        (long levelId, string shown, string privacy) = await CanaryLevelAsync(client);

        static Dictionary<string, object?> Query(string op, string value) => new()
        {
            ["classes"] = new[] { "Level" },
            ["parameterFilters"] = new[] { new Dictionary<string, object?> { ["parameter"] = "DATUM_TEXT", ["op"] = op, ["value"] = value } },
            ["fields"] = new[] { "name" },
        };

        CallToolResult order = await client.CallToolRoutedAsync("query_elements", Query("lt", "L01 Canary U"), cancellationToken: Ct);
        string orderText = Text(order);
        AssertNoCanary(orderText, "query_elements");
        if (privacy == "strict")
        {
            // Strict: text order and part filters are refused.
            order.IsError.Should().BeTrue();
            ErrorCode(orderText).Should().Be("invalid_arguments");
            return;
        }

        // Protected: the aliased name "L01 PROJECT_n" is compared, so the hidden "Canary Tower" < "U" tells nothing.
        order.IsError.Should().NotBe(true, orderText);
        using JsonDocument orderJson = JsonDocument.Parse(orderText);
        Ids(orderJson.RootElement).Should().NotContain(levelId);
        Ids(await CallJsonAsync(client, "query_elements", Query("contains", "nary To"))).Should().NotContain(levelId);
        Ids(await CallJsonAsync(client, "query_elements", Query("contains", shown.Substring("L01 ".Length)))).Should().Contain(levelId);
    }

    [Fact]
    public async Task Schedule_row_text_never_tests_the_hidden_text()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        List<long> walls = await IdsAsync(client, "OST_Walls", 1);
        Assert.SkipWhen(walls.Count == 0, "Requires a model with walls.");
        long wall = walls[0];
        await using var canaries = new CanaryScope(client, dev);
        await canaries.SetupAsync(wall);
        (_, string shown, string privacy) = await CanaryLevelAsync(client);
        string alias = shown.Substring("L01 ".Length);

        JsonElement created = await WriteJsonAsync(client, "create_schedule", new()
        {
            ["category"] = "OST_Walls",
            ["name"] = "BIMproxy oracle walls",
            ["fields"] = new[] { "ALL_MODEL_INSTANCE_COMMENTS" },
        });
        string undo = UndoId(created);
        long scheduleId = created.GetProperty("data").GetProperty("data").GetProperty("schedule").GetProperty("id").GetInt64();
        try
        {
            CallToolResult part = await client.CallToolRoutedAsync(
                "run_tool",
                Gateway("find_schedule_elements", new() { ["scheduleId"] = scheduleId, ["rowText"] = "nary To" }),
                cancellationToken: Ct);
            string partText = Text(part);
            AssertNoCanary(partText, "find_schedule_elements");
            if (privacy == "strict")
            {
                // Strict: cells are masked, a row text search is refused.
                part.IsError.Should().BeTrue();
                ErrorCode(partText).Should().Be("invalid_arguments");
                return;
            }

            // Protected: the cell "PROJECT_n comment" is searched, so a piece of the hidden value finds nothing.
            part.IsError.Should().NotBe(true, partText);
            using JsonDocument partJson = JsonDocument.Parse(partText);
            Rows(partJson.RootElement).Should().NotContain(wall);
            Rows(await ReadJsonAsync(client, "find_schedule_elements", new() { ["scheduleId"] = scheduleId, ["rowText"] = alias + " comment" })).Should().Contain(wall);
        }
        finally
        {
            CallToolResult undone = await client.CallToolRoutedAsync(
                "undo_action",
                new Dictionary<string, object?> { ["callId"] = undo, ["idempotencyKey"] = Key("oracle-schedule-undo") },
                cancellationToken: Ct);
            undone.IsError.Should().NotBe(true, Text(undone));
        }
    }

    [Fact]
    public async Task Schedule_part_filters_on_hidden_values_are_refused()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        List<long> walls = await IdsAsync(client, "OST_Walls", 1);
        Assert.SkipWhen(walls.Count == 0, "Requires a model with walls.");
        await using var canaries = new CanaryScope(client, dev);
        await canaries.SetupAsync(walls[0]);

        // A wall comment holds the project value: a part rule on comments would test it (Protected and Strict).
        CallToolResult refused = await client.CallToolRoutedAsync("run_write_tool", Gateway("create_schedule", new()
        {
            ["category"] = "OST_Walls",
            ["name"] = "BIMproxy oracle filter",
            ["fields"] = new[] { "ALL_MODEL_INSTANCE_COMMENTS" },
            ["filters"] = new[] { new Dictionary<string, object?> { ["field"] = "ALL_MODEL_INSTANCE_COMMENTS", ["operator"] = "contains", ["value"] = "nary To" } },
            ["idempotencyKey"] = Key("oracle-filter"),
        }), cancellationToken: Ct);
        string text = Text(refused);
        refused.IsError.Should().BeTrue(text);
        ErrorCode(text).Should().Be("invalid_arguments");
        AssertNoCanary(text, "create_schedule");
    }

    [Fact]
    public async Task Material_name_filter_never_tests_the_hidden_text()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        await using var canaries = new CanaryScope(client, dev);
        await canaries.SetupAsync(null);
        (_, string shown, _) = await CanaryLevelAsync(client);
        string alias = shown.Substring("L01 ".Length);

        JsonElement created = await WriteJsonAsync(client, "manage_materials", new() { ["operation"] = "create", ["name"] = "Canary Tower brick" });
        string undo = UndoId(created);
        long material = created.GetProperty("data").GetProperty("data").GetProperty("materials")[0].GetProperty("element").GetProperty("id").GetInt64();
        try
        {
            // The name the AI sees is "PROJECT_n brick": a piece of the hidden value finds nothing (every level).
            Materials(await ReadJsonAsync(client, "list_materials", new() { ["nameContains"] = "nary To", ["limit"] = 500 })).Should().NotContain(material);
            Materials(await ReadJsonAsync(client, "list_materials", new() { ["nameContains"] = alias + " brick", ["limit"] = 500 })).Should().Contain(material);
        }
        finally
        {
            CallToolResult undone = await client.CallToolRoutedAsync(
                "undo_action",
                new Dictionary<string, object?> { ["callId"] = undo, ["idempotencyKey"] = Key("oracle-material-undo") },
                cancellationToken: Ct);
            undone.IsError.Should().NotBe(true, Text(undone));
        }
    }

    private static List<long> Materials(JsonElement list) =>
        list.GetProperty("data").GetProperty("items").EnumerateArray().Select(i => i.GetProperty("element").GetProperty("id").GetInt64()).ToList();

    private static List<long> Rows(JsonElement find) =>
        find.GetProperty("data").GetProperty("items").EnumerateArray().Select(i => i.GetProperty("element").GetProperty("id").GetInt64()).ToList();

    private static List<long> Ids(JsonElement query) =>
        query.GetProperty("data").GetProperty("items").EnumerateArray().Select(i => i.GetProperty("element").GetProperty("id").GetInt64()).ToList();

    private static Dictionary<string, object?> Rename(long id, string find, string replace) => new()
    {
        ["ids"] = new[] { id },
        ["find"] = find,
        ["replace"] = replace,
        ["dryRun"] = true,
        ["idempotencyKey"] = Key("oracle-rename"),
    };

    private static string NewName(JsonElement write) =>
        write.GetProperty("data").GetProperty("data").GetProperty("items")[0].GetProperty("name").GetString()!;

    // The canary level as the AI sees it ("L01 PROJECT_n").
    private static async Task<(long Id, string Name, string Privacy)> CanaryLevelAsync(McpClient client)
    {
        JsonElement levels = await CallJsonAsync(client, "list_levels", new() { ["limit"] = 500 });
        JsonElement level = levels.GetProperty("data").GetProperty("items").EnumerateArray()
            .Single(l => Regex.IsMatch(l.GetProperty("name").GetString()!, "^L01 PROJECT_[0-9]+$"));
        return (level.GetProperty("element").GetProperty("id").GetInt64(), level.GetProperty("name").GetString()!, levels.GetProperty("privacy").GetString()!);
    }
}
