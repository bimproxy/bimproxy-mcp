// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using BIMproxy.Contracts.Requests;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools.Elements;
using System.Threading.Tasks;
using BIMproxy.Contracts.Tools;
using BIMproxy.Server.Tools;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace BIMproxy.Server.Tests;

/// <summary>
/// ADR 0022 amendment: <c>tools/list</c> carries the listed schema of each core tool, <c>describe_tool</c> the full one,
/// and the server accepts every argument as before.
/// </summary>
public sealed class ToolListDietTests : IAsyncLifetime
{
    private readonly string _sessions = FakeRevitHost.NewSessionsDirectory();
    private readonly string _logs = FakeRevitHost.NewSessionsDirectory();

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public ValueTask DisposeAsync()
    {
        foreach (string directory in new[] { _sessions, _logs })
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }

        return ValueTask.CompletedTask;
    }

    [Fact]
    public void The_listed_schema_of_every_core_tool_omits_exactly_the_attributed_arguments_and_the_full_schema_has_them_all()
    {
        var catalog = new McpToolCatalog();
        var withOmissions = 0;
        foreach (ToolDescriptor descriptor in CoreDescriptors())
        {
            HashSet<string> attributed = DescribeOnlyNames(descriptor);
            string[] full = Properties(ToolSchemaBuilder.BuildInputSchema(descriptor));
            Tool listed = catalog.GetListedTools().Single(t => t.Name == descriptor.Name);

            attributed.Except(full).Should().BeEmpty(descriptor.Name + ": the full schema keeps every argument");
            Properties(listed.InputSchema).Should().BeEquivalentTo(
                full.Where(name => !attributed.Contains(name)),
                descriptor.Name + ": the listed schema omits exactly the attributed arguments");
            catalog.Tools.Single(t => t.Name == descriptor.Name).InputSchema.GetRawText()
                .Should().Be(ToolSchemaBuilder.BuildInputSchema(descriptor).GetRawText(), "the full definition is what describe_tool returns");
            withOmissions += attributed.Count > 0 ? 1 : 0;
        }

        withOmissions.Should().BeGreaterThan(0);
    }

    [Fact]
    public void The_warning_arguments_are_absent_from_the_listed_schema_of_every_write_tool_and_present_in_the_full_one()
    {
        var catalog = new McpToolCatalog();
        foreach (ToolDescriptor descriptor in CoreDescriptors().Where(d => typeof(WriteRequest).IsAssignableFrom(d.RequestType)))
        {
            Properties(ToolSchemaBuilder.BuildInputSchema(descriptor)).Should().Contain(["onWarning", "acceptWarnings"], descriptor.Name);
            Properties(catalog.GetListedTools().Single(t => t.Name == descriptor.Name).InputSchema)
                .Should().NotContain(["onWarning", "acceptWarnings"], descriptor.Name);
        }
    }

    [Fact]
    public void A_request_of_version_0_3_0_without_the_warning_arguments_still_parses()
    {
        var request = (DeleteElementsRequest?)JsonSerializer.Deserialize("{\"ids\":[1],\"dryRun\":true}", typeof(DeleteElementsRequest), ContractsJsonContext.Default);

        request.Should().NotBeNull();
        request!.OnWarning.Should().BeNull();
        request.AcceptWarnings.Should().BeNull();
    }

    [Fact]
    public void The_attribute_is_never_on_a_required_argument_of_any_tool()
    {
        var offenders = new List<string>();
        foreach (ToolDescriptor descriptor in ToolCatalog.All)
        {
            JsonElement schema = ToolSchemaBuilder.BuildInputSchema(descriptor);
            string[] required = schema.TryGetProperty("required", out JsonElement list) ? [.. list.EnumerateArray().Select(e => e.GetString()!)] : [];
            offenders.AddRange(DescribeOnlyNames(descriptor).Intersect(required).Select(name => descriptor.Name + "." + name));
        }

        offenders.Should().BeEmpty("a required argument is always listed; offenders: " + string.Join(", ", offenders));
    }

    [Fact]
    public void The_write_protocol_and_pagination_arguments_are_never_omitted()
    {
        string[] protocol = ["confirm", "dryRun", "modelVersion", "limit", "cursor"];
        foreach (ToolDescriptor descriptor in ToolCatalog.All)
        {
            DescribeOnlyNames(descriptor).Intersect(protocol).Should().BeEmpty(descriptor.Name + " keeps the write protocol and pagination listed");
        }
    }

    [Fact]
    public void A_root_is_open_only_for_tools_with_omitted_arguments_and_nested_objects_stay_closed()
    {
        var catalog = new McpToolCatalog();
        foreach (ToolDescriptor descriptor in CoreDescriptors())
        {
            bool omits = DescribeOnlyNames(descriptor).Count > 0;
            JsonElement listed = catalog.GetListedTools().Single(t => t.Name == descriptor.Name).InputSchema;
            JsonElement full = ToolSchemaBuilder.BuildInputSchema(descriptor);

            full.GetProperty("additionalProperties").GetBoolean().Should().BeFalse(descriptor.Name + ": the full root is closed");
            if (omits)
            {
                listed.TryGetProperty("additionalProperties", out _).Should().BeFalse(descriptor.Name + ": the listed root is open");
            }
            else
            {
                listed.GetProperty("additionalProperties").GetBoolean().Should().BeFalse(descriptor.Name + ": the listed root stays closed");
            }

            // Nested objects: same closed state in the listed schema as in the full schema.
            Nested(listed.GetProperty("properties")).Should().Equal(
                Nested(full.GetProperty("properties")).Where(pair => listed.GetProperty("properties").TryGetProperty(pair.Key.Split('/', '[')[0], out _)),
                descriptor.Name + ": nested objects keep additionalProperties");
        }
    }

    [Fact]
    public void A_tool_with_omitted_arguments_ends_its_listed_description_with_the_same_sentence()
    {
        var catalog = new McpToolCatalog();
        foreach (ToolDescriptor descriptor in CoreDescriptors())
        {
            Tool listed = catalog.GetListedTools().Single(t => t.Name == descriptor.Name);
            // onWarning and acceptWarnings are on every write tool: they alone add no sentence.
            if (DescribeOnlyNames(descriptor).Except(["onWarning", "acceptWarnings"]).Any())
            {
                listed.Description.Should().Be(descriptor.Description + " " + ToolSchemaBuilder.MoreArgumentsSentence);
            }
            else
            {
                listed.Description.Should().Be(descriptor.Description);
            }

            catalog.Tools.Single(t => t.Name == descriptor.Name).Description.Should().Be(descriptor.Description, "describe_tool returns the description as written");
        }
    }

    [Fact]
    public async Task Describe_tool_returns_the_full_schema_of_a_core_tool_and_tools_list_the_listed_one()
    {
        await using McpClient client = await StartServerAsync();

        IList<McpClientTool> tools = await client.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken);
        Tool listed = tools.Single(t => t.Name == "create_wall").ProtocolTool;
        listed.InputSchema.GetProperty("properties").TryGetProperty("locationLine", out _).Should().BeFalse();
        listed.InputSchema.GetProperty("properties").TryGetProperty("arcs", out _).Should().BeFalse("arcs is described on demand: tools/list does not grow");
        listed.InputSchema.TryGetProperty("additionalProperties", out _).Should().BeFalse();

        CallToolResult described = await client.CallToolAsync("describe_tool", new Dictionary<string, object?> { ["tool"] = "create_wall" }, cancellationToken: TestContext.Current.CancellationToken);
        described.IsError.Should().NotBe(true);
        using JsonDocument doc = JsonDocument.Parse(described.Content.OfType<TextContentBlock>().Single().Text);
        JsonElement schema = doc.RootElement.GetProperty("data").GetProperty("inputSchema");
        string[] names = [.. schema.GetProperty("properties").EnumerateObject().Select(p => p.Name)];
        names.Should().Contain(["locationLine", "profile", "flip", "mullionTypeId", "structural", "baseOffset", "arcs"]);
        JsonElement arcs = schema.GetProperty("properties").GetProperty("arcs");
        arcs.GetProperty("minItems").GetInt32().Should().Be(1);
        arcs.GetProperty("maxItems").GetInt32().Should().Be(100);
        arcs.GetProperty("items").GetProperty("properties").EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo("segment", "through");
        schema.GetProperty("additionalProperties").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public async Task An_omitted_argument_is_accepted_and_reaches_revit_and_an_unknown_one_is_refused()
    {
        await using var revit = new FakeRevitHost(_sessions);
        await using McpClient client = await StartServerAsync();

        CallToolResult accepted = await client.CallToolAsync(
            "query_elements",
            new Dictionary<string, object?> { ["categories"] = new[] { "OST_Walls" }, ["includeTypes"] = true, ["classes"] = new[] { "Wall" } },
            cancellationToken: TestContext.Current.CancellationToken);

        accepted.IsError.Should().NotBe(true);
        JsonElement received = revit.Calls.Single(c => c.Tool == "query_elements").Arguments;
        received.GetProperty("includeTypes").GetBoolean().Should().BeTrue("the argument left out of tools/list is still honoured");
        received.GetProperty("classes").EnumerateArray().Single().GetString().Should().Be("Wall");

        // A server-side tool refuses an unknown argument itself; a Revit tool is refused by the add-in's strict deserializer,
        // which is the same contract type (checked in Contract_types_still_refuse_unknown_arguments).
        CallToolResult refused = await client.CallToolAsync(
            "describe_tool",
            new Dictionary<string, object?> { ["tool"] = "query_elements", ["noSuchArgument"] = 1 },
            cancellationToken: TestContext.Current.CancellationToken);

        refused.IsError.Should().BeTrue();
        refused.Content.OfType<TextContentBlock>().Single().Text.Should().Contain("invalid_arguments");
    }

    [Fact]
    public void Contract_types_still_refuse_unknown_arguments_and_accept_the_omitted_ones()
    {
        foreach (ToolDescriptor descriptor in CoreDescriptors().Where(d => DescribeOnlyNames(d).Count > 0))
        {
            string name = DescribeOnlyNames(descriptor).First();
            JsonTypeInfo typeInfo = ContractsJsonContext.Default.GetTypeInfo(descriptor.RequestType)!;
            typeInfo.Options.UnmappedMemberHandling.Should().Be(JsonUnmappedMemberHandling.Disallow, descriptor.Name);
            typeInfo.Properties.Select(p => p.Name).Should().Contain(name, descriptor.Name + ": the omitted argument is still a property of the request");
        }

        string required = "\"ids\": [1]";
        Action unknown = () => JsonSerializer.Deserialize("{" + required + ", \"noSuchArgument\": 1}", ContractsJsonContext.Default.DeleteElementsRequest);
        unknown.Should().Throw<JsonException>();
    }

    [Fact]
    public void The_framing_arguments_of_capture_view_are_in_the_full_schema_and_not_in_the_listed_one()
    {
        var catalog = new McpToolCatalog();
        string[] framing = ["elementIds", "box", "margin"];

        Properties(catalog.Tools.Single(t => t.Name == "capture_view").InputSchema).Should().Contain(framing);
        Properties(catalog.GetListedTools().Single(t => t.Name == "capture_view").InputSchema).Should().NotContain(framing);
    }

    private static IEnumerable<ToolDescriptor> CoreDescriptors() =>
        ToolCatalog.All.Where(d => d.Toolset == Toolsets.Core);

    private static string[] Properties(JsonElement schema) =>
        [.. schema.GetProperty("properties").EnumerateObject().Select(p => p.Name)];

    // The JSON name of every request property carrying the attribute (the schema uses camelCase).
    private static HashSet<string> DescribeOnlyNames(ToolDescriptor descriptor) =>
        new(
            descriptor.RequestType
                .GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Where(p => p.IsDefined(typeof(DescribeOnlyAttribute), inherit: true))
                .Select(p => JsonNamingPolicy.CamelCase.ConvertName(p.Name)),
            StringComparer.Ordinal);

    // "path -> additionalProperties" of every nested object (an object with properties) below the given properties.
    private static Dictionary<string, string> Nested(JsonElement properties)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (JsonProperty property in properties.EnumerateObject())
        {
            Visit(property.Value, property.Name, result);
        }

        return result;
    }

    private static void Visit(JsonElement node, string path, Dictionary<string, string> result)
    {
        if (node.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        if (node.TryGetProperty("properties", out JsonElement inner))
        {
            result[path] = node.TryGetProperty("additionalProperties", out JsonElement closed) ? closed.ToString() : "absent";
            foreach (JsonProperty property in inner.EnumerateObject())
            {
                Visit(property.Value, path + "/" + property.Name, result);
            }
        }

        if (node.TryGetProperty("items", out JsonElement items))
        {
            Visit(items, path + "[]", result);
        }
    }

    private Task<McpClient> StartServerAsync()
    {
        string serverDll = Path.Combine(AppContext.BaseDirectory, "BIMproxy.Server.dll");
        var transport = new StdioClientTransport(new StdioClientTransportOptions
        {
            Name = "bimproxy-test",
            Command = "dotnet",
            Arguments = [serverDll],
            EnvironmentVariables = new Dictionary<string, string?>
            {
                ["BIMPROXY_SESSIONS_DIR"] = _sessions,
                ["BIMPROXY_LOG_DIR"] = _logs,
            },
        });
        return McpClient.CreateAsync(transport, cancellationToken: TestContext.Current.CancellationToken);
    }
}
