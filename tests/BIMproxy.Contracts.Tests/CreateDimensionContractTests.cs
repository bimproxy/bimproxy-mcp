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
}
