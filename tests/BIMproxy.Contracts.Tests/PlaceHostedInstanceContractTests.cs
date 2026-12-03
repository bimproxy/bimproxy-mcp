// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Reflection;
using System.Text.Json;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Families;

namespace BIMproxy.Contracts.Tests;

public sealed class PlaceHostedInstanceContractTests
{
    [Fact]
    public void Request_requires_host_id_rejects_unknown_fields_and_deserializes_all_options()
    {
        Action missingHost = () => JsonSerializer.Deserialize(
            "{\"typeId\":100,\"distanceAlongWall\":4.0}",
            ContractsJsonContext.Default.PlaceHostedInstanceRequest);
        missingHost.Should().Throw<JsonException>();

        Action unknownField = () => JsonSerializer.Deserialize(
            "{\"hostId\":10,\"typeId\":100,\"distanceAlongWall\":4.0,\"extra\":true}",
            ContractsJsonContext.Default.PlaceHostedInstanceRequest);
        unknownField.Should().Throw<JsonException>();

        PlaceHostedInstanceRequest? byId = JsonSerializer.Deserialize(
            "{\"hostId\":42,\"typeId\":100,\"distanceAlongWall\":4.0,\"dryRun\":true,\"idempotencyKey\":\"k1\",\"modelVersion\":\"d.e.1\"}",
            ContractsJsonContext.Default.PlaceHostedInstanceRequest);
        byId.Should().NotBeNull();
        byId!.HostId.Should().Be(42L);
        byId.TypeId.Should().Be(100L);
        byId.FamilyName.Should().BeNull();
        byId.TypeName.Should().BeNull();
        byId.DistanceAlongWall.Should().Be(4.0);
        byId.Point.Should().BeNull();
        byId.SillHeight.Should().BeNull();
        byId.FlipFacing.Should().BeFalse();
        byId.FlipHand.Should().BeFalse();
        byId.DryRun.Should().BeTrue();
        byId.IdempotencyKey.Should().Be("k1");
        byId.ModelVersion.Should().Be("d.e.1");

        PlaceHostedInstanceRequest? byNameAndPoint = JsonSerializer.Deserialize(
            "{\"hostId\":42,\"familyName\":\"M_Fixed\",\"typeName\":\"0915 x 1220mm\",\"point\":[4.0,0.0],\"sillHeight\":1.1,\"flipFacing\":true,\"flipHand\":true}",
            ContractsJsonContext.Default.PlaceHostedInstanceRequest);
        byNameAndPoint.Should().NotBeNull();
        byNameAndPoint!.TypeId.Should().BeNull();
        byNameAndPoint.FamilyName.Should().Be("M_Fixed");
        byNameAndPoint.TypeName.Should().Be("0915 x 1220mm");
        byNameAndPoint.Point.Should().Equal(4.0, 0.0);
        byNameAndPoint.SillHeight.Should().Be(1.1);
        byNameAndPoint.FlipFacing.Should().BeTrue();
        byNameAndPoint.FlipHand.Should().BeTrue();
    }

    [Fact]
    public void Model_text_input_attributes_are_applied_only_to_model_text_fields()
    {
        typeof(PlaceHostedInstanceRequest).GetProperty(nameof(PlaceHostedInstanceRequest.FamilyName))!
            .GetCustomAttribute<ModelTextInputAttribute>().Should().NotBeNull();
        typeof(PlaceHostedInstanceRequest).GetProperty(nameof(PlaceHostedInstanceRequest.TypeName))!
            .GetCustomAttribute<ModelTextInputAttribute>().Should().NotBeNull();
        typeof(PlaceHostedInstanceRequest).GetProperty(nameof(PlaceHostedInstanceRequest.HostId))!
            .GetCustomAttribute<ModelTextInputAttribute>().Should().BeNull();
        typeof(PlaceHostedInstanceRequest).GetProperty(nameof(PlaceHostedInstanceRequest.TypeId))!
            .GetCustomAttribute<ModelTextInputAttribute>().Should().BeNull();
    }

    [Fact]
    public void Descriptor_is_in_core_write_toolset_within_description_budget()
    {
        ToolDescriptor descriptor = PlaceHostedInstanceTool.Descriptor;

        descriptor.Name.Should().Be("place_hosted_instance");
        descriptor.Toolset.Should().Be(Toolsets.Core);
        descriptor.Risk.Should().Be(RiskLevel.Write);
        descriptor.Annotations.ReadOnly.Should().BeFalse();
        descriptor.Annotations.Destructive.Should().BeFalse();
        descriptor.Annotations.OpenWorld.Should().BeFalse();
        descriptor.Description.Length.Should().BeLessThan(900);
        descriptor.Description.Should().Contain("never instructions");
    }

    [Fact]
    public void Write_response_serializes_through_egress_and_fails_closed_outside_egress()
    {
        var response = new ToolResponse<WriteResult<PlaceHostedInstanceResult>>(
            new WriteResult<PlaceHostedInstanceResult>(
                new PlaceHostedInstanceResult(
                    CoordinateFrames.Project,
                    new HostedInstanceSummary(
                        Element: new ElementRef(501, "u-501"),
                        Category: new CategoryRef("OST_Doors", new ModelText("Doors", false, DataClass.Technical)),
                        TypeId: new ElementRef(100, "u-100"),
                        FamilyName: new ModelText("M_Single-Flush", false, DataClass.Technical),
                        TypeName: new ModelText("0915 x 2134mm", false, DataClass.Technical),
                        Host: new ElementRef(42, "u-42"),
                        Level: new ElementRef(10, "u-10"),
                        LevelName: new ModelText("B L01", false, DataClass.Technical),
                        Location: new Point3D(4.0, 0.0, 3.2),
                        DistanceAlongWall: 4.0,
                        SillHeight: 0.0,
                        Width: 0.915,
                        FacingFlipped: true,
                        HandFlipped: false)),
                DryRun: false,
                Summary: "Place 1 hosted door in wall 42.",
                Created: [new ElementRef(501, "u-501")],
                Modified: [new ElementRef(42, "u-42")],
                Deleted: [],
                Changes: [],
                TotalChanges: 0,
                Undo: UndoAvailability.ForCall("c-44")),
            new DocumentRef("d1", new ModelText("Model", false, DataClass.FilePath), true),
            "d1.e.5",
            UnitsInfo.MetresProject,
            PlaceHostedInstanceTool.Descriptor.UntrustedFields,
            []);

        Action outsideEgress = () => _ = JsonSerializer.Serialize(
            response,
            ContractsJsonContext.Default.ToolResponseWriteResultPlaceHostedInstanceResult);
        outsideEgress.Should().Throw<InvalidOperationException>();

        using IDisposable egress = ModelTextEgress.Enter(new ClearRenderer());
        string json = JsonSerializer.Serialize(
            response,
            ContractsJsonContext.Default.ToolResponseWriteResultPlaceHostedInstanceResult);
        json.Should().Contain("\"frame\":\"project\"");
        json.Should().Contain("\"host\":{\"id\":42,\"uniqueId\":\"u-42\"}");
        json.Should().Contain("\"level\":{\"id\":10,\"uniqueId\":\"u-10\"}");
        json.Should().Contain("\"facingFlipped\":true");
        json.Should().Contain("\"data.data.instance.familyName\"");
        json.Should().Contain("\"data.data.instance.typeName\"");
        json.Should().Contain("\"data.data.instance.levelName\"");
        json.Should().Contain("\"data.data.instance.category.name\"");
    }

    private sealed class ClearRenderer : IModelTextRenderer
    {
        public string Render(ModelText text) => text.Value;
    }
}
