// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools.Levels;
using BIMproxy.Contracts.Tools.Links;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Privacy;

namespace BIMproxy.Core.Tests;

public sealed class EgressFilterTests
{
    private const string CanaryProject = "Canary Tower Zürich";
    private const string CanaryFile = "CANARY-CLIENT-SECRET-PROJECT";

    private static ToolResponse<Page<LevelInfo>> Levels(params (string Name, DataClass Class)[] levels) => new(
        new Page<LevelInfo>(levels.Select((l, i) => new LevelInfo(new ElementRef(i + 1, "u" + i), new ModelText(l.Name, false, l.Class), i * 3.2, true)).ToArray(), levels.Length, null),
        new DocumentRef("doc", new ModelText(CanaryFile, false, DataClass.FilePath, Aliases.File), true),
        "doc.e.0",
        UnitsInfo.MetresProject,
        ListLevelsTool.Descriptor.UntrustedFields,
        []);

    private static string Text(ToolCallResult result) => result.Content.Single().Text!;

    [Fact]
    public void Protected_is_stamped_in_the_envelope()
    {
        string json = Text(new EgressFilter(PrivacyLevel.Protected, new AliasTable()).Success(Levels(("L00", DataClass.Technical)), ContractsJsonContext.Default.ToolResponsePageLevelInfo));

        JsonDocument.Parse(json).RootElement.GetProperty("privacy").GetString().Should().Be("protected");
    }

    [Fact]
    public void Identity_values_become_typed_aliases_and_are_propagated_everywhere_whatever_the_order()
    {
        var filter = new EgressFilter(PrivacyLevel.Protected, new AliasTable());

        // The file name (in "document", serialized after "data") also appears inside a technical level name.
        string json = Text(filter.Success(Levels(("Plan " + CanaryFile.ToLowerInvariant() + " L00", DataClass.Technical)), ContractsJsonContext.Default.ToolResponsePageLevelInfo));

        json.Should().NotContainEquivalentOf(CanaryFile);
        json.Should().Contain("\"title\":\"FILE_1\"").And.Contain("\"name\":\"Plan FILE_1 L00\"");
    }

    [Fact]
    public void Aliases_are_stable_across_calls()
    {
        var filter = new EgressFilter(PrivacyLevel.Protected, new AliasTable());

        string first = Text(filter.Success(Levels(), ContractsJsonContext.Default.ToolResponsePageLevelInfo));
        string second = Text(filter.Success(Levels(), ContractsJsonContext.Default.ToolResponsePageLevelInfo));

        first.Should().Be(second);
    }

    [Fact]
    public void Propagation_ignores_case_and_accents()
    {
        var aliases = new AliasTable();
        aliases.GetOrAdd(CanaryProject, Aliases.Project);
        var filter = new EgressFilter(PrivacyLevel.Protected, aliases);

        string json = Text(filter.Success(Levels(("niveau CANARY TOWER ZURICH r1", DataClass.Technical)), ContractsJsonContext.Default.ToolResponsePageLevelInfo));

        json.Should().Contain("niveau PROJECT_1 r1");
    }

    [Fact]
    public void Real_texts_that_look_like_aliases_are_aliased_too_so_rewriting_is_unambiguous()
    {
        var aliases = new AliasTable();
        var filter = new EgressFilter(PrivacyLevel.Protected, aliases);

        string json = Text(filter.Success(Levels(("Zone PERSON_1 east", DataClass.Technical)), ContractsJsonContext.Default.ToolResponsePageLevelInfo));

        json.Should().Contain("Zone TEXT_1 east").And.NotContain("PERSON_1");
        aliases.Rehydrate("Zone TEXT_1 east").Should().Be("Zone PERSON_1 east");
    }

    [Fact]
    public void Free_text_is_fully_masked_in_strict_with_class_and_length()
    {
        var filter = new EgressFilter(PrivacyLevel.Strict, new AliasTable());

        string json = Text(filter.Success(Levels(("Call Mr Smith at 06 12 34 56 78", DataClass.FreeText)), ContractsJsonContext.Default.ToolResponsePageLevelInfo));

        json.Should().Contain("[MASKED:FreeText:31]").And.NotContain("Smith");
    }

    [Fact]
    public void Open_level_sends_clear_values()
    {
        string json = Text(new EgressFilter(PrivacyLevel.Open, new AliasTable()).Success(Levels(("L00", DataClass.Technical)), ContractsJsonContext.Default.ToolResponsePageLevelInfo));

        json.Should().Contain(CanaryFile).And.Contain("\"privacy\":\"open\"");
    }

    [Fact]
    public void Error_details_and_messages_are_filtered()
    {
        var aliases = new AliasTable();
        aliases.GetOrAdd(CanaryProject, Aliases.Project);
        var filter = new EgressFilter(PrivacyLevel.Protected, aliases);
        var details = new Dictionary<string, ModelText>(StringComparer.Ordinal) { ["type"] = new ModelText("Wall " + CanaryProject, false, DataClass.Technical) };

        string json = Text(filter.Failure(new BimproxyException(ErrorCodes.InvalidArguments, "Bad " + CanaryProject, "Retry", details), "c1"));

        json.Should().NotContain("Canary").And.Contain("Wall PROJECT_1").And.Contain("Bad PROJECT_1");
    }

    [Fact]
    public void Internal_errors_never_expose_exception_details()
    {
        string text = Text(EgressFilter.ForServer().InternalError("call-2"));

        text.Should().Contain("internal_error").And.NotContain("Exception");
    }

    [Fact]
    public void Model_text_cannot_be_serialized_outside_the_egress_filter()
    {
        Action act = () => JsonSerializer.Serialize(new DocumentRef("d", new ModelText(CanaryFile, false, DataClass.FilePath), true), ContractsJsonContext.Default.DocumentRef);

        act.Should().Throw<InvalidOperationException>().WithMessage("*egress filter*");
    }

    [Fact]
    public void Model_text_never_leaks_through_string_formatting()
    {
        $"{new ModelText(CanaryFile, false, DataClass.FilePath)}".Should().NotContain(CanaryFile);
    }

    [Fact]
    public void Rehydrate_restores_values_inside_text_and_refuses_invented_aliases()
    {
        var aliases = new AliasTable();
        string project = aliases.GetOrAdd(CanaryProject, Aliases.Project);

        aliases.Rehydrate("Projet " + project + " - Phase 2").Should().Be("Projet " + CanaryProject + " - Phase 2");
        Action act = () => aliases.Rehydrate("Projet PROJECT_9");
        act.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.UnknownAlias);
    }

    [Fact]
    public void Same_value_with_different_case_or_accents_gets_the_same_alias()
    {
        var aliases = new AliasTable();

        aliases.GetOrAdd("Société Générale", Aliases.Company).Should().Be(aliases.GetOrAdd("SOCIETE GENERALE", Aliases.Company));
    }

    [Fact]
    public void Link_names_are_aliased_as_file_and_never_leak_file_extensions_in_protected_mode()
    {
        var filter = new EgressFilter(PrivacyLevel.Protected, new AliasTable());
        var response = new ToolResponse<Page<LinkInfo>>(
            new Page<LinkInfo>(
                [
                    new LinkInfo(
                        Kind: LinkKinds.Revit,
                        Instance: new ElementRef(901, "u-901"),
                        Name: new ModelText("Canary-Structure.rvt", false, DataClass.FilePath, Aliases.File),
                        Type: new ElementRef(900, "u-900"),
                        LoadState: "loaded",
                        IsNested: false,
                        Transform: new LinkTransform([10, 5, 2], [1, 0, 0], [0, 1, 0], [0, 0, 1]),
                        SharedPositioning: false),
                ],
                1,
                null),
            new DocumentRef("doc", new ModelText(CanaryFile, false, DataClass.FilePath, Aliases.File), true),
            "doc.e.1",
            UnitsInfo.MetresProject,
            ListLinksTool.Descriptor.UntrustedFields,
            []);

        string json = Text(filter.Success(response, ContractsJsonContext.Default.ToolResponsePageLinkInfo));

        json.Should().NotContainEquivalentOf(".rvt");
        json.Should().NotContainEquivalentOf("Canary-Structure");
        json.Should().NotContainEquivalentOf(CanaryFile);
        using JsonDocument parsed = JsonDocument.Parse(json);
        string linkName = parsed.RootElement.GetProperty("data").GetProperty("items")[0].GetProperty("name").GetString()!;
        linkName.Should().MatchRegex("^FILE_[0-9]+$");
    }

    [Fact]
    public void Parameter_text_value_is_propagated_in_protected_and_masked_in_strict()
    {
        var aliases = new AliasTable();
        _ = aliases.GetOrAdd(CanaryProject, Aliases.Project);

        var response = new ToolResponse<Page<ParameterValue>>(
            new Page<ParameterValue>(
                [
                    new ParameterValue(
                        new ParameterRef("ALL_MODEL_INSTANCE_COMMENTS", null, new ModelText("Comments", false, DataClass.Technical)),
                        ParameterStorageTypes.Text,
                        ParameterData.FromText(new ModelText("Note for " + CanaryProject, false, DataClass.FreeText)),
                        null,
                        null,
                        false,
                        false,
                        true),
                ],
                1,
                null),
            new DocumentRef("d1", new ModelText("Model.rvt", false, DataClass.FilePath, Aliases.File), true),
            "d1.e.1",
            UnitsInfo.MetresProject,
            ["document.title", "data.items[].parameter.name", "data.items[].value", "data.items[].displayValue"],
            []);

        string protectedJson = new EgressFilter(PrivacyLevel.Protected, aliases)
            .Success(response, ContractsJsonContext.Default.ToolResponsePageParameterValue)
            .Content[0].Text!;
        protectedJson.Should().NotContain(CanaryProject).And.Contain("Note for PROJECT_1");

        string strictJson = new EgressFilter(PrivacyLevel.Strict, aliases)
            .Success(response, ContractsJsonContext.Default.ToolResponsePageParameterValue)
            .Content[0].Text!;
        strictJson.Should().NotContain(CanaryProject).And.Contain("[MASKED:FreeText:");
    }

    [Fact]
    public void Parameter_display_value_takes_the_class_of_the_value_in_protected_and_strict()
    {
        var aliases = new AliasTable();
        _ = aliases.GetOrAdd(CanaryProject, Aliases.Project);

        // Same text in the value and in the display value: both are free text and must be treated alike.
        var response = new ToolResponse<Page<ParameterValue>>(
            new Page<ParameterValue>(
                [
                    new ParameterValue(
                        new ParameterRef("ALL_MODEL_INSTANCE_COMMENTS", null, new ModelText("Comments", false, DataClass.Technical)),
                        ParameterStorageTypes.Text,
                        ParameterData.FromText(new ModelText("Note for " + CanaryProject, false, DataClass.FreeText)),
                        null,
                        new ModelText("Display for " + CanaryProject, false, DataClass.FreeText),
                        false,
                        false,
                        true),
                ],
                1,
                null),
            new DocumentRef("d1", new ModelText("Model.rvt", false, DataClass.FilePath, Aliases.File), true),
            "d1.e.1",
            UnitsInfo.MetresProject,
            ["document.title", "data.items[].parameter.name", "data.items[].value", "data.items[].displayValue"],
            []);

        string protectedJson = new EgressFilter(PrivacyLevel.Protected, aliases)
            .Success(response, ContractsJsonContext.Default.ToolResponsePageParameterValue)
            .Content[0].Text!;
        protectedJson.Should().NotContain(CanaryProject)
            .And.Contain("\"value\":\"Note for PROJECT_1\"")
            .And.Contain("\"displayValue\":\"Display for PROJECT_1\"");

        string strictJson = new EgressFilter(PrivacyLevel.Strict, aliases)
            .Success(response, ContractsJsonContext.Default.ToolResponsePageParameterValue)
            .Content[0].Text!;
        strictJson.Should().NotContain(CanaryProject).And.NotContain("Display for").And.NotContain("Note for");
        strictJson.Split(["[MASKED:FreeText:"], StringSplitOptions.None).Should().HaveCountGreaterThanOrEqualTo(3);
    }

    [Fact]
    public void Display_value_of_a_parameter_is_declared_free_text_like_its_value()
    {
        string[][] declared =
        [
            ["get_parameters", "data.items[].value", "data.items[].displayValue"],
            ["query_elements", "data.items[].parameters[].value", "data.items[].parameters[].displayValue"],
            ["list_sheets", "data.items[].titleBlock.titleBlockParameters[].value", "data.items[].titleBlock.titleBlockParameters[].displayValue"],
            ["list_sheets", "data.items[].titleBlock.sheetParameters[].value", "data.items[].titleBlock.sheetParameters[].displayValue"],
        ];
        foreach (string[] entry in declared)
        {
            ToolDescriptor descriptor = ToolCatalog.All.Single(d => d.Name == entry[0]);
            DataClass valueClass = descriptor.ModelFields.Single(f => f.Path == entry[1]).Class;
            descriptor.ModelFields.Single(f => f.Path == entry[2]).Class.Should().Be(valueClass, entry[2]);
            valueClass.Should().Be(DataClass.FreeText);
        }
    }

    [Theory]
    [InlineData("OST_Levels", "Niveau 1", true)]
    [InlineData("OST_Phases", "Existant", true)]
    [InlineData("OST_Rooms", "Bureau Dupont", false)]
    [InlineData("OST_Areas", "Zone Dupont", false)]
    [InlineData("OST_MEPSpaces", "Local Dupont", false)]
    public void Display_value_of_an_element_reference_takes_the_class_of_the_name_of_that_element_at_strict(string builtInCategory, string name, bool shownAtStrict)
    {
        var aliases = new AliasTable();
        var response = new ToolResponse<Page<ParameterValue>>(
            new Page<ParameterValue>(
                [
                    new ParameterValue(
                        new ParameterRef("ROOM_LEVEL_ID", null, new ModelText("Level", false, DataClass.Technical)),
                        ParameterStorageTypes.ElementId,
                        ParameterData.FromElement(new ElementRef(311, "u-311")),
                        null,
                        new ModelText(name, false, ElementNameClass.For(builtInCategory)),
                        false,
                        false,
                        true),
                ],
                1,
                null),
            new DocumentRef("d1", new ModelText("Model.rvt", false, DataClass.FilePath, Aliases.File), true),
            "d1.e.1",
            UnitsInfo.MetresProject,
            ["document.title", "data.items[].parameter.name", "data.items[].value", "data.items[].displayValue"],
            []);

        string strictJson = new EgressFilter(PrivacyLevel.Strict, aliases)
            .Success(response, ContractsJsonContext.Default.ToolResponsePageParameterValue)
            .Content[0].Text!;
        if (shownAtStrict)
        {
            strictJson.Should().Contain("\"displayValue\":\"" + name + "\"");
        }
        else
        {
            strictJson.Should().NotContain(name).And.Contain("[MASKED:FreeText:");
        }
    }
}
