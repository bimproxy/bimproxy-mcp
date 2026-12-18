// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Architecture;

namespace BIMproxy.Contracts.Tests;

public sealed class ManageToposolidContractTests
{
    [Fact]
    public void Request_requires_the_operation_rejects_unknown_fields_and_reads_arcs_and_points()
    {
        Action missing = () => JsonSerializer.Deserialize("{}", ContractsJsonContext.Default.ManageToposolidRequest);
        missing.Should().Throw<JsonException>();

        Action unknown = () => JsonSerializer.Deserialize("{\"operation\":\"create\",\"contours\":true}", ContractsJsonContext.Default.ManageToposolidRequest);
        unknown.Should().Throw<JsonException>();

        ManageToposolidRequest? request = JsonSerializer.Deserialize(
            "{\"operation\":\"sub_divide\",\"hostId\":7,\"outline\":[[0,0],[4,0],[4,4]],\"arcs\":[{\"segment\":3,\"through\":[1.5,2.5]}],\"heightOffset\":0.15,\"typeId\":9,\"materialId\":11}",
            ContractsJsonContext.Default.ManageToposolidRequest);
        request!.Operation.Should().Be(ToposolidOperations.SubDivide);
        request.HostId.Should().Be(7);
        request.Outline.Should().HaveCount(3);
        request.Arcs!.Single().Segment.Should().Be(3);
        request.HeightOffset.Should().Be(0.15);
        (request.TypeId, request.MaterialId).Should().Be((9L, 11L));

        ManageToposolidRequest? create = JsonSerializer.Deserialize(
            "{\"operation\":\"create\",\"levelId\":3,\"outline\":[[0,0],[4,0],[4,4]],\"points\":[[0,0,1],[4,0,1.2],[4,4,1.2]]}",
            ContractsJsonContext.Default.ManageToposolidRequest);
        create!.Points.Should().HaveCount(3);
        create.Points![1].Should().Equal(4, 0, 1.2);
    }

    [Fact]
    public void Operations_and_point_count_are_bounded()
    {
        AllowedStringValuesAttribute operations = typeof(ManageToposolidRequest).GetProperty(nameof(ManageToposolidRequest.Operation))!.GetCustomAttribute<AllowedStringValuesAttribute>()!;
        operations.Values.Should().BeEquivalentTo("create", "set_points", "sub_divide");

        ItemCountAttribute count = typeof(ManageToposolidRequest).GetProperty(nameof(ManageToposolidRequest.Points))!.GetCustomAttribute<ItemCountAttribute>()!;
        (count.Minimum, count.Maximum).Should().Be((3, 5000));
    }

    [Fact]
    public void Descriptor_is_a_write_tool_of_the_architecture_toolset_under_budget_with_the_type_name_declared()
    {
        ToolDescriptor descriptor = ToposolidTools.ManageToposolid;

        ToolCatalog.All.Should().Contain(descriptor);
        descriptor.Name.Should().Be("manage_toposolid");
        descriptor.Toolset.Should().Be(Toolsets.Architecture);
        descriptor.Risk.Should().Be(RiskLevel.Write);
        descriptor.ModelFields.Should().Contain(f => f.Path == "data.data.typeName" && f.Class == DataClass.Technical);
        descriptor.Description.Length.Should().BeLessThan(6000);
    }
}
