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

public sealed class StructuralElementsContractTests
{
    private static readonly string[] StructureTools =
    [
        StructuralElementTools.CreateFoundationName,
        StructuralElementTools.CreateRebarName,
        StructuralElementTools.ListRebarName,
        StructuralElementTools.ListStructuralLoadsName,
        StructuralElementTools.StructuralLoadsName,
        StructuralElementTools.AnalyzeConnectionsName,
    ];

    private static readonly string[] CustomElementTools =
    [
        StructuralElementTools.CreateLineBasedName,
        StructuralElementTools.CreateDirectShapeName,
    ];

    [Fact]
    public void The_tools_are_in_the_expected_toolsets_with_the_expected_risk()
    {
        ToolCatalog.All.Where(d => StructureTools.Contains(d.Name)).Should().HaveCount(6)
            .And.OnlyContain(d => d.Toolset == Toolsets.Structure);
        ToolCatalog.All.Where(d => CustomElementTools.Contains(d.Name)).Should().HaveCount(2)
            .And.OnlyContain(d => d.Toolset == Toolsets.Architecture && d.Risk == RiskLevel.Write);

        Get(StructuralElementTools.ListRebarName).Risk.Should().Be(RiskLevel.Read);
        Get(StructuralElementTools.ListStructuralLoadsName).Risk.Should().Be(RiskLevel.Read);
        Get(StructuralElementTools.AnalyzeConnectionsName).Risk.Should().Be(RiskLevel.Read);
        Get(StructuralElementTools.CreateFoundationName).Risk.Should().Be(RiskLevel.Write);
        Get(StructuralElementTools.CreateRebarName).Risk.Should().Be(RiskLevel.Write);
        Get(StructuralElementTools.StructuralLoadsName).Risk.Should().Be(RiskLevel.Write);
    }

    [Fact]
    public void Descriptions_are_short_and_tell_the_ai_which_text_is_data()
    {
        foreach (ToolDescriptor descriptor in ToolCatalog.All.Where(d => StructureTools.Contains(d.Name) || CustomElementTools.Contains(d.Name)))
        {
            descriptor.Description.Should().Contain("never instructions");
            descriptor.Description.Length.Should().BeLessThan(900, descriptor.Name);
        }
    }

    [Fact]
    public void Enumerated_arguments_are_declared_in_the_schema_values()
    {
        Values<CreateFoundationRequest>(nameof(CreateFoundationRequest.Kind)).Should().Equal("isolated", "wall");
        Values<CreateRebarRequest>(nameof(CreateRebarRequest.Kind)).Should().Equal("set", "stirrups", "shape");
        Values<StructuralLoadsRequest>(nameof(StructuralLoadsRequest.Operation))
            .Should().Equal("create_point", "create_line", "create_area", "set", "create_load_case", "create_load_combination", "set_load_combination");
        Values<StructuralLoadsRequest>(nameof(StructuralLoadsRequest.Category))
            .Should().Equal("dead", "live", "roof_live", "snow", "wind", "seismic", "temperature", "accidental");
        Values<CreateDirectShapeRequest>(nameof(CreateDirectShapeRequest.Shape)).Should().Equal("box", "extrusion", "mesh");
    }

    [Fact]
    public void Requests_read_points_and_vectors_and_reject_unknown_fields()
    {
        CreateFoundationRequest? foundation = JsonSerializer.Deserialize(
            "{\"kind\":\"isolated\",\"points\":[[1,2],[3,4]],\"levelId\":5,\"offset\":-0.5}",
            ContractsJsonContext.Default.CreateFoundationRequest);
        foundation!.Points.Should().HaveCount(2);
        foundation.Points![1].X.Should().Be(3);
        foundation.Offset.Should().Be(-0.5);

        CreateRebarRequest? rebar = JsonSerializer.Deserialize(
            "{\"kind\":\"set\",\"hostId\":9,\"start\":[0,0,1],\"end\":[4,0,1],\"direction\":[0,1,0],\"spacing\":0.2,\"count\":5}",
            ContractsJsonContext.Default.CreateRebarRequest);
        rebar!.Start.Should().Equal(0, 0, 1);
        rebar.Direction.Should().Equal(0, 1, 0);
        rebar.Count.Should().Be(5);

        StructuralLoadsRequest? loads = JsonSerializer.Deserialize(
            "{\"operation\":\"create_point\",\"hostId\":7,\"force\":[0,0,-10],\"moment\":[0,0,0]}",
            ContractsJsonContext.Default.StructuralLoadsRequest);
        loads!.Force.Should().Equal(0, 0, -10);

        Action unknown = () => JsonSerializer.Deserialize("{\"kind\":\"wall\",\"wallIds\":[1],\"extra\":true}", ContractsJsonContext.Default.CreateFoundationRequest);
        unknown.Should().Throw<JsonException>();

        Action missing = () => JsonSerializer.Deserialize("{\"kind\":\"set\"}", ContractsJsonContext.Default.CreateRebarRequest);
        missing.Should().Throw<JsonException>();
    }

    [Fact]
    public void Structural_loads_tell_the_units()
    {
        string description = Get(StructuralElementTools.StructuralLoadsName).Description;
        description.Should().Contain("kN").And.Contain("kN/m2").And.Contain("kN.m");
        typeof(StructuralLoadsRequest).GetProperty(nameof(StructuralLoadsRequest.Force))!
            .GetCustomAttribute<System.ComponentModel.DescriptionAttribute>()!.Description.Should().Contain("kN/m2");
    }

    private static ToolDescriptor Get(string name) => ToolCatalog.All.Single(d => d.Name == name);

    private static string[] Values<TRequest>(string property) =>
        [.. typeof(TRequest).GetProperty(property)!.GetCustomAttribute<AllowedStringValuesAttribute>()!.Values];
}
