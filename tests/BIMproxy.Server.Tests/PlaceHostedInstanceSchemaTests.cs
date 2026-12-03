// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Linq;
using System.Text.Json;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Families;
using BIMproxy.Server.Tools;
using ModelContextProtocol.Protocol;

namespace BIMproxy.Server.Tests;

public sealed class PlaceHostedInstanceSchemaTests
{
    [Fact]
    public void Place_hosted_instance_declares_strict_schema_and_descriptions()
    {
        var catalog = new McpToolCatalog();
        Tool tool = catalog.Tools.Single(t => t.Name == PlaceHostedInstanceTool.Name);
        JsonElement schema = tool.InputSchema;

        schema.GetProperty("type").GetString().Should().Be("object");
        schema.GetProperty("additionalProperties").GetBoolean().Should().BeFalse();
        schema.GetProperty("required").EnumerateArray().Select(e => e.GetString())
            .Should().ContainSingle().Which.Should().Be("hostId");

        JsonElement properties = schema.GetProperty("properties");
        foreach (string expected in new[]
        {
            "hostId",
            "typeId",
            "familyName",
            "typeName",
            "distanceAlongWall",
            "point",
            "sillHeight",
            "flipFacing",
            "flipHand",
            "dryRun",
            "modelVersion",
            "idempotencyKey",
            "confirm",
        })
        {
            properties.TryGetProperty(expected, out JsonElement propSchema).Should().BeTrue("property '{0}' must be in schema", expected);
            propSchema.TryGetProperty("description", out JsonElement desc).Should().BeTrue("property '{0}' needs a description", expected);
            desc.GetString().Should().NotBeNullOrWhiteSpace();
        }

        tool.Description.Should().NotBeNull();
        tool.Description!.Length.Should().BeLessThan(900);
        ToolCatalog.All.Single(d => d.Name == PlaceHostedInstanceTool.Name).Toolset.Should().Be(Toolsets.Core);
    }
}
