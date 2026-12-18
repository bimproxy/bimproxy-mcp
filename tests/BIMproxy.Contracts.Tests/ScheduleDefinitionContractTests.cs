// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Schedules;

namespace BIMproxy.Contracts.Tests;

public sealed class ScheduleDefinitionContractTests
{
    [Fact]
    public void The_three_tools_live_in_the_optional_schedules_toolset_with_the_right_risk()
    {
        ToolDescriptor[] tools = ToolCatalog.All
            .Where(d => d.Name is ScheduleDefinitionTools.GetDefinitionName or ScheduleDefinitionTools.EditName or ScheduleDefinitionTools.FindElementsName)
            .ToArray();

        tools.Should().HaveCount(3);
        tools.Should().OnlyContain(t => t.Toolset == Toolsets.Schedules);
        ScheduleDefinitionTools.GetDefinition.Risk.Should().Be(RiskLevel.Read);
        ScheduleDefinitionTools.FindElements.Risk.Should().Be(RiskLevel.Read);
        ScheduleDefinitionTools.Edit.Risk.Should().Be(RiskLevel.Write);
        ScheduleDefinitionTools.Edit.Description.Length.Should().BeLessThan(900);
    }

    [Fact]
    public void Edit_actions_are_declared_in_the_schema_values()
    {
        AllowedStringValuesAttribute allowed = typeof(ScheduleChange)
            .GetProperty(nameof(ScheduleChange.Action))!
            .GetCustomAttribute<AllowedStringValuesAttribute>()!;

        allowed.Values.Should().Equal(
            "add_field",
            "remove_field",
            "update_field",
            "move_field",
            "add_filter",
            "remove_filter",
            "add_sort",
            "remove_sort",
            "set_itemize",
            "set_grand_totals",
            "set_style",
            "add_formula");
    }

    [Fact]
    public void Edit_request_reads_numbers_and_strings_as_filter_values_and_rejects_unknown_fields()
    {
        EditScheduleRequest request = JsonSerializer.Deserialize(
            """
            {"scheduleId":42,"changes":[
              {"action":"add_filter","fieldIndex":0,"operator":"greater","value":0.9},
              {"action":"add_filter","field":"Mark","operator":"equal","value":"D-01"},
              {"action":"add_sort","field":"Level","descending":true}]}
            """,
            ContractsJsonContext.Default.EditScheduleRequest)!;

        request.ScheduleId.Should().Be(42);
        request.Changes.Should().HaveCount(3);
        request.Changes[0].Value!.Value.GetDouble().Should().Be(0.9);
        request.Changes[1].Value!.Value.GetString().Should().Be("D-01");
        request.Changes[2].Descending.Should().BeTrue();

        Action unknown = () => JsonSerializer.Deserialize(
            """{"scheduleId":42,"changes":[{"action":"set_itemize","itemized":true,"bogus":1}]}""",
            ContractsJsonContext.Default.EditScheduleRequest);
        unknown.Should().Throw<JsonException>();
    }
}
