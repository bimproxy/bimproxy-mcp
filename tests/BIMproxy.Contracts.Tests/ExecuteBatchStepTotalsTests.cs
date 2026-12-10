// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Linq;
using System.Text.Json;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools.Meta;

namespace BIMproxy.Contracts.Tests;

/// <summary>The three optional totals of a batch step.</summary>
public sealed class ExecuteBatchStepTotalsTests
{
    [Fact]
    public void A_step_whose_lists_were_not_cut_serializes_as_before()
    {
        var step = new ExecuteBatchStepResult(1, "create_wall", "s", [new ElementRef(5, "u5")], [], [], 0);

        JsonSerializer.Serialize(step, ContractsJsonContext.Default.ExecuteBatchStepResult)
            .Should().Be("{\"step\":1,\"tool\":\"create_wall\",\"summary\":\"s\",\"created\":[{\"id\":5,\"uniqueId\":\"u5\"}],\"modified\":[],\"deleted\":[],\"changeCount\":0}");
    }

    [Fact]
    public void A_cut_step_list_carries_its_total_and_only_that_one()
    {
        ElementRef[] listed = [.. Enumerable.Range(1, 100).Select(i => new ElementRef(i, "u" + i))];
        var step = new ExecuteBatchStepResult(2, "create_wall", "s", listed, [], [], 0, CreatedTotal: 150);

        string json = JsonSerializer.Serialize(step, ContractsJsonContext.Default.ExecuteBatchStepResult);

        json.Should().EndWith(",\"changeCount\":0,\"createdTotal\":150}");
        json.Should().NotContain("modifiedTotal").And.NotContain("deletedTotal");
    }
}
