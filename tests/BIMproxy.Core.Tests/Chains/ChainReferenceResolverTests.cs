// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Meta;
using BIMproxy.Core.Chains;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Writes;

namespace BIMproxy.Core.Tests.Chains;

public sealed class ChainReferenceResolverTests
{
    private static readonly Dictionary<string, ToolDescriptor> Catalog =
        ToolCatalog.All.ToDictionary(d => d.Name, StringComparer.Ordinal);

    private static readonly JsonElement Doors = Json("""
        {
          "data": {
            "items": [
              { "element": { "id": 1, "uniqueId": "d1" }, "hostId": 10 },
              { "element": { "id": 2, "uniqueId": "d2" }, "hostId": 11 },
              { "element": { "id": 3, "uniqueId": "d3" }, "hostId": 10 },
              { "element": { "id": 4, "uniqueId": "d4" }, "hostId": null },
              { "element": { "id": 5, "uniqueId": "d5" } }
            ],
            "empty": [],
            "level": { "name": "LEVEL 1" }
          },
          "modelVersion": "v1"
        }
        """);

    [Fact]
    public void Limits_are_the_constants_of_adr_0030()
    {
        BimproxyLimits.MaxChainSteps.Should().Be(10);
        BimproxyLimits.MaxChainInnerCalls.Should().Be(100);
        BimproxyLimits.MaxChainItemsPerStep.Should().Be(20_000);
    }

    [Fact]
    public void Validate_accepts_read_tools_of_any_toolset_and_returns_their_descriptors()
    {
        ToolDescriptor coreRead = Catalog.Values.First(d => d.Risk == RiskLevel.Read && !d.ExecutesInServer && d.Toolset == Toolsets.Core);
        ToolDescriptor optionalRead = Catalog.Values.First(d => d.Risk == RiskLevel.Read && !d.ExecutesInServer && d.Toolset != Toolsets.Core);

        IReadOnlyList<ToolDescriptor> descriptors = ChainReferenceResolver.ValidateSteps(
            [Step(coreRead.Name, "{}"), Step(optionalRead.Name, """{ "ids": "$1.data.items[*].element.id" }""")],
            Resolve);

        descriptors.Should().Equal(coreRead, optionalRead);
    }

    [Fact]
    public void Validate_refuses_empty_null_and_more_than_ten_steps()
    {
        string read = AnyReadTool();
        Action none = () => ChainReferenceResolver.ValidateSteps([], Resolve);
        Action missing = () => ChainReferenceResolver.ValidateSteps(null, Resolve);
        Action eleven = () => ChainReferenceResolver.ValidateSteps(Enumerable.Range(0, 11).Select(_ => Step(read, "{}")).ToList(), Resolve);

        none.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.InvalidArguments);
        missing.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.InvalidArguments);
        eleven.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.InvalidArguments);
        ChainReferenceResolver.ValidateSteps(Enumerable.Range(0, 10).Select(_ => Step(read, "{}")).ToList(), Resolve).Should().HaveCount(10);
    }

    [Fact]
    public void Validate_refuses_view_write_destructive_script_and_server_side_tools()
    {
        var refused = new List<string>
        {
            Catalog.Values.First(d => d.Risk == RiskLevel.View).Name,
            Catalog.Values.First(d => d.Risk == RiskLevel.Write).Name,
            Catalog.Values.First(d => d.Risk == RiskLevel.Destructive).Name,
            Catalog.Values.First(d => d.Risk == RiskLevel.Script).Name,
            ExecuteBatchTool.Name,
        };
        refused.AddRange(Catalog.Values.Where(d => d.ExecutesInServer).Select(d => d.Name));

        foreach (string tool in refused)
        {
            Action act = () => ChainReferenceResolver.ValidateSteps([Step(tool, "{}")], Resolve);
            act.Should().Throw<BimproxyException>(tool).Which.Code.Should().Be(ErrorCodes.InvalidArguments);
        }
    }

    [Fact]
    public void Validate_refuses_unknown_tools_empty_tool_names_missing_arguments_and_cursors()
    {
        string read = AnyReadTool();
        Action unknown = () => ChainReferenceResolver.ValidateSteps([Step("no_such_tool", "{}")], Resolve);
        Action empty = () => ChainReferenceResolver.ValidateSteps([Step("  ", "{}")], Resolve);
        Action nullStep = () => ChainReferenceResolver.ValidateSteps([null], Resolve);
        Action noArguments = () => ChainReferenceResolver.ValidateSteps([new ChainStep(read, null)], Resolve);
        Action cursor = () => ChainReferenceResolver.ValidateSteps([Step(read, """{ "cursor": "abc" }""")], Resolve);

        foreach (Action act in new[] { unknown, empty, nullStep, noArguments, cursor })
        {
            act.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.InvalidArguments);
        }

        ChainReferenceResolver.ValidateSteps([Step(read, """{ "cursor": null }""")], Resolve).Should().HaveCount(1);
    }

    [Theory]
    [InlineData("$1.data.items[*].id", 1)]
    [InlineData("$2.data.items", 2)]
    [InlineData("$0.data.items", 2)]
    [InlineData("$1.data..id", 2)]
    [InlineData("$1.data.items[x]", 2)]
    [InlineData("$1.", 2)]
    [InlineData("level $1.data.name", 2)]
    public void Validate_refuses_forward_malformed_and_embedded_references(string reference, int step)
    {
        string read = AnyReadTool();
        var steps = new List<ChainStep?> { Step(read, "{}") };
        if (step == 2)
        {
            steps.Add(Step(read, JsonSerializer.Serialize(new { ids = reference })));
        }
        else
        {
            steps[0] = Step(read, JsonSerializer.Serialize(new { ids = reference }));
        }

        Action act = () => ChainReferenceResolver.ValidateSteps(steps, Resolve);

        BimproxyException error = act.Should().Throw<BimproxyException>().Which;
        error.Code.Should().Be(ErrorCodes.InvalidArguments);
        error.Message.Should().StartWith("Step " + step.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public void Wildcard_reference_becomes_an_array_and_skips_items_without_the_path()
    {
        JsonElement resolved = ChainReferenceResolver.ResolveArguments(2, "get_element", Args("""{ "ids": "$1.data.items[*].hostId" }"""), [Doors]);

        resolved.GetProperty("ids").EnumerateArray().Select(e => e.GetInt64()).Should().Equal(10, 11, 10);
    }

    [Fact]
    public void Wildcard_reference_inside_an_array_is_spliced_into_it()
    {
        JsonElement resolved = ChainReferenceResolver.ResolveArguments(
            2,
            "get_element",
            Args("""{ "ids": [ 99, "$1.data.items[*].element.id", "$1.data.items[0].hostId" ] }"""),
            [Doors]);

        resolved.GetProperty("ids").EnumerateArray().Select(e => e.GetInt64()).Should().Equal(99, 1, 2, 3, 4, 5, 10);
    }

    [Fact]
    public void Nested_wildcards_flatten_in_document_order()
    {
        JsonElement sheets = Json("""
            { "data": { "items": [ { "views": [ { "id": 7 }, { "id": 8 } ] }, { "views": [] }, { "views": [ { "id": 9 } ] } ] } }
            """);

        JsonElement resolved = ChainReferenceResolver.ResolveArguments(2, "get_element", Args("""{ "ids": "$1.data.items[*].views[*].id" }"""), [sheets]);

        resolved.GetProperty("ids").EnumerateArray().Select(e => e.GetInt64()).Should().Equal(7, 8, 9);
    }

    [Fact]
    public void Wildcard_over_an_empty_array_gives_an_empty_array()
    {
        JsonElement resolved = ChainReferenceResolver.ResolveArguments(2, "get_element", Args("""{ "ids": "$1.data.empty[*].id" }"""), [Doors]);

        resolved.GetProperty("ids").GetArrayLength().Should().Be(0);
    }

    [Fact]
    public void Wildcard_path_missing_on_every_item_is_an_error_not_an_empty_list()
    {
        Action act = () => ChainReferenceResolver.ResolveArguments(2, "get_element", Args("""{ "ids": "$1.data.items[*].hostid" }"""), [Doors]);

        BimproxyException error = act.Should().Throw<BimproxyException>().Which;
        error.Code.Should().Be(ErrorCodes.InvalidArguments);
        error.Message.Should().Contain("'hostid' does not exist");
    }

    [Fact]
    public void Wildcard_on_something_that_is_not_an_array_is_an_error()
    {
        Action act = () => ChainReferenceResolver.ResolveArguments(2, "get_element", Args("""{ "ids": "$1.data.level[*].name" }"""), [Doors]);

        act.Should().Throw<BimproxyException>().Which.Message.Should().Contain("cannot apply [*] to a JSON Object");
    }

    [Fact]
    public void Single_references_keep_their_json_type_and_missing_paths_are_errors()
    {
        JsonElement resolved = ChainReferenceResolver.ResolveArguments(
            2,
            "get_element",
            Args("""{ "level": "$1.data.level", "name": "$1.data.level.name", "version": "$1.modelVersion", "n": 3 }"""),
            [Doors]);

        resolved.GetProperty("level").ValueKind.Should().Be(JsonValueKind.Object);
        resolved.GetProperty("name").GetString().Should().Be("LEVEL 1");
        resolved.GetProperty("version").GetString().Should().Be("v1");
        resolved.GetProperty("n").GetInt32().Should().Be(3);

        Action missing = () => ChainReferenceResolver.ResolveArguments(2, "get_element", Args("""{ "x": "$1.data.nothing" }"""), [Doors]);
        Action outOfRange = () => ChainReferenceResolver.ResolveArguments(2, "get_element", Args("""{ "x": "$1.data.items[9].hostId" }"""), [Doors]);
        Action noResult = () => ChainReferenceResolver.ResolveArguments(3, "get_element", Args("""{ "x": "$2.data" }"""), [Doors]);
        missing.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.InvalidArguments);
        outOfRange.Should().Throw<BimproxyException>().Which.Message.Should().Contain("out of range");
        noResult.Should().Throw<BimproxyException>().Which.Message.Should().Contain("no available result");
    }

    [Fact]
    public void Escaped_references_stay_text_and_embedded_references_are_refused()
    {
        JsonElement resolved = ChainReferenceResolver.ResolveArguments(
            2,
            "get_element",
            Args("""{ "a": "\\$1.data.items[*].hostId", "b": "price $10.50", "c": "see \\$1.data.level.name here" }"""),
            [Doors]);

        resolved.GetProperty("a").GetString().Should().Be("$1.data.items[*].hostId");
        resolved.GetProperty("b").GetString().Should().Be("price $10.50");
        resolved.GetProperty("c").GetString().Should().Be("see $1.data.level.name here");

        Action embedded = () => ChainReferenceResolver.ResolveArguments(2, "get_element", Args("""{ "a": "level $1.data.level.name" }"""), [Doors]);
        embedded.Should().Throw<BimproxyException>().Which.Message.Should().Contain("must be the whole value");
    }

    [Fact]
    public void Resolved_values_are_never_resolved_again()
    {
        JsonElement hostile = Json("""{ "data": { "items": [ { "name": "$1.data.secret" } ], "secret": "S" } }""");

        JsonElement resolved = ChainReferenceResolver.ResolveArguments(2, "get_element", Args("""{ "names": "$1.data.items[*].name" }"""), [hostile]);

        resolved.GetProperty("names")[0].GetString().Should().Be("$1.data.secret");
    }

    [Fact]
    public void Wildcard_reaching_more_than_the_item_cap_is_limit_exceeded()
    {
        string items = string.Join(",", Enumerable.Range(0, BimproxyLimits.MaxChainItemsPerStep + 1).Select(i => "{\"id\":" + i.ToString(System.Globalization.CultureInfo.InvariantCulture) + "}"));
        JsonElement big = Json("{\"data\":{\"items\":[" + items + "]}}");

        Action act = () => ChainReferenceResolver.ResolveArguments(2, "get_element", Args("""{ "ids": "$1.data.items[*].id" }"""), [big]);

        act.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.LimitExceeded);
    }

    [Fact]
    public void Wildcard_reaching_exactly_the_item_cap_is_accepted()
    {
        string items = string.Join(",", Enumerable.Range(0, BimproxyLimits.MaxChainItemsPerStep).Select(i => i.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        JsonElement big = Json("{\"data\":{\"items\":[" + items + "]}}");

        JsonElement resolved = ChainReferenceResolver.ResolveArguments(2, "get_element", Args("""{ "ids": "$1.data.items[*]" }"""), [big]);

        resolved.GetProperty("ids").GetArrayLength().Should().Be(BimproxyLimits.MaxChainItemsPerStep);
    }

    [Fact]
    public void Split_cuts_ids_to_the_tool_maximum_in_order_without_duplicates()
    {
        JsonElement args = Json("""{ "ids": [1, 2, 3, 2, 4, 5, 1.0, 6, 7], "includeTypes": true }""");

        IReadOnlyList<JsonElement> calls = ChainReferenceResolver.SplitIds(2, "get_element", args, maxIdsPerCall: 3);

        calls.Select(c => c.GetProperty("ids").EnumerateArray().Select(e => e.GetInt64()).ToArray())
            .Should().BeEquivalentTo(new[] { new long[] { 1, 2, 3 }, [4, 5, 6], [7] }, o => o.WithStrictOrdering());
        calls.Should().OnlyContain(c => c.GetProperty("includeTypes").GetBoolean());
    }

    [Fact]
    public void Split_keeps_short_lists_and_arguments_without_ids_as_one_call()
    {
        JsonElement shortList = Json("""{ "ids": [1, 2] }""");
        JsonElement noIds = Json("""{ "category": "OST_Doors" }""");
        JsonElement notArray = Json("""{ "ids": "x" }""");

        ChainReferenceResolver.SplitIds(1, "t", shortList, 2).Should().ContainSingle().Which.GetRawText().Should().Be(shortList.GetRawText());
        ChainReferenceResolver.SplitIds(1, "t", noIds, 2).Should().ContainSingle();
        ChainReferenceResolver.SplitIds(1, "t", notArray, 2).Should().ContainSingle();
    }

    [Fact]
    public void Split_of_an_empty_id_list_gives_no_call()
    {
        ChainReferenceResolver.SplitIds(2, "get_element", Json("""{ "ids": [] }"""), 200).Should().BeEmpty();
    }

    [Fact]
    public void Split_refuses_more_ids_than_the_item_cap_and_a_non_positive_maximum()
    {
        string ids = string.Join(",", Enumerable.Range(0, BimproxyLimits.MaxChainItemsPerStep + 1).Select(i => i.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        Action tooMany = () => ChainReferenceResolver.SplitIds(2, "get_element", Json("{\"ids\":[" + ids + "]}"), 200);
        Action zero = () => ChainReferenceResolver.SplitIds(2, "get_element", Json("""{ "ids": [1] }"""), 0);

        tooMany.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.LimitExceeded);
        zero.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void Budget_counts_calls_up_to_one_hundred_and_reserves_nothing_on_refusal()
    {
        var budget = new ChainCallBudget();
        budget.Reserve(1, 60);
        budget.Reserve(2, 40);

        Action more = () => budget.Reserve(3, 1);

        more.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.LimitExceeded);
        budget.Used.Should().Be(100);
        budget.Remaining.Should().Be(0);

        var other = new ChainCallBudget();
        other.Reserve(1, 99);
        Action twoMore = () => other.Reserve(2, 2);
        twoMore.Should().Throw<BimproxyException>();
        other.Used.Should().Be(99);
        Action none = () => other.Reserve(2, 0);
        none.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void Execute_batch_references_still_refuse_wildcards()
    {
        JsonElement created = Json("""{ "created": [ { "id": 1 }, { "id": 2 } ] }""");

        Action act = () => BatchReferenceResolver.ResolveArguments(2, "set_parameters", Args("""{ "ids": "$1.created[*].id" }"""), [created]);

        act.Should().Throw<BimproxyException>().Which.Message.Should().Contain("Malformed batch reference");
    }

    private static ToolDescriptor? Resolve(string name) =>
        Catalog.TryGetValue(name, out ToolDescriptor? descriptor) ? descriptor : null;

    private static string AnyReadTool() =>
        Catalog.Values.First(d => d.Risk == RiskLevel.Read && !d.ExecutesInServer).Name;

    private static ChainStep Step(string tool, string arguments) => new(tool, Args(arguments));

    private static Dictionary<string, JsonElement> Args(string json) =>
        JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json)!;

    private static JsonElement Json(string json)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }
}
