// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Reflection;
using System.Text.Json;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Elements;

namespace BIMproxy.Contracts.Tests;

public sealed class ModifyElementsCoverageContractTests
{
    [Fact]
    public void Radial_curve_join_and_copy_operations_are_allowed()
    {
        AllowedStringValuesAttribute operations = typeof(ModifyElementsRequest).GetProperty(nameof(ModifyElementsRequest.Operation))!.GetCustomAttribute<AllowedStringValuesAttribute>()!;

        operations.Values.Should().Contain(["radial", "set_curve", "wall_join", "copy_to_view", "copy_from_document"]);
    }

    [Fact]
    public void The_arguments_of_the_new_operations_are_read()
    {
        const string Json = "{\"ids\":[7],\"operation\":\"set_curve\",\"curveStart\":[1,2],\"curveEnd\":[3,4],\"wallEnd\":\"both\",\"allowJoin\":false,\"targetViewId\":9,\"sourceDocumentId\":\"d\",\"linkInstanceId\":5,\"alignToId\":6}";

        ModifyElementsRequest request = JsonSerializer.Deserialize(Json, ContractsJsonContext.Default.ModifyElementsRequest)!;

        request.CurveStart.Should().Equal(1, 2);
        request.CurveEnd.Should().Equal(3, 4);
        request.WallEnd.Should().Be("both");
        request.AllowJoin.Should().BeFalse();
        request.TargetViewId.Should().Be(9);
        request.SourceDocumentId.Should().Be("d");
        request.LinkInstanceId.Should().Be(5);
        request.AlignToId.Should().Be(6);
    }

    [Fact]
    public void Wall_end_takes_start_end_or_both()
    {
        AllowedStringValuesAttribute ends = typeof(ModifyElementsRequest).GetProperty(nameof(ModifyElementsRequest.WallEnd))!.GetCustomAttribute<AllowedStringValuesAttribute>()!;

        ends.Values.Should().BeEquivalentTo(["start", "end", "both"]);
    }
}
