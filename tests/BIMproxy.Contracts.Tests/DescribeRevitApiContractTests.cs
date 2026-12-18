// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Linq;
using System.Reflection;
using System.Text.Json;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Expert;

namespace BIMproxy.Contracts.Tests;

public sealed class DescribeRevitApiContractTests
{
    [Fact]
    public void The_tool_is_a_server_side_read_of_the_expert_toolset_that_reads_no_model()
    {
        ToolDescriptor descriptor = ToolCatalog.All.Single(d => d.Name == DescribeRevitApiTool.Name);

        descriptor.Toolset.Should().Be(Toolsets.Expert);
        descriptor.Risk.Should().Be(RiskLevel.Read);
        descriptor.ExecutesInServer.Should().BeTrue();
        descriptor.ModelFields.Should().BeEmpty();
        descriptor.Description.Length.Should().BeLessThan(6000);
    }

    [Fact]
    public void The_kinds_are_declared_and_no_argument_designates_a_document()
    {
        typeof(DescribeRevitApiRequest).GetProperty(nameof(DescribeRevitApiRequest.Kind))!
            .GetCustomAttribute<AllowedStringValuesAttribute>()!.Values.Should().Equal("type", "members", "search");
        typeof(DescribeRevitApiRequest).GetProperties().Select(p => p.Name).Should().BeEquivalentTo(["Kind", "Query", "NameContains", "Cursor"]);
    }

    [Fact]
    public void The_request_and_the_result_round_trip()
    {
        DescribeRevitApiRequest? request = JsonSerializer.Deserialize(
            "{\"kind\":\"members\",\"query\":\"Wall\",\"nameContains\":\"Create\",\"cursor\":\"50\"}",
            ContractsJsonContext.Default.DescribeRevitApiRequest);
        request.Should().NotBeNull();
        request!.Kind.Should().Be("members");
        request.NameContains.Should().Be("Create");
        request.Cursor.Should().Be("50");

        string json = JsonSerializer.Serialize(
            new DescribeRevitApiResult("search", 2027, null, null, null, [new ApiMatch("method", "Wall.Create", null, false)], 1, null),
            ContractsJsonContext.Default.DescribeRevitApiResult);
        json.Should().Contain("\"matches\"").And.NotContain("summary");
    }
}
