// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Linq;
using System.Reflection;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Parameters;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Parameters;

namespace BIMproxy.Core.Tests;

/// <summary>Tests of <see cref="ParameterDefinitionRules"/> and of the parameter vocabulary: arguments are checked before Revit sees them.</summary>
public sealed class ParameterDefinitionRulesTests
{
    [Fact]
    public void A_name_is_trimmed()
    {
        ParameterDefinitionRules.ValidateName("  Code CCTP ").Should().Be("Code CCTP");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("Code:CCTP")]
    [InlineData("A{B}")]
    [InlineData("A|B")]
    [InlineData("What?")]
    [InlineData("A\\B")]
    [InlineData("A\tB")]
    [InlineData("A\nB")]
    [InlineData("A\rB")]
    [InlineData("A\u0001B")]
    [InlineData("A\u007fB")]
    public void Names_that_are_empty_or_hold_a_forbidden_character_are_refused(string? name)
    {
        BimproxyException error = FluentActions.Invoking(() => ParameterDefinitionRules.ValidateName(name)).Should().Throw<BimproxyException>().Which;

        error.Code.Should().Be(ErrorCodes.InvalidArguments);
        error.Hint.Should().NotBeNullOrEmpty();
    }

    [Theory]
    [InlineData("# This is a Revit shared parameter file.\r\n# Do not edit manually.\r\n*META\tVERSION\tMINVERSION", true)]
    [InlineData("﻿# This is a Revit shared parameter file.", true)]
    [InlineData("*META\tVERSION\tMINVERSION\r\n*GROUP", true)]
    [InlineData("", true)]
    [InlineData("  \r\n", true)]
    [InlineData("just some notes", false)]
    [InlineData("name;value\r\n1;2", false)]
    [InlineData("{\"json\": true}", false)]
    public void An_existing_file_must_be_empty_or_start_with_the_shared_parameter_header(string start, bool expected)
    {
        ParameterDefinitionRules.LooksLikeSharedParameterFile(start).Should().Be(expected);
    }

    [Fact]
    public void A_name_longer_than_250_characters_is_refused()
    {
        Action act = () => ParameterDefinitionRules.ValidateName(new string('a', 251));

        act.Should().Throw<BimproxyException>();
    }

    [Theory]
    [InlineData("Text", "text")]
    [InlineData(" Yes_No ", "yes_no")]
    [InlineData("LENGTH", "length")]
    public void A_data_type_is_matched_without_case(string input, string expected)
    {
        ParameterDefinitionRules.ValidateDataType(input, ParameterVocabulary.DataTypes).Should().Be(expected);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("float")]
    [InlineData("material")]
    public void A_global_parameter_refuses_unknown_and_reference_data_types(string? input)
    {
        BimproxyException error = FluentActions.Invoking(() => ParameterDefinitionRules.ValidateDataType(input, ParameterVocabulary.GlobalDataTypes)).Should().Throw<BimproxyException>().Which;

        error.Hint.Should().Contain("yes_no");
    }

    [Fact]
    public void A_missing_group_gives_the_default_group_and_a_known_group_is_kept()
    {
        ParameterDefinitionRules.ValidateGroup(null).Should().Be(ParameterVocabulary.DefaultGroup);
        ParameterDefinitionRules.ValidateGroup(" Identity_Data ").Should().Be("identity_data");
        FluentActions.Invoking(() => ParameterDefinitionRules.ValidateGroup("nope")).Should().Throw<BimproxyException>();
    }

    [Fact]
    public void Categories_are_deduplicated_and_bounded()
    {
        ParameterDefinitionRules.ValidateCategories(["OST_Walls", " OST_Doors", "ost_walls"]).Should().Equal("OST_Walls", "OST_Doors");

        FluentActions.Invoking(() => ParameterDefinitionRules.ValidateCategories(null)).Should().Throw<BimproxyException>();
        FluentActions.Invoking(() => ParameterDefinitionRules.ValidateCategories([])).Should().Throw<BimproxyException>();
        FluentActions.Invoking(() => ParameterDefinitionRules.ValidateCategories(["OST_Walls", " "])).Should().Throw<BimproxyException>();
        FluentActions.Invoking(() => ParameterDefinitionRules.ValidateCategories(Enumerable.Range(0, 101).Select(i => "OST_" + i).ToList())).Should().Throw<BimproxyException>();
    }

    [Fact]
    public void A_guid_is_parsed_in_any_standard_format_and_an_empty_one_is_refused()
    {
        Guid expected = Guid.Parse("e2a4d1c0-5b7f-4a39-9d6e-0f1c2b3a4d5e");

        ParameterDefinitionRules.ParseGuid("E2A4D1C0-5B7F-4A39-9D6E-0F1C2B3A4D5E").Should().Be(expected);
        ParameterDefinitionRules.ParseGuid("{e2a4d1c0-5b7f-4a39-9d6e-0f1c2b3a4d5e}").Should().Be(expected);
        FluentActions.Invoking(() => ParameterDefinitionRules.ParseGuid("not a guid")).Should().Throw<BimproxyException>();
        FluentActions.Invoking(() => ParameterDefinitionRules.ParseGuid(Guid.Empty.ToString())).Should().Throw<BimproxyException>();
        FluentActions.Invoking(() => ParameterDefinitionRules.ParseGuid(null)).Should().Throw<BimproxyException>();
    }

    [Theory]
    [InlineData("Shared.txt", true)]
    [InlineData("params/Shared.TXT", true)]
    [InlineData("params/Shared.rfa", false)]
    [InlineData("params", false)]
    [InlineData("", false)]
    public void A_shared_parameter_file_is_a_txt_file(string path, bool valid)
    {
        Action act = () => ParameterDefinitionRules.ValidateSharedFilePath(path);

        if (valid)
        {
            act.Should().NotThrow();
        }
        else
        {
            act.Should().Throw<BimproxyException>();
        }
    }

    [Theory]
    [InlineData("Code CCTP", "cctp", true)]
    [InlineData("Code CCTP", "CODE", true)]
    [InlineData("Code CCTP", "xyz", false)]
    public void A_name_filter_ignores_case(string name, string filter, bool expected)
    {
        ParameterDefinitionRules.NameMatches(name, filter).Should().Be(expected);
    }

    [Fact]
    public void The_advertised_enums_match_the_vocabulary()
    {
        AllowedValues(typeof(ManageProjectParametersRequest), nameof(ManageProjectParametersRequest.DataType)).Should().Equal(ParameterVocabulary.DataTypes);
        AllowedValues(typeof(ManageProjectParametersRequest), nameof(ManageProjectParametersRequest.Group)).Should().Equal(ParameterVocabulary.Groups);
        AllowedValues(typeof(ManageSharedParametersRequest), nameof(ManageSharedParametersRequest.DataType)).Should().Equal(ParameterVocabulary.DataTypes);
        AllowedValues(typeof(ManageSharedParametersRequest), nameof(ManageSharedParametersRequest.Group)).Should().Equal(ParameterVocabulary.Groups);
        AllowedValues(typeof(ManageGlobalParametersRequest), nameof(ManageGlobalParametersRequest.DataType)).Should().Equal(ParameterVocabulary.GlobalDataTypes);
    }

    [Fact]
    public void The_parameters_toolset_holds_its_five_tools()
    {
        ToolCatalog.All.Where(t => t.Toolset == Toolsets.Parameters).Select(t => t.Name).Should().BeEquivalentTo(
            "list_parameter_definitions",
            "manage_project_parameters",
            "manage_shared_parameters",
            "manage_global_parameters",
            "apply_parameter_table");
        Toolsets.OptionalNames.Should().Contain(Toolsets.Parameters);
    }

    private static string[] AllowedValues(Type request, string property)
    {
        PropertyInfo info = request.GetProperty(property)!;
        return info.GetCustomAttribute<AllowedStringValuesAttribute>()!.Values.ToArray();
    }
}
