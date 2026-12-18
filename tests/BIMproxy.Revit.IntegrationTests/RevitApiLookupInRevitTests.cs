// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using ModelContextProtocol.Client;
using static BIMproxy.Revit.IntegrationTests.AcceptanceSupport;

namespace BIMproxy.Revit.IntegrationTests;

/// <summary>
/// <c>describe_revit_api</c> against the running Revit 2027: the metadata of its own RevitAPI.dll gives the same
/// <c>Wall.Create</c> overloads as the reference assemblies of the unit tests. The tool reads no model and does not depend on expert mode.
/// </summary>
public sealed class RevitApiLookupInRevitTests
{
    [Fact]
    public async Task Wall_Create_overloads_are_read_from_the_running_Revit()
    {
        await using McpClient client = await StartServerAsync();

        JsonElement members = await ReadJsonAsync(client, "describe_revit_api", new() { ["kind"] = "members", ["query"] = "Wall", ["nameContains"] = "Create" });

        JsonElement data = members.GetProperty("data");
        data.GetProperty("revitYear").GetInt32().Should().Be(2027);
        data.GetProperty("owner").GetString().Should().Be("Autodesk.Revit.DB.Wall");
        JsonElement create = data.GetProperty("members").EnumerateArray().Single(m => m.GetProperty("name").GetString() == "Create");
        string[] signatures = [.. create.GetProperty("signatures").EnumerateArray().Select(s => s.GetString()!)];
        signatures.Should().Contain("static Wall Create(Document document, Curve curve, ElementId levelId, bool structural)");
        signatures.Should().Contain(s => s.Contains("Curve curve, ElementId wallTypeId, ElementId levelId, double height, double offset, bool flip, bool structural", System.StringComparison.Ordinal));
        signatures.Length.Should().BeGreaterThanOrEqualTo(4);
        members.GetProperty("untrustedFields").GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task Type_and_search_answer_from_the_same_installation()
    {
        await using McpClient client = await StartServerAsync();

        JsonElement type = (await ReadJsonAsync(client, "describe_revit_api", new() { ["kind"] = "type", ["query"] = "Wall" })).GetProperty("data").GetProperty("type");
        type.GetProperty("fullName").GetString().Should().Be("Autodesk.Revit.DB.Wall");
        type.GetProperty("kind").GetString().Should().Be("class");

        JsonElement search = (await ReadJsonAsync(client, "describe_revit_api", new() { ["kind"] = "search", ["query"] = "wall attach" })).GetProperty("data");
        List<string> names = [.. search.GetProperty("matches").EnumerateArray().Select(m => m.GetProperty("name").GetString()!)];
        names.Should().Contain("Wall.AddAttachment");
    }
}
