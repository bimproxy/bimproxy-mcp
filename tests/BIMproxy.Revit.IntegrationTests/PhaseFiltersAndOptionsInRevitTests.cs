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
/// Revit 2027 integration tests for the phase filters and design options: <c>list_phases</c> reads them, <c>manage_phase_filters</c>
/// creates, renames and changes them in one undo each, and <c>query_elements</c> filters and reports the design option. Works on any
/// model; a model without design options checks the empty read and the refusal of an id that is not a design option.
/// </summary>
public sealed class PhaseFiltersAndOptionsInRevitTests
{
    private static readonly string[] Presentations = ["by_category", "overridden", "not_displayed"];

    [Fact]
    public async Task Phase_filters_and_design_options_are_read_with_their_presentations()
    {
        await using McpClient client = await StartServerAsync();

        JsonElement listed = await ListAsync(client);
        JsonElement data = listed.GetProperty("data");
        data.GetProperty("items").GetArrayLength().Should().BeGreaterThan(0);

        JsonElement[] filters = [.. data.GetProperty("phaseFilters").EnumerateArray()];
        filters.Should().NotBeEmpty("every Revit project has phase filters");
        foreach (JsonElement filter in filters)
        {
            filter.GetProperty("name").GetString().Should().NotBeNullOrEmpty();
            JsonElement presentation = filter.GetProperty("presentation");
            foreach (string status in new[] { "new", "existing", "demolished", "temporary" })
            {
                Presentations.Should().Contain(presentation.GetProperty(status).GetString());
            }
        }

        string[] untrusted = [.. listed.GetProperty("untrustedFields").EnumerateArray().Select(e => e.GetString()!)];
        untrusted.Should().Contain("data.phaseFilters[].name");

        JsonElement[] sets = [.. data.GetProperty("designOptionSets").EnumerateArray()];
        foreach (JsonElement set in sets)
        {
            JsonElement[] options = [.. set.GetProperty("options").EnumerateArray()];
            options.Count(o => o.GetProperty("isPrimary").GetBoolean()).Should().Be(1, "a design option set has one primary option");
        }

        // The extra lists come on the first page only.
        JsonElement second = await CallJsonAsync(client, "list_phases", new() { ["includePhaseFilters"] = true, ["includeDesignOptions"] = true, ["limit"] = 1 });
        if (second.GetProperty("data").TryGetProperty("nextCursor", out JsonElement cursor) && cursor.ValueKind == JsonValueKind.String)
        {
            JsonElement next = await CallJsonAsync(client, "list_phases", new() { ["includePhaseFilters"] = true, ["includeDesignOptions"] = true, ["cursor"] = cursor.GetString(), ["limit"] = 1 });
            next.GetProperty("data").TryGetProperty("phaseFilters", out _).Should().BeFalse();
        }
    }

    [Fact]
    public async Task Query_elements_reports_and_filters_the_design_option()
    {
        await using McpClient client = await StartServerAsync();

        JsonElement data = (await ListAsync(client)).GetProperty("data");
        long[] optionIds = [.. data.GetProperty("designOptionSets").EnumerateArray()
            .SelectMany(s => s.GetProperty("options").EnumerateArray())
            .Select(o => o.GetProperty("element").GetProperty("id").GetInt64())];

        if (optionIds.Length == 0)
        {
            // Without design options every element is in the main model, and a phase id is not a design option.
            JsonElement walls = await CallJsonAsync(client, "query_elements", new() { ["categories"] = new[] { "OST_Walls" }, ["fields"] = new[] { "designOption" }, ["limit"] = 50 });
            walls.GetProperty("data").GetProperty("items").EnumerateArray().Any(i => i.TryGetProperty("designOptionId", out _)).Should().BeFalse();

            long phaseId = data.GetProperty("items")[0].GetProperty("element").GetProperty("id").GetInt64();
            CallToolResult refused = await client.CallToolRoutedAsync("query_elements", new Dictionary<string, object?> { ["designOptionId"] = phaseId }, cancellationToken: Ct);
            refused.IsError.Should().BeTrue();
            ErrorCode(Text(refused)).Should().Be("invalid_arguments");
            Text(refused).Should().Contain("list_phases");
            return;
        }

        JsonElement inOption = await CallJsonAsync(client, "query_elements", new() { ["designOptionId"] = optionIds[0], ["fields"] = new[] { "designOption" }, ["limit"] = 100 });
        inOption.GetProperty("data").GetProperty("items").EnumerateArray()
            .Should().OnlyContain(i => i.GetProperty("designOptionId").GetInt64() == optionIds[0]);
    }

    [Fact]
    public async Task Phase_filters_are_created_renamed_and_changed_with_one_undo_each()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        await SaveAsync(dev);

        string suffix = Guid.NewGuid().ToString("N")[..6];
        string Name(string part) => "BIMproxy Phases " + part + " " + suffix;
        JsonElement[] start = await FiltersAsync(client);
        JsonElement existing = start[0];
        string existingName = existing.GetProperty("name").GetString()!;
        string existingNew = existing.GetProperty("presentation").GetProperty("new").GetString()!;
        string otherNew = Presentations.First(p => p != existingNew);
        var pending = new List<JsonElement>();

        try
        {
            // 1. A dry run reports the plan and changes nothing.
            JsonElement dry = await WriteJsonAsync(client, "manage_phase_filters", new()
            {
                ["operations"] = new object[] { Create(Name("dry"), new() { ["demolished"] = "by_category" }) },
                ["dryRun"] = true,
            });
            dry.GetProperty("data").GetProperty("data").GetProperty("createdCount").GetInt32().Should().Be(1);
            (await FiltersAsync(client)).Should().HaveCount(start.Length);

            // 2. Two creations and an update of the first in one call: one undo.
            JsonElement batch = await WriteJsonAsync(client, "manage_phase_filters", new()
            {
                ["operations"] = new object[]
                {
                    Create(Name("demolition"), new() { ["new"] = "not_displayed", ["existing"] = "not_displayed", ["demolished"] = "by_category" }),
                    Create(Name("existing"), null),
                    new Dictionary<string, object?> { ["op"] = "update", ["name"] = Name("demolition"), ["newName"] = Name("demolished only"), ["presentation"] = new Dictionary<string, object?> { ["temporary"] = "not_displayed" } },
                },
            });
            pending.Add(batch);
            batch.GetProperty("data").GetProperty("data").GetProperty("createdCount").GetInt32().Should().Be(2);

            JsonElement[] afterBatch = await FiltersAsync(client);
            afterBatch.Should().HaveCount(start.Length + 2);
            JsonElement demolished = afterBatch.Single(f => f.GetProperty("name").GetString() == Name("demolished only")).GetProperty("presentation");
            demolished.GetProperty("new").GetString().Should().Be("not_displayed");
            demolished.GetProperty("existing").GetString().Should().Be("not_displayed");
            demolished.GetProperty("demolished").GetString().Should().Be("by_category");
            demolished.GetProperty("temporary").GetString().Should().Be("not_displayed");
            JsonElement defaults = afterBatch.Single(f => f.GetProperty("name").GetString() == Name("existing")).GetProperty("presentation");
            defaults.GetProperty("new").GetString().Should().Be("by_category");
            defaults.GetProperty("existing").GetString().Should().Be("overridden");

            // 3. A failing operation cancels the whole request and names its index.
            CallToolResult failed = await client.CallToolRoutedAsync("run_write_tool", Gateway("manage_phase_filters", new()
            {
                ["operations"] = new object[]
                {
                    Create(Name("never"), null),
                    new Dictionary<string, object?> { ["op"] = "update", ["name"] = Name("missing"), ["newName"] = Name("x") },
                },
                ["idempotencyKey"] = Key("failed"),
            }), cancellationToken: Ct);
            failed.IsError.Should().BeTrue();
            Text(failed).Should().Contain("Operation 1");
            (await FiltersAsync(client)).Should().HaveCount(start.Length + 2);

            // 4. A change to a filter of the model is restored by undo_action.
            JsonElement changed = await WriteJsonAsync(client, "manage_phase_filters", new()
            {
                ["operations"] = new object[] { new Dictionary<string, object?> { ["op"] = "update", ["name"] = existingName, ["presentation"] = new Dictionary<string, object?> { ["new"] = otherNew } } },
            });
            changed.GetProperty("data").GetProperty("data").GetProperty("updatedCount").GetInt32().Should().Be(1);
            PresentationOf(await FiltersAsync(client), existingName).GetProperty("new").GetString().Should().Be(otherNew);
            _ = await CallJsonAsync(client, "undo_action", new() { ["callId"] = UndoId(changed), ["idempotencyKey"] = Key("undo-change") });
            PresentationOf(await FiltersAsync(client), existingName).GetProperty("new").GetString().Should().Be(existingNew);

            // 5. Undo of the batch removes both filters.
            _ = await CallJsonAsync(client, "undo_action", new() { ["callId"] = UndoId(batch), ["idempotencyKey"] = Key("undo-batch") });
            pending.Clear();
            (await FiltersAsync(client)).Should().HaveCount(start.Length);
        }
        finally
        {
            foreach (JsonElement write in pending)
            {
                _ = await client.CallToolRoutedAsync("undo_action", new Dictionary<string, object?> { ["callId"] = UndoId(write), ["idempotencyKey"] = Key("cleanup") }, cancellationToken: Ct);
            }

            await SaveAsync(dev);
        }
    }

    private static Dictionary<string, object?> Create(string name, Dictionary<string, object?>? presentation)
    {
        var operation = new Dictionary<string, object?> { ["op"] = "create", ["name"] = name };
        if (presentation is not null)
        {
            operation["presentation"] = presentation;
        }

        return operation;
    }

    private static Task<JsonElement> ListAsync(McpClient client) =>
        CallJsonAsync(client, "list_phases", new() { ["includePhaseFilters"] = true, ["includeDesignOptions"] = true });

    private static async Task<JsonElement[]> FiltersAsync(McpClient client) =>
        [.. (await CallJsonAsync(client, "list_phases", new() { ["includePhaseFilters"] = true })).GetProperty("data").GetProperty("phaseFilters").EnumerateArray()];

    private static JsonElement PresentationOf(JsonElement[] filters, string name) =>
        filters.Single(f => f.GetProperty("name").GetString() == name).GetProperty("presentation");
}
