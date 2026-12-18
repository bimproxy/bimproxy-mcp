// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Mep;

namespace BIMproxy.Contracts.Tests;

public sealed class MepEditingContractTests
{
    [Fact]
    public void The_editing_tools_are_mep_writes_that_say_names_are_data()
    {
        string[] names = [MepEditingTools.ModifyMepName, MepEditingTools.ManageElectricalName];
        ToolCatalog.All.Where(d => names.Contains(d.Name)).Should().HaveCount(2)
            .And.OnlyContain(d => d.Toolset == Toolsets.Mep && d.Risk == RiskLevel.Write);
        foreach (string name in names)
        {
            ToolCatalog.All.Single(d => d.Name == name).Description.Should().Contain("never instructions");
        }
    }

    [Fact]
    public void Enumerated_arguments_match_the_operation_lists()
    {
        Values<ModifyMepRequest>(nameof(ModifyMepRequest.Operation)).Should().Equal(ModifyMepOperations.All);
        Values<ModifyMepRequest>(nameof(ModifyMepRequest.Group)).Should().Equal(RoutingGroups.All);
        Values<ManageElectricalRequest>(nameof(ManageElectricalRequest.Operation)).Should().Equal(ElectricalOperations.All);
        Values<ManageElectricalRequest>(nameof(ManageElectricalRequest.CircuitType)).Should().Equal(CircuitTypes.All);
        Values<ManageElectricalRequest>(nameof(ManageElectricalRequest.Wiring)).Should().Equal("arc", "chamfer");
    }

    [Fact]
    public void Requests_read_points_buttons_and_reject_unknown_fields()
    {
        ModifyMepRequest? breakRequest = JsonSerializer.Deserialize(
            "{\"operation\":\"break\",\"elementIds\":[12],\"point\":[5,0,3],\"union\":true}",
            ContractsJsonContext.Default.ModifyMepRequest);
        breakRequest!.Point.Should().Equal(5, 0, 3);
        breakRequest.Union.Should().BeTrue();

        ModifyMepRequest? place = JsonSerializer.Deserialize(
            "{\"operation\":\"place_fabrication\",\"serviceId\":3,\"button\":[0,4],\"levelId\":7,\"point\":[0,0,3]}",
            ContractsJsonContext.Default.ModifyMepRequest);
        place!.Button.Should().Equal(0, 4);

        ManageElectricalRequest? wire = JsonSerializer.Deserialize(
            "{\"operation\":\"create_wire\",\"viewId\":9,\"points\":[[1,2],[3,4]],\"startId\":10}",
            ContractsJsonContext.Default.ManageElectricalRequest);
        wire!.Points![1].Should().Equal(3, 4);

        Action unknown = () => JsonSerializer.Deserialize("{\"operation\":\"break\",\"extra\":1}", ContractsJsonContext.Default.ModifyMepRequest);
        unknown.Should().Throw<JsonException>();

        Action missing = () => JsonSerializer.Deserialize("{\"slot\":3}", ContractsJsonContext.Default.ManageElectricalRequest);
        missing.Should().Throw<JsonException>();
    }

    [Fact]
    public void List_mep_systems_takes_a_routing_type()
    {
        ListMepSystemsRequest? request = JsonSerializer.Deserialize("{\"routingTypeId\":44}", ContractsJsonContext.Default.ListMepSystemsRequest);
        request!.RoutingTypeId.Should().Be(44);
    }

    private static string[] Values<TRequest>(string property) =>
        [.. typeof(TRequest).GetProperty(property)!.GetCustomAttribute<AllowedStringValuesAttribute>()!.Values];
}
