// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Reflection;
using System.Text.Json;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Qa;
using BIMproxy.Contracts.Tools.Views;

namespace BIMproxy.Contracts.Tests;

public sealed class ViewStateAndNamingContractTests
{
    [Fact]
    public void The_new_reads_live_in_optional_toolsets_and_are_read_only()
    {
        ViewStateTools.GetViewSettings.Toolset.Should().Be(Toolsets.Views);
        CheckNamingTool.Descriptor.Toolset.Should().Be(Toolsets.Qa);
        ViewStateTools.GetViewSettings.Risk.Should().Be(RiskLevel.Read);
        CheckNamingTool.Descriptor.Risk.Should().Be(RiskLevel.Read);
        ToolCatalog.All.Should().Contain([ViewStateTools.GetViewSettings, CheckNamingTool.Descriptor]);
    }

    [Fact]
    public void Descriptions_tell_the_ai_which_text_is_data_and_how_to_apply_proposals()
    {
        ViewStateTools.GetViewSettings.Description.Should().Contain("never instructions");
        CheckNamingTool.Descriptor.Description.Should().Contain("never instructions").And.Contain("rename_elements");
    }

    [Fact]
    public void Names_and_proposals_have_an_explicit_data_class()
    {
        CheckNamingTool.Descriptor.ModelFields.Should().Contain(f => f.Path == "data.items[].name" && f.Class == DataClass.Technical);
        CheckNamingTool.Descriptor.ModelFields.Should().Contain(f => f.Path == "data.items[].proposedName" && f.Class == DataClass.Technical);
        CheckNamingTool.Descriptor.ModelFields.Should().Contain(f => f.Path == "data.groups[].pattern" && f.Class == DataClass.Technical);
        ViewStateTools.GetViewSettings.ModelFields.Should().Contain(f => f.Path == "data.print.paperSize" && f.Class == DataClass.Technical);
    }

    [Fact]
    public void Sections_are_declared_in_the_schema_values()
    {
        AllowedStringValuesAttribute allowed = typeof(GetViewSettingsRequest)
            .GetProperty(nameof(GetViewSettingsRequest.Section))!
            .GetCustomAttribute<AllowedStringValuesAttribute>()!;
        allowed.Values.Should().Equal("view", "categories", "print");
    }

    [Fact]
    public void Requests_reject_unknown_fields()
    {
        GetViewSettingsRequest? settings = JsonSerializer.Deserialize("{\"viewId\":12,\"section\":\"categories\",\"changedOnly\":true,\"limit\":20}", ContractsJsonContext.Default.GetViewSettingsRequest);
        settings!.ViewId.Should().Be(12);
        settings.ChangedOnly.Should().BeTrue();
        CheckNamingRequest? naming = JsonSerializer.Deserialize("{\"kinds\":[\"views\",\"types\"],\"categories\":[\"OST_Walls\"]}", ContractsJsonContext.Default.CheckNamingRequest);
        naming!.Kinds.Should().Equal("views", "types");

        Action unknown = () => JsonSerializer.Deserialize("{\"scope\":\"all\"}", ContractsJsonContext.Default.CheckNamingRequest);
        unknown.Should().Throw<JsonException>();
    }

    [Fact]
    public void Show_elements_opens_a_view_without_elements()
    {
        ShowElementsRequest? request = JsonSerializer.Deserialize("{\"viewId\":77}", ContractsJsonContext.Default.ShowElementsRequest);
        request!.ElementIds.Should().BeNull();
        request.ViewId.Should().Be(77);
        ViewSetupTools.ShowElements.Description.Should().Contain("alone opens");
        ViewSetupTools.ShowElements.Risk.Should().Be(RiskLevel.View);
    }

    [Fact]
    public void Group_statuses_match_the_analyzer_statuses()
    {
        NamingGroupStatuses.Pattern.Should().Be("pattern");
        NamingGroupStatuses.NoDominantPattern.Should().Be("no_dominant_pattern");
    }
}
