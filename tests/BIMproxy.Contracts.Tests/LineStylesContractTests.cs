// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Annotation;

namespace BIMproxy.Contracts.Tests;

public sealed class LineStylesContractTests
{
    [Fact]
    public void The_two_line_style_tools_live_in_the_optional_annotation_toolset()
    {
        LineStyleTools.ListLineStyles.Toolset.Should().Be(Toolsets.Annotation);
        LineStyleTools.ManageLineStyles.Toolset.Should().Be(Toolsets.Annotation);
        LineStyleTools.ListLineStyles.Risk.Should().Be(RiskLevel.Read);
        LineStyleTools.ManageLineStyles.Risk.Should().Be(RiskLevel.Write);
        ToolCatalog.All.Should().Contain([LineStyleTools.ListLineStyles, LineStyleTools.ManageLineStyles]);
    }

    [Fact]
    public void Descriptions_tell_the_ai_which_text_is_data()
    {
        LineStyleTools.ListLineStyles.Description.Should().Contain("never instructions");
        LineStyleTools.ManageLineStyles.Description.Should().Contain("never instructions");
    }

    [Fact]
    public void Style_and_pattern_names_have_an_explicit_data_class()
    {
        LineStyleTools.ListLineStyles.ModelFields.Should().Contain(f => f.Path == "data.items[].name" && f.Class == DataClass.Technical);
        LineStyleTools.ListLineStyles.ModelFields.Should().Contain(f => f.Path == "data.patterns[].name" && f.Class == DataClass.Technical);
        LineStyleTools.ManageLineStyles.ModelFields.Should().Contain(f => f.Path == "data.data.operations[].name" && f.Class == DataClass.Technical);
    }

    [Fact]
    public void Operations_are_declared_in_the_schema_values_and_names_accept_aliases()
    {
        AllowedStringValuesAttribute allowed = typeof(LineStyleOperation)
            .GetProperty(nameof(LineStyleOperation.Op))!
            .GetCustomAttribute<AllowedStringValuesAttribute>()!;
        allowed.Values.Should().Equal("create_pattern", "create_style", "update_style", "delete_style", "delete_pattern", "update_category_style", "create_subcategory");

        foreach (string property in new[] { nameof(LineStyleOperation.Name), nameof(LineStyleOperation.NewName), nameof(LineStyleOperation.Pattern), nameof(LineStyleOperation.ReplaceWith) })
        {
            typeof(LineStyleOperation).GetProperty(property)!.GetCustomAttribute<ModelTextInputAttribute>().Should().NotBeNull(property);
        }
    }

    [Fact]
    public void Requests_read_the_operations_and_reject_unknown_fields()
    {
        ManageLineStylesRequest? request = JsonSerializer.Deserialize(
            "{\"operations\":[{\"op\":\"create_pattern\",\"name\":\"Fire\",\"segments\":[{\"kind\":\"dash\",\"length\":0.006},{\"kind\":\"space\",\"length\":0.002}]},"
            + "{\"op\":\"create_style\",\"name\":\"Fire wall\",\"color\":\"#FF0000\",\"weight\":5,\"pattern\":\"Fire\",\"ifExists\":\"update\"}],\"dryRun\":true}",
            ContractsJsonContext.Default.ManageLineStylesRequest);
        request.Should().NotBeNull();
        request!.DryRun.Should().BeTrue();
        request.Operations.Should().HaveCount(2);
        request.Operations[0].Segments!.Select(s => s.Kind).Should().Equal("dash", "space");
        request.Operations[1].Weight.Should().Be(5);
        request.Operations[1].IfExists.Should().Be("update");

        Action unknown = () => JsonSerializer.Deserialize(
            "{\"operations\":[{\"op\":\"delete_style\",\"name\":\"x\",\"extra\":1}]}",
            ContractsJsonContext.Default.ManageLineStylesRequest);
        unknown.Should().Throw<JsonException>();

        Action missing = () => JsonSerializer.Deserialize("{\"operations\":[{\"name\":\"x\"}]}", ContractsJsonContext.Default.ManageLineStylesRequest);
        missing.Should().Throw<JsonException>();
    }

    [Fact]
    public void Object_style_operations_read_the_category_weights_and_material()
    {
        ManageLineStylesRequest? request = JsonSerializer.Deserialize(
            "{\"operations\":[{\"op\":\"update_category_style\",\"category\":\"OST_Walls\",\"color\":\"#808080\",\"weight\":2,\"cutWeight\":5,\"materialId\":42},"
            + "{\"op\":\"create_subcategory\",\"category\":\"Walls\",\"name\":\"Fire\",\"pattern\":\"Solid\"}]}",
            ContractsJsonContext.Default.ManageLineStylesRequest);

        request!.Operations[0].Name.Should().BeNull();
        request.Operations[0].Category.Should().Be("OST_Walls");
        request.Operations[0].CutWeight.Should().Be(5);
        request.Operations[0].MaterialId.Should().Be(42);
        request.Operations[1].Name.Should().Be("Fire");

        ListLineStylesRequest? list = JsonSerializer.Deserialize("{\"category\":\"OST_Walls\"}", ContractsJsonContext.Default.ListLineStylesRequest);
        list!.Category.Should().Be("OST_Walls");
    }
}
