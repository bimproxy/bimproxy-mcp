// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Text.Json;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools.Annotation;

namespace BIMproxy.Contracts.Tests;

public sealed class CreateDimensionContractTests
{
    [Fact]
    public void Existing_plan_request_still_deserializes_without_the_new_fields()
    {
        CreateDimensionRequest? request = JsonSerializer.Deserialize(
            "{\"viewId\":10,\"ids\":[1,2],\"through\":[5.0,6.0],\"idempotencyKey\":\"k\"}",
            ContractsJsonContext.Default.CreateDimensionRequest);

        request.Should().NotBeNull();
        request!.ViewId.Should().Be(10);
        request.Ids.Should().Equal(1L, 2L);
        request.Through.Should().Be(new PlanPoint(5.0, 6.0));
        request.Kind.Should().BeNull();
        request.Anchor.Should().BeNull();
        request.Elevation.Should().BeNull();
    }

    [Fact]
    public void New_options_deserialize_and_through_is_optional()
    {
        CreateDimensionRequest? section = JsonSerializer.Deserialize(
            "{\"viewId\":10,\"ids\":[1,2,3],\"anchor\":\"edges\",\"elevation\":1.5}",
            ContractsJsonContext.Default.CreateDimensionRequest);
        section!.Through.Should().BeNull();
        section.Anchor.Should().Be("edges");
        section.Elevation.Should().Be(1.5);

        CreateDimensionRequest? radial = JsonSerializer.Deserialize(
            "{\"viewId\":10,\"ids\":[7],\"kind\":\"diameter\"}",
            ContractsJsonContext.Default.CreateDimensionRequest);
        radial!.Kind.Should().Be("diameter");
    }

    [Fact]
    public void Unknown_fields_and_a_missing_view_are_rejected()
    {
        Action unknown = () => JsonSerializer.Deserialize("{\"viewId\":10,\"ids\":[1,2],\"extra\":1}", ContractsJsonContext.Default.CreateDimensionRequest);
        unknown.Should().Throw<JsonException>();

        Action missingView = () => JsonSerializer.Deserialize("{\"ids\":[1,2]}", ContractsJsonContext.Default.CreateDimensionRequest);
        missingView.Should().Throw<JsonException>();
    }

    [Fact]
    public void Angular_arc_length_and_spot_kinds_and_their_options_deserialize()
    {
        CreateDimensionRequest? angular = JsonSerializer.Deserialize(
            "{\"viewId\":10,\"ids\":[1,2],\"kind\":\"angular\",\"through\":[2.0,2.0]}",
            ContractsJsonContext.Default.CreateDimensionRequest);
        angular!.Kind.Should().Be("angular");

        CreateDimensionRequest? spot = JsonSerializer.Deserialize(
            "{\"viewId\":10,\"ids\":[7],\"kind\":\"spot_elevation\",\"through\":[1.0,2.0],\"offset\":[0.5,0.25],\"leader\":true}",
            ContractsJsonContext.Default.CreateDimensionRequest);
        spot!.Offset.Should().Be(new PlanPoint(0.5, 0.25));
        spot.Leader.Should().BeTrue();

        CreateDimensionRequest? arc = JsonSerializer.Deserialize(
            "{\"viewId\":10,\"ids\":[7],\"kind\":\"arc_length\",\"distance\":0.8}",
            ContractsJsonContext.Default.CreateDimensionRequest);
        arc!.Distance.Should().Be(0.8);
    }

    [Fact]
    public void The_kind_values_of_the_schema_list_every_kind()
    {
        var allowed = (BIMproxy.Contracts.Tools.AllowedStringValuesAttribute)typeof(CreateDimensionRequest)
            .GetProperty(nameof(CreateDimensionRequest.Kind))!
            .GetCustomAttributes(typeof(BIMproxy.Contracts.Tools.AllowedStringValuesAttribute), inherit: false)[0];

        allowed.Values.Should().Equal("linear", "radial", "diameter", "angular", "arc_length", "spot_elevation", "spot_coordinate");
    }
}
