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

public sealed class MepToolsContractTests
{
    private static readonly string[] CreationTools =
    [
        MepCreationTools.CreateMepCurveName,
        MepCreationTools.ConnectMepName,
        MepCreationTools.PlaceMepFamilyName,
        MepCreationTools.SetSystemClassificationName,
    ];

    private static readonly string[] AnalysisTools =
    [
        MepAnalysisTools.ListMepSystemsName,
        MepAnalysisTools.AnalyzeMepNetworkName,
        MepAnalysisTools.FindMepIssuesName,
        MepAnalysisTools.GetConnectorsName,
        MepAnalysisTools.GetPanelScheduleName,
    ];

    [Fact]
    public void The_creation_tools_are_writes_and_the_analysis_tools_are_reads_of_the_mep_toolset()
    {
        ToolCatalog.All.Where(d => CreationTools.Contains(d.Name)).Should().HaveCount(4)
            .And.OnlyContain(d => d.Toolset == Toolsets.Mep && d.Risk == RiskLevel.Write);
        ToolCatalog.All.Where(d => AnalysisTools.Contains(d.Name)).Should().HaveCount(5)
            .And.OnlyContain(d => d.Toolset == Toolsets.Mep && d.Risk == RiskLevel.Read);
    }

    [Fact]
    public void Descriptions_are_short_and_tell_the_ai_which_text_is_data()
    {
        foreach (ToolDescriptor descriptor in ToolCatalog.All.Where(d => CreationTools.Contains(d.Name) || AnalysisTools.Contains(d.Name)))
        {
            descriptor.Description.Should().Contain("never instructions");
            descriptor.Description.Length.Should().BeLessThan(900, descriptor.Name);
        }
    }

    [Fact]
    public void Enumerated_arguments_are_declared_in_the_schema_values()
    {
        Values<CreateMepCurveRequest>(nameof(CreateMepCurveRequest.Kind)).Should().Equal("duct", "pipe", "cable_tray", "conduit", "flex_duct", "flex_pipe");
        Values<ConnectMepRequest>(nameof(ConnectMepRequest.Fitting)).Should().Equal("elbow", "tee", "transition", "union");
        Values<SetSystemClassificationRequest>(nameof(SetSystemClassificationRequest.Operation))
            .Should().Equal("set_type", "create_system", "rename", "add_to_system", "remove_from_system");
        Values<ListMepSystemsRequest>(nameof(ListMepSystemsRequest.Domain)).Should().Equal("duct", "piping", "electrical");
    }

    [Fact]
    public void Requests_read_points_as_triples_and_reject_unknown_fields()
    {
        CreateMepCurveRequest? request = JsonSerializer.Deserialize(
            "{\"kind\":\"duct\",\"points\":[[0,0,3],[10,0,3],[10,5,3]],\"levelId\":5,\"width\":0.4,\"height\":0.2,\"fittings\":true}",
            ContractsJsonContext.Default.CreateMepCurveRequest);
        request!.Points.Should().HaveCount(3);
        request.Points[1].Should().Equal(10, 0, 3);
        request.Width.Should().Be(0.4);
        request.Fittings.Should().BeTrue();

        Action unknown = () => JsonSerializer.Deserialize("{\"ids\":[1],\"extra\":true}", ContractsJsonContext.Default.GetConnectorsRequest);
        unknown.Should().Throw<JsonException>();

        Action missing = () => JsonSerializer.Deserialize("{\"kind\":\"duct\"}", ContractsJsonContext.Default.CreateMepCurveRequest);
        missing.Should().Throw<JsonException>();
    }

    private static string[] Values<TRequest>(string property) =>
        [.. typeof(TRequest).GetProperty(property)!.GetCustomAttribute<AllowedStringValuesAttribute>()!.Values];
}
