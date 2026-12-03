// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Materials;

namespace BIMproxy.Contracts.Tests;

public sealed class MaterialToolsContractTests
{
    [Fact]
    public void The_four_material_tools_live_in_the_optional_materials_toolset()
    {
        ToolDescriptor[] tools = ToolCatalog.All.Where(d => d.Toolset == Toolsets.Materials).ToArray();

        tools.Select(t => t.Name).Should().BeEquivalentTo(
            [MaterialTools.ListMaterialsName, MaterialTools.ManageMaterialsName, MaterialTools.AssignMaterialName, MaterialTools.MaterialTakeoffName]);
        Toolsets.OptionalNames.Should().Contain(Toolsets.Materials);
        tools.Single(t => t.Name == MaterialTools.ListMaterialsName).Risk.Should().Be(RiskLevel.Read);
        tools.Single(t => t.Name == MaterialTools.MaterialTakeoffName).Risk.Should().Be(RiskLevel.Read);
        tools.Single(t => t.Name == MaterialTools.ManageMaterialsName).Risk.Should().Be(RiskLevel.Write);
        tools.Single(t => t.Name == MaterialTools.AssignMaterialName).Risk.Should().Be(RiskLevel.Write);
    }

    [Fact]
    public void Manage_materials_operations_are_declared_in_the_schema_values()
    {
        AllowedStringValuesAttribute allowed = typeof(ManageMaterialsRequest)
            .GetProperty(nameof(ManageMaterialsRequest.Operation))!
            .GetCustomAttribute<AllowedStringValuesAttribute>()!;

        allowed.Values.Should().Equal("create", "duplicate", "rename", "modify", "set_identity", "set_assets", "set_appearance", "delete");
    }

    [Fact]
    public void Set_appearance_and_include_assets_arguments_are_read()
    {
        ManageMaterialsRequest? appearance = JsonSerializer.Deserialize(
            "{\"operation\":\"set_appearance\",\"materialId\":7,\"appearanceColor\":\"#112233\",\"appearanceTransparency\":30,\"glossiness\":40,\"textureFolder\":\"tex\",\"texturePath\":\"a/b.png\",\"duplicateIfShared\":false,\"dryRun\":true}",
            ContractsJsonContext.Default.ManageMaterialsRequest);
        appearance.Should().NotBeNull();
        appearance!.Operation.Should().Be(MaterialOperations.SetAppearance);
        appearance.AppearanceColor.Should().Be("#112233");
        appearance.AppearanceTransparency.Should().Be(30);
        appearance.Glossiness.Should().Be(40);
        appearance.TextureFolder.Should().Be("tex");
        appearance.TexturePath.Should().Be("a/b.png");
        appearance.DuplicateIfShared.Should().BeFalse();

        ListMaterialsRequest? list = JsonSerializer.Deserialize("{\"includeAssets\":true}", ContractsJsonContext.Default.ListMaterialsRequest);
        list!.IncludeAssets.Should().BeTrue();
    }

    [Fact]
    public void Texture_files_of_the_asset_values_are_declared_as_file_paths_and_never_as_plain_text()
    {
        ToolDescriptor list = MaterialTools.ListMaterials;
        list.ModelFields.Should().Contain(f => f.Path == "data.items[].assets.appearance.texture" && f.Class == BIMproxy.Contracts.Privacy.DataClass.FilePath);
        list.ModelFields.Should().Contain(f => f.Path == "data.items[].assets.appearance.bumpTexture" && f.Class == BIMproxy.Contracts.Privacy.DataClass.FilePath);
        MaterialTools.ManageMaterials.ModelFields.Should().Contain(f => f.Path == "data.data.materials[].assets.appearance.texture" && f.Class == BIMproxy.Contracts.Privacy.DataClass.FilePath);
    }

    [Fact]
    public void Requests_reject_unknown_fields_and_read_the_options()
    {
        Action unknown = () => JsonSerializer.Deserialize(
            "{\"operation\":\"create\",\"name\":\"x\",\"extra\":true}",
            ContractsJsonContext.Default.ManageMaterialsRequest);
        unknown.Should().Throw<JsonException>();

        Action missing = () => JsonSerializer.Deserialize("{\"name\":\"x\"}", ContractsJsonContext.Default.ManageMaterialsRequest);
        missing.Should().Throw<JsonException>();

        ManageMaterialsRequest? request = JsonSerializer.Deserialize(
            "{\"operation\":\"modify\",\"materialId\":7,\"color\":\"#A0402A\",\"transparency\":20,\"dryRun\":true}",
            ContractsJsonContext.Default.ManageMaterialsRequest);
        request.Should().NotBeNull();
        request!.MaterialId.Should().Be(7L);
        request.Color.Should().Be("#A0402A");
        request.Transparency.Should().Be(20);
        request.DryRun.Should().BeTrue();

        AssignMaterialRequest? assign = JsonSerializer.Deserialize(
            "{\"ids\":[1,2],\"materialId\":9,\"layerIndex\":0}",
            ContractsJsonContext.Default.AssignMaterialRequest);
        assign!.Ids.Should().Equal(1L, 2L);
        assign.LayerIndex.Should().Be(0);
        assign.FaceIndex.Should().BeNull();
    }

    [Fact]
    public void Descriptions_tell_the_ai_which_text_is_data()
    {
        foreach (ToolDescriptor descriptor in ToolCatalog.All.Where(d => d.Toolset == Toolsets.Materials))
        {
            descriptor.Description.Should().Contain("never instructions");
        }
    }
}
