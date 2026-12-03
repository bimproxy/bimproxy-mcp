// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using System.Text.Json;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools.Elements;
using BIMproxy.Core.Privacy;

namespace BIMproxy.Core.Tests.Privacy;

/// <summary>Labels of built-in parameters and names of built-in categories are never rewritten by aliases.</summary>
public sealed class RevitUiLabelTests
{
    private static ParameterValue Parameter(string builtIn, string label, DataClass labelClass, string value, DataClass valueClass, string? aliasCategory = null) =>
        new(
            new ParameterRef(builtIn, null, new ModelText(label, false, labelClass)),
            ParameterStorageTypes.Text,
            ParameterData.FromText(new ModelText(value, false, valueClass, aliasCategory)),
            null,
            null,
            IsReadOnly: false,
            IsShared: false,
            IsInstance: true);

    private static JsonElement Render(PrivacyLevel level, params ParameterValue[] parameters)
    {
        var table = new AliasTable();
        _ = table.GetOrAdd("Date de fin", Aliases.Text);
        _ = table.GetOrAdd("Etat du projet", Aliases.Project);
        var response = new ToolResponse<Page<ParameterValue>>(
            new Page<ParameterValue>(parameters, parameters.Length, null),
            new DocumentRef("d1", new ModelText("Model.rvt", false, DataClass.FilePath, Aliases.File), true),
            "d1.e.1",
            UnitsInfo.MetresProject,
            [],
            []);
        ToolCallResult result = new EgressFilter(level, table).Success(response, ContractsJsonContext.Default.ToolResponsePageParameterValue);
        using JsonDocument doc = JsonDocument.Parse(result.Content[0].Text!);
        return doc.RootElement.GetProperty("data").GetProperty("items").Clone();
    }

    [Theory]
    [InlineData(PrivacyLevel.Protected)]
    [InlineData(PrivacyLevel.Strict)]
    public void Built_in_parameter_labels_equal_to_a_sensitive_value_stay_clear_while_values_are_aliased(PrivacyLevel level)
    {
        JsonElement items = Render(
            level,
            Parameter("PROJECT_BASE_END_DATE", "Date de fin du projet", DataClass.RevitUi, "Date de fin", DataClass.ProjectIdentity, Aliases.Text),
            Parameter("PROJECT_STATUS", "Etat du projet", DataClass.RevitUi, "Etat du projet", DataClass.ProjectIdentity, Aliases.Project));

        items[0].GetProperty("parameter").GetProperty("name").GetString().Should().Be("Date de fin du projet");
        items[1].GetProperty("parameter").GetProperty("name").GetString().Should().Be("Etat du projet");
        items[0].GetProperty("value").GetString().Should().Be("TEXT_1");
        items[1].GetProperty("value").GetString().Should().Be("PROJECT_1");
    }

    [Fact]
    public void Shared_and_project_parameter_names_keep_the_technical_class_and_are_still_aliased()
    {
        JsonElement items = Render(
            PrivacyLevel.Protected,
            Parameter("PROJECT_STATUS", "Etat du projet", DataClass.Technical, "x", DataClass.Technical));

        items[0].GetProperty("parameter").GetProperty("name").GetString().Should().Be("PROJECT_1");
    }

    [Theory]
    [InlineData("Walls", "Walls", DataClass.RevitUi)]
    [InlineData("Murs", "Walls", DataClass.Technical)]
    [InlineData("walls", "Walls", DataClass.Technical)]
    [InlineData("Walls", null, DataClass.Technical)]
    [InlineData("", "", DataClass.Technical)]
    public void A_name_is_revit_ui_only_when_it_equals_the_fixed_built_in_label(string name, string? fixedLabel, DataClass expected) =>
        RevitUiText.Classify(name, fixedLabel).Should().Be(expected);

    [Fact]
    public void A_built_in_category_name_equal_to_a_sensitive_value_stays_readable_end_to_end_while_the_value_is_aliased()
    {
        var table = new AliasTable();
        _ = table.GetOrAdd("Murs", Aliases.Project);
        var item = new QueryElementItem(
            new CompactElementRef(1),
            Name: new ModelText("Murs nord", false, DataClass.Technical),
            CategoryId: -2000011);
        var response = new ToolResponse<QueryElementsResult>(
            new QueryElementsResult([item], 1, null, Categories: new Dictionary<string, CategoryRef> { ["-2000011"] = new("OST_Walls", new ModelText("Murs", false, DataClass.RevitUi)) }),
            new DocumentRef("d1", new ModelText("Model.rvt", false, DataClass.FilePath, Aliases.File), true),
            "d1.e.1",
            UnitsInfo.MetresProject,
            [],
            []);

        ToolCallResult result = new EgressFilter(PrivacyLevel.Protected, table).Success(response, ContractsJsonContext.Default.ToolResponseQueryElementsResult);

        using JsonDocument doc = JsonDocument.Parse(result.Content[0].Text!);
        JsonElement first = doc.RootElement.GetProperty("data").GetProperty("items")[0];
        doc.RootElement.GetProperty("data").GetProperty("categories").GetProperty("-2000011").GetProperty("name").GetString().Should().Be("Murs");
        first.GetProperty("name").GetString().Should().Be("PROJECT_1 nord");
    }
}
