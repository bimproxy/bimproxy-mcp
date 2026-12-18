// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using BIMproxy.Contracts.Tools.Walls;
using BIMproxy.Server.Tools;

namespace BIMproxy.Server.Tests;

public sealed class ModifyWallSchemaTests
{
    private static readonly string[] NewArguments = ["locationLine", "keepLocationCurve", "attachTop", "attachBase", "detach"];

    [Fact]
    public void The_full_schema_describes_the_location_line_the_attachments_and_detach()
    {
        JsonElement properties = ToolSchemaBuilder.BuildInputSchema(ModifyWallTool.Descriptor).GetProperty("properties");

        properties.GetProperty("locationLine").GetProperty("enum").EnumerateArray().Select(e => e.GetString())
            .Should().BeEquivalentTo(WallLocationLines.All);
        properties.GetProperty("keepLocationCurve").GetProperty("type").GetString().Should().Be("boolean");
        foreach (string name in new[] { "attachTop", "attachBase" })
        {
            JsonElement list = properties.GetProperty(name);
            list.GetProperty("items").GetProperty("type").GetString().Should().Be("integer");
            list.GetProperty("minItems").GetInt32().Should().Be(1);
            list.GetProperty("maxItems").GetInt32().Should().Be(10);
        }

        JsonElement detach = properties.GetProperty("detach");
        detach.GetProperty("type").EnumerateArray().Select(e => e.GetString()).Should().BeEquivalentTo("array", "string");
        detach.GetProperty("items").GetProperty("type").GetString().Should().Be("integer");
        detach.GetProperty("maxItems").GetInt32().Should().Be(WallDetach.MaxIds);
        detach.GetProperty("description").GetString().Should().Contain("all");
    }

    [Fact]
    public void The_new_arguments_stay_out_of_the_listed_schema()
    {
        (_, JsonElement listed, IReadOnlyList<string> omitted) = ToolSchemaBuilder.BuildInputSchemas(ModifyWallTool.Descriptor);

        omitted.Should().Contain(NewArguments);
        foreach (string name in NewArguments)
        {
            listed.GetProperty("properties").TryGetProperty(name, out _).Should().BeFalse(name + " is described by describe_tool only");
        }
    }
}
