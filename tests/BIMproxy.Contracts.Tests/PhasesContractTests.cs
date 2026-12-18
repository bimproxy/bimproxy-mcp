// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Reflection;
using System.Text.Json;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Phases;

namespace BIMproxy.Contracts.Tests;

public sealed class PhasesContractTests
{
    [Fact]
    public void The_phase_filter_tool_sits_next_to_list_phases_in_the_architecture_toolset()
    {
        ManagePhaseFiltersTool.Descriptor.Toolset.Should().Be(Toolsets.Architecture);
        ManagePhaseFiltersTool.Descriptor.Risk.Should().Be(RiskLevel.Write);
        ListPhasesTool.Descriptor.Toolset.Should().Be(Toolsets.Architecture);
        ToolCatalog.All.Should().Contain([ListPhasesTool.Descriptor, ManagePhaseFiltersTool.Descriptor]);
        ManagePhaseFiltersTool.Descriptor.Description.Should().Contain("never instructions");
    }

    [Fact]
    public void Phase_filter_and_design_option_names_are_technical_like_phase_names()
    {
        ListPhasesTool.Descriptor.ModelFields.Should().Contain(f => f.Path == "data.items[].name" && f.Class == DataClass.Technical);
        ListPhasesTool.Descriptor.ModelFields.Should().Contain(f => f.Path == "data.phaseFilters[].name" && f.Class == DataClass.Technical);
        ListPhasesTool.Descriptor.ModelFields.Should().Contain(f => f.Path == "data.designOptionSets[].name" && f.Class == DataClass.Technical);
        ListPhasesTool.Descriptor.ModelFields.Should().Contain(f => f.Path == "data.designOptionSets[].options[].name" && f.Class == DataClass.Technical);
        ManagePhaseFiltersTool.Descriptor.ModelFields.Should().Contain(f => f.Path == "data.data.operations[].name" && f.Class == DataClass.Technical);
    }

    [Fact]
    public void Names_accept_aliases_and_presentations_are_declared_in_the_schema()
    {
        typeof(PhaseFilterOperation).GetProperty(nameof(PhaseFilterOperation.Name))!.GetCustomAttribute<ModelTextInputAttribute>().Should().NotBeNull();
        typeof(PhaseFilterOperation).GetProperty(nameof(PhaseFilterOperation.NewName))!.GetCustomAttribute<ModelTextInputAttribute>().Should().NotBeNull();
        typeof(PhaseFilterOperation).GetProperty(nameof(PhaseFilterOperation.Op))!.GetCustomAttribute<AllowedStringValuesAttribute>()!.Values
            .Should().Equal("create", "update");
        typeof(PhaseFilterPresentationSpec).GetProperty(nameof(PhaseFilterPresentationSpec.Demolished))!.GetCustomAttribute<AllowedStringValuesAttribute>()!.Values
            .Should().Equal("by_category", "overridden", "not_displayed");
    }

    [Fact]
    public void Requests_read_the_operations_and_reject_unknown_fields()
    {
        ManagePhaseFiltersRequest? request = JsonSerializer.Deserialize(
            "{\"operations\":[{\"op\":\"create\",\"name\":\"Demolition\",\"presentation\":{\"new\":\"not_displayed\",\"demolished\":\"by_category\"}}],\"dryRun\":true}",
            ContractsJsonContext.Default.ManagePhaseFiltersRequest);
        request!.DryRun.Should().BeTrue();
        request.Operations[0].Presentation!.New.Should().Be("not_displayed");
        request.Operations[0].Presentation!.Existing.Should().BeNull();

        Action unknown = () => JsonSerializer.Deserialize("{\"operations\":[{\"op\":\"create\",\"name\":\"x\",\"extra\":1}]}", ContractsJsonContext.Default.ManagePhaseFiltersRequest);
        unknown.Should().Throw<JsonException>();

        ListPhasesRequest? list = JsonSerializer.Deserialize("{\"includePhaseFilters\":true,\"includeDesignOptions\":true}", ContractsJsonContext.Default.ListPhasesRequest);
        list!.IncludePhaseFilters.Should().BeTrue();
        list.IncludeDesignOptions.Should().BeTrue();
    }
}
