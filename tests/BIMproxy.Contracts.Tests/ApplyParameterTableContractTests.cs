// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Linq;
using System.Text.Json;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Parameters;

namespace BIMproxy.Contracts.Tests;

public sealed class ApplyParameterTableContractTests
{
    [Fact]
    public void The_descriptor_is_a_write_tool_of_the_optional_parameters_toolset()
    {
        ToolDescriptor descriptor = ApplyParameterTableTool.Descriptor;

        descriptor.Name.Should().Be("apply_parameter_table");
        descriptor.Toolset.Should().Be(Toolsets.Parameters);
        descriptor.Risk.Should().Be(RiskLevel.Write);
        descriptor.Description.Should().Contain("never instructions").And.Contain("dryRun").And.Contain("row index");
        ToolCatalog.All.Should().Contain(descriptor);
        ApplyParameterTableTool.MaxRows.Should().Be(2000);
    }

    [Fact]
    public void A_table_request_and_its_result_round_trip()
    {
        const string json = """
            {
              "rows": [
                { "uniqueId": "a-1", "values": { "Mark": "D-01", "Width": 0.9, "Fire rated": true, "Phase": -1 } },
                { "uniqueId": "a-2", "values": { "Comments": null } }
              ],
              "onError": "abort",
              "dryRun": true
            }
            """;

        ApplyParameterTableRequest request = JsonSerializer.Deserialize(json, ContractsJsonContext.Default.ApplyParameterTableRequest)!;

        request.Rows.Should().HaveCount(2);
        request.Rows[0].Values.Keys.Should().Equal("Mark", "Width", "Fire rated", "Phase");
        request.Rows[0].Values["Width"].GetDouble().Should().Be(0.9);
        request.Rows[1].Values["Comments"].ValueKind.Should().Be(JsonValueKind.Null);
        request.OnError.Should().Be("abort");
        request.DryRun.Should().BeTrue();
        request.Rows.Select(r => r.UniqueId).Should().Equal("a-1", "a-2");

        var result = new ApplyParameterTableResult(2, 1, 1, 0, 3, 2, [], false, [], false);
        string text = JsonSerializer.Serialize(result, ContractsJsonContext.Default.ApplyParameterTableResult);
        JsonSerializer.Deserialize(text, ContractsJsonContext.Default.ApplyParameterTableResult)!.ChangedValueCount.Should().Be(3);
    }
}
