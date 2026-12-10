// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Linq;
using System.Text.Json;
using BIMproxy.Contracts.Tools;
using BIMproxy.Server.Tools;

namespace BIMproxy.Server.Tests;

/// <summary>The five fields that take a geometric reference list a valid, typed schema.</summary>
public sealed class GeometricReferenceSchemaTests
{
    private static JsonElement Schema(string tool) => ToolSchemaBuilder.BuildInputSchema(ToolCatalog.All.Single(d => d.Name == tool));

    private static void IsPointOrReference(JsonElement node)
    {
        JsonElement[] forms = [.. node.GetProperty("anyOf").EnumerateArray()];
        forms.Should().HaveCount(2);
        forms[0].GetProperty("type").GetString().Should().Be("array");
        forms[0].GetProperty("minItems").GetInt32().Should().Be(2);
        forms[0].GetProperty("maxItems").GetInt32().Should().Be(2);
        forms[1].GetProperty("type").GetString().Should().Be("object");
        forms[1].TryGetProperty("properties", out _).Should().BeFalse("the forms are in the description, not in the schema");
        node.GetProperty("description").GetString().Should().MatchRegex("grid|reference");
    }

    [Theory]
    [InlineData("create_room", "point")]
    [InlineData("create_beam", "start")]
    [InlineData("create_beam", "end")]
    [InlineData("place_instance", "point")]
    public void A_single_point_field_accepts_coordinates_or_a_reference(string tool, string field)
    {
        IsPointOrReference(Schema(tool).GetProperty("properties").GetProperty(field));
    }

    [Fact]
    public void The_wall_points_are_a_list_of_coordinates_or_references_and_stay_required()
    {
        JsonElement schema = Schema("create_wall");
        JsonElement points = schema.GetProperty("properties").GetProperty("points");

        points.GetProperty("type").GetString().Should().Be("array");
        IsPointOrReference(points.GetProperty("items").Clone().WithDescription(points.GetProperty("description")));
        schema.GetProperty("required").EnumerateArray().Select(r => r.GetString()).Should().Contain("points");
    }

    [Fact]
    public void No_other_field_changed_type()
    {
        // Only the five fields: the other plan points keep their [x, y] array schema.
        JsonElement position = Schema("create_text_note").GetProperty("properties").GetProperty("position");

        position.GetProperty("type").GetString().Should().Be("array");
        position.TryGetProperty("anyOf", out _).Should().BeFalse();
    }
}

internal static class SchemaElementExtensions
{
    // The description of a list is on the list, the items carry the anyOf: join them to check the words once.
    public static JsonElement WithDescription(this JsonElement items, JsonElement description)
    {
        using JsonDocument doc = JsonDocument.Parse(
            "{\"anyOf\":" + items.GetProperty("anyOf").GetRawText() + ",\"description\":" + description.GetRawText() + "}");
        return doc.RootElement.Clone();
    }
}
