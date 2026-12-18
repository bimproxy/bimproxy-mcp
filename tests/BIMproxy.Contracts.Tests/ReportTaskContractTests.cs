// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Linq;
using System.Text.Json;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Qa;

namespace BIMproxy.Contracts.Tests;

public sealed class ReportTaskContractTests
{
    [Fact]
    public void The_tool_is_a_view_tool_of_the_qa_toolset_under_the_size_budget()
    {
        ToolDescriptor descriptor = ReportTaskTool.Descriptor;

        descriptor.Name.Should().Be("report_task");
        descriptor.Toolset.Should().Be(Toolsets.Qa);
        descriptor.Risk.Should().Be(RiskLevel.View);
        descriptor.Description.Length.Should().BeLessThan(6000);
        ToolCatalog.All.Should().Contain(descriptor);
    }

    [Fact]
    public void The_request_needs_a_task_title_outcome_and_summary()
    {
        ReportTaskRequest? request = JsonSerializer.Deserialize(
            "{\"taskId\":\"t1\",\"title\":\"T\",\"outcome\":\"completed\",\"summary\":\"S\",\"body\":\"[a](element:1)\"}",
            ContractsJsonContext.Default.ReportTaskRequest);

        request!.TaskId.Should().Be("t1");
        request.Body.Should().Be("[a](element:1)");
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize("{\"taskId\":\"t1\"}", ContractsJsonContext.Default.ReportTaskRequest));
    }

    [Fact]
    public void The_result_holds_only_an_id_and_numbers()
    {
        string json = JsonSerializer.Serialize(new ReportTaskResult("rpt-1", [5, 6], 2), ContractsJsonContext.Default.ReportTaskResult);

        json.Should().Be("{\"reportId\":\"rpt-1\",\"unresolved\":[5,6],\"unresolvedCount\":2}");
        typeof(ReportTaskResult).GetProperties().Select(p => p.PropertyType).Should().NotContain(typeof(string[])).And.NotContain(t => t == typeof(Contracts.Model.ModelText));
    }

    [Fact]
    public void The_outcome_is_an_enumeration_in_the_schema_attributes()
    {
        var allowed = (AllowedStringValuesAttribute)typeof(ReportTaskRequest).GetProperty(nameof(ReportTaskRequest.Outcome))!
            .GetCustomAttributes(typeof(AllowedStringValuesAttribute), true).Single();

        allowed.Values.Should().Equal("completed", "failed", "cancelled");
    }
}
