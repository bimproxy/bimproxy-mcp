// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Linq;
using System.Reflection;
using System.Text.Json;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools.Elements;

namespace BIMproxy.Contracts.Tests;

public sealed class ModifyElementsCutContractTests
{
    [Fact]
    public void Cut_and_uncut_are_allowed_operations_next_to_join()
    {
        AllowedStringValuesAttribute operations = typeof(ModifyElementsRequest).GetProperty(nameof(ModifyElementsRequest.Operation))!.GetCustomAttribute<AllowedStringValuesAttribute>()!;

        operations.Values.Should().Contain(["join", "unjoin", "switch_join_order", "cut", "uncut"]);
    }

    [Fact]
    public void A_cut_request_reads_the_element_cut_first_then_its_cutters()
    {
        ModifyElementsRequest? request = JsonSerializer.Deserialize("{\"ids\":[12,34,56],\"operation\":\"cut\",\"dryRun\":true}", ContractsJsonContext.Default.ModifyElementsRequest);

        request!.Operation.Should().Be("cut");
        request.Ids.Should().Equal(12, 34, 56);
    }

    [Fact]
    public void The_result_gives_the_volume_of_the_element_cut_before_and_after_and_omits_it_for_other_operations()
    {
        var cut = new ModifyElementsResult("cut", [new ElementRef(12, "u12")], [], new ElementCutVolumes(new ElementRef(12, "u12"), 24.5, 19.25, [34]));
        using JsonDocument withCut = JsonDocument.Parse(JsonSerializer.Serialize(cut, ContractsJsonContext.Default.ModifyElementsResult));
        JsonElement volumes = withCut.RootElement.GetProperty("cut");
        volumes.GetProperty("element").GetProperty("id").GetInt64().Should().Be(12);
        volumes.GetProperty("volumeBeforeM3").GetDouble().Should().Be(24.5);
        volumes.GetProperty("volumeAfterM3").GetDouble().Should().Be(19.25);
        volumes.GetProperty("cutters").EnumerateArray().Select(static c => c.GetInt64()).Should().Equal(34);

        var move = new ModifyElementsResult("move", [new ElementRef(12, "u12")], []);
        JsonSerializer.Serialize(move, ContractsJsonContext.Default.ModifyElementsResult).Should().NotContain("\"cut\"");
    }
}
