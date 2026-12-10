// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Linq;
using System.Text.Json;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools.Coordination;
using BIMproxy.Contracts.Tools.Documents;
using BIMproxy.Contracts.Tools.Elements;
using BIMproxy.Server.Tools;

namespace BIMproxy.Server.Tests;

/// <summary>Real-world coordinates withheld below the Open privacy level: a withheld value is absent, never zero.</summary>
public sealed class WithheldCoordinatesTests
{
    private static readonly ElementRef Point = new(9, "u-9");

    [Fact]
    public void A_withheld_point_has_no_position_and_no_shared_coordinates_in_the_json()
    {
        var point = new CoordinatePoint(null, null, null, null, Clipped: true, Pinned: false, Point);

        string json = JsonSerializer.Serialize(point, ContractsJsonContext.Default.CoordinatePoint);

        using JsonDocument document = JsonDocument.Parse(json);
        document.RootElement.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo("clipped", "pinned", "element");
    }

    [Fact]
    public void An_open_point_keeps_zero_values_that_are_real()
    {
        var point = new CoordinatePoint([0, 0, 0], 0, 0, 0, Clipped: false, Pinned: true, Point);

        string json = JsonSerializer.Serialize(point, ContractsJsonContext.Default.CoordinatePoint);

        using JsonDocument document = JsonDocument.Parse(json);
        document.RootElement.GetProperty("eastWest").GetDouble().Should().Be(0);
        document.RootElement.GetProperty("position").GetArrayLength().Should().Be(3);
    }

    [Fact]
    public void A_withheld_survey_point_is_absent_from_the_document_coordinates()
    {
        var coordinates = new DocumentCoordinates(new DocumentPoint(0, 0, 10), null, 30, SharedCoordinatesAcquired: true);

        string json = JsonSerializer.Serialize(coordinates, ContractsJsonContext.Default.DocumentCoordinates);

        using JsonDocument document = JsonDocument.Parse(json);
        document.RootElement.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo("projectBasePoint", "angleToTrueNorth", "sharedCoordinatesAcquired");
    }

    [Fact]
    public void The_output_schema_accepts_null_for_the_withheld_values()
    {
        JsonElement schema = ToolSchemaBuilder.BuildOutputSchema(CoordinationTools.GetCoordinates);

        JsonElement point = Resolve(schema, schema.GetProperty("properties").GetProperty("surveyPoint"));
        foreach (string name in new[] { "position", "eastWest", "northSouth", "elevation" })
        {
            AllowsNull(Resolve(schema, point.GetProperty("properties").GetProperty(name))).Should().BeTrue(name + " of a point can be withheld");
        }

        JsonElement location = Resolve(schema, schema.GetProperty("properties").GetProperty("activeLocation"));
        foreach (string name in new[] { "eastWest", "northSouth", "elevation" })
        {
            AllowsNull(Resolve(schema, location.GetProperty("properties").GetProperty(name))).Should().BeTrue(name + " of a location can be withheld");
        }
    }

    private static bool AllowsNull(JsonElement property) =>
        property.TryGetProperty("type", out JsonElement type) && type.ValueKind == JsonValueKind.Array
        && type.EnumerateArray().Any(t => t.GetString() == "null");

    [Fact]
    public void The_warning_and_the_error_codes_are_stable()
    {
        CoordinationTools.WithheldWarningCode.Should().Be("real_world_coordinates_withheld");
        ErrorCodes.WithheldByPrivacy.Should().Be("withheld_by_privacy");
        CoordinationTools.WithheldWarningMessage.Should().Contain("Open");
    }

    [Fact]
    public void The_coordinate_tools_and_the_geometry_tool_state_the_rule_in_their_descriptions()
    {
        CoordinationTools.GetCoordinates.Description.Should().Contain("real_world_coordinates_withheld");
        CoordinationTools.SetCoordinates.Description.Should().Contain("Protected and Strict");
        GetElementGeometryTool.Descriptor.Description.Should().Contain("refused at the Protected and Strict");
    }

    private static JsonElement Resolve(JsonElement root, JsonElement node)
    {
        // The schema may inline a type or point to it with a local $ref.
        if (node.TryGetProperty("$ref", out JsonElement reference))
        {
            string[] path = reference.GetString()!.TrimStart('#', '/').Split('/');
            JsonElement current = root;
            foreach (string part in path)
            {
                current = current.GetProperty(part);
            }

            return current;
        }

        return node;
    }
}
