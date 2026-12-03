// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Text.Json;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools.Schedules;
using BIMproxy.Core.Privacy;

namespace BIMproxy.Core.Tests.Privacy;

/// <summary>Verifies that the filter values of <c>edit_schedule</c> go through alias rehydration like headings.</summary>
public sealed class ScheduleFilterAliasRehydrationTests
{
    [Fact]
    public void String_filter_value_is_rehydrated_and_numbers_are_untouched()
    {
        var aliases = new AliasTable();
        string alias = aliases.GetOrAdd("Canary Tower", Aliases.Project);
        var request = new EditScheduleRequest
        {
            ScheduleId = 10,
            Changes =
            [
                new ScheduleChange { Action = "add_filter", Field = "Mark", Operator = "equal", Value = JsonSerializer.SerializeToElement(alias) },
                new ScheduleChange { Action = "add_filter", Field = "Width", Operator = "greater", Value = JsonSerializer.SerializeToElement(1.5) },
            ],
        };

        EditScheduleRequest result = AliasRehydrator.Rehydrate(request, ContractsJsonContext.Default.EditScheduleRequest, PrivacyLevel.Protected, aliases);

        result.Changes[0].Value!.Value.GetString().Should().Be("Canary Tower");
        result.Changes[1].Value!.Value.GetDouble().Should().Be(1.5);
    }
}
