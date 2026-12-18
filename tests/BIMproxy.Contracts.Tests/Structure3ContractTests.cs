// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Structural;

namespace BIMproxy.Contracts.Tests;

public sealed class Structure3ContractTests
{
    [Fact]
    public void The_new_tools_are_structure_writes_that_say_names_are_data()
    {
        string[] names = [Structure3Tools.CreateReinforcementName, Structure3Tools.CreateFramingSystemName, Structure3Tools.CreateStructuralJointName];
        ToolCatalog.All.Where(d => names.Contains(d.Name)).Should().HaveCount(3)
            .And.OnlyContain(d => d.Toolset == Toolsets.Structure && d.Risk == RiskLevel.Write);
        foreach (string name in names)
        {
            ToolCatalog.All.Single(d => d.Name == name).Description.Should().Contain("never instructions");
        }
    }

    [Fact]
    public void Enumerated_arguments_are_declared_in_the_schema_values()
    {
        Values<CreateReinforcementRequest>(nameof(CreateReinforcementRequest.Kind)).Should().Equal("area", "path", "fabric");
        Values<CreateFramingSystemRequest>(nameof(CreateFramingSystemRequest.Kind)).Should().Equal("beam_system", "truss");
        Values<CreateStructuralJointRequest>(nameof(CreateStructuralJointRequest.Kind)).Should().Equal("connection", "boundary_conditions", "analytical_properties");
        Values<CreateStructuralJointRequest>(nameof(CreateStructuralJointRequest.Support)).Should().Equal("fixed", "pinned", "roller");
        Values<CreateBeamRequest>(nameof(CreateBeamRequest.Kind)).Should().Equal("beam", "brace");
        Values<StructuralLoadsRequest>(nameof(StructuralLoadsRequest.CombinationType)).Should().Equal("combination", "envelope");
        Values<StructuralLoadsRequest>(nameof(StructuralLoadsRequest.State)).Should().StartWith("ultimate", "serviceability");
    }

    [Fact]
    public void Requests_read_points_components_and_reject_unknown_fields()
    {
        CreateReinforcementRequest? area = JsonSerializer.Deserialize(
            "{\"kind\":\"area\",\"hostId\":3,\"points\":[[0,0,3],[4,0,3],[4,4,3]],\"majorDirection\":[1,0,0]}",
            ContractsJsonContext.Default.CreateReinforcementRequest);
        area!.Points.Should().HaveCount(3);
        area.Points[1].Should().Equal(4, 0, 3);

        CreateFramingSystemRequest? system = JsonSerializer.Deserialize(
            "{\"kind\":\"beam_system\",\"levelId\":5,\"points\":[[0,0],[6,0],[6,4]],\"spacing\":1.5}",
            ContractsJsonContext.Default.CreateFramingSystemRequest);
        system!.Points[1].X.Should().Be(6);

        StructuralLoadsRequest? combination = JsonSerializer.Deserialize(
            "{\"operation\":\"create_load_combination\",\"name\":\"ULS\",\"components\":[{\"id\":301,\"factor\":1.35},{\"id\":302,\"factor\":1.5}]}",
            ContractsJsonContext.Default.StructuralLoadsRequest);
        combination!.Components.Should().HaveCount(2);
        combination.Components![0].Factor.Should().Be(1.35);

        CreateColumnRequest? slanted = JsonSerializer.Deserialize(
            "{\"points\":[[0,0]],\"topPoints\":[[1,0]],\"baseLevelId\":1,\"height\":3}",
            ContractsJsonContext.Default.CreateColumnRequest);
        slanted!.TopPoints![0].Should().Equal(1, 0);

        Action unknown = () => JsonSerializer.Deserialize("{\"kind\":\"truss\",\"levelId\":1,\"points\":[[0,0],[1,0]],\"extra\":true}", ContractsJsonContext.Default.CreateFramingSystemRequest);
        unknown.Should().Throw<JsonException>();

        Action missing = () => JsonSerializer.Deserialize("{\"kind\":\"area\",\"hostId\":3}", ContractsJsonContext.Default.CreateReinforcementRequest);
        missing.Should().Throw<JsonException>();
    }

    private static string[] Values<TRequest>(string property) =>
        [.. typeof(TRequest).GetProperty(property)!.GetCustomAttribute<AllowedStringValuesAttribute>()!.Values];
}
