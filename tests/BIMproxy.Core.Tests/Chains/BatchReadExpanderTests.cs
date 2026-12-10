// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Tools.Meta;
using BIMproxy.Core.Chains;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Writes;

namespace BIMproxy.Core.Tests.Chains;

/// <summary>The expansion of the read prefix of execute_batch (ADR 0030 phase 2), without server.</summary>
public sealed class BatchReadExpanderTests
{
    private static readonly JsonElement Walls = Json("""
        {
          "data": {
            "items": [
              { "element": { "id": 11 }, "name": "WALL_1", "height": 3.5, "structural": true, "mark": null, "tags": ["a", "b"] },
              { "element": { "id": 12 }, "name": "WALL_2", "height": 2, "structural": false, "mark": null, "tags": ["c"] }
            ],
            "empty": [],
            "totalCount": 2
          },
          "modelVersion": "doc1.e.1"
        }
        """);

    [Fact]
    public void The_s5_array_builder_gives_one_change_per_row_and_keeps_json_types()
    {
        BatchExpansion expansion = Expand(
            [Op("set_parameters", """{ "changes": { "forEach": "$read.1.data.items", "item": { "id": "$item.element.id", "parameter": "Comments", "value": "Revu", "h": "$item.height", "s": "$item.structural", "m": "$item.mark", "t": "$item.tags", "row": "$item" } } }""")],
            Rows(Walls));

        expansion.Rows.Should().Be(2);
        ExpandedBatchOperation op = expansion.Operations.Should().ContainSingle().Subject;
        op.Tool.Should().Be("set_parameters");
        JsonElement[] changes = [.. op.Arguments.GetProperty("changes").EnumerateArray()];
        changes.Should().HaveCount(2);
        changes[0].GetProperty("id").ValueKind.Should().Be(JsonValueKind.Number);
        changes[0].GetProperty("id").GetInt64().Should().Be(11);
        changes[1].GetProperty("id").GetInt64().Should().Be(12);
        changes[0].GetProperty("parameter").GetString().Should().Be("Comments");
        changes[0].GetProperty("value").GetString().Should().Be("Revu");
        changes[0].GetProperty("h").GetDouble().Should().Be(3.5);
        changes[0].GetProperty("s").ValueKind.Should().Be(JsonValueKind.True);
        changes[1].GetProperty("s").ValueKind.Should().Be(JsonValueKind.False);
        changes[0].GetProperty("m").ValueKind.Should().Be(JsonValueKind.Null);
        changes[0].GetProperty("t").GetArrayLength().Should().Be(2);
        changes[0].GetProperty("row").GetProperty("element").GetProperty("id").GetInt64().Should().Be(11);
    }

    [Fact]
    public void Item_paths_reach_nested_values_indexes_and_wildcards()
    {
        BatchExpansion expansion = Expand(
            [Op("x", """{ "list": { "forEach": "$read.1.data.items", "item": { "first": "$item.tags[0]", "all": "$item.tags[*]" } } }""")],
            Rows(Walls));

        JsonElement first = expansion.Operations[0].Arguments.GetProperty("list")[0];
        first.GetProperty("first").GetString().Should().Be("a");
        first.GetProperty("all").EnumerateArray().Select(e => e.GetString()).Should().Equal("a", "b");
    }

    [Fact]
    public void An_operation_with_foreach_is_repeated_once_per_row()
    {
        BatchExpansion expansion = Expand(
            [Op("move_element", """{ "id": "$item.element.id", "offset": [0, 0, 1] }""", forEach: "$read.1.data.items")],
            Rows(Walls));

        expansion.Rows.Should().Be(2);
        expansion.Operations.Select(o => o.Arguments.GetProperty("id").GetInt64()).Should().Equal(11, 12);
        expansion.Operations.Should().OnlyContain(o => o.Arguments.GetProperty("offset").GetArrayLength() == 3);
    }

    [Fact]
    public void Read_references_copy_values_and_wildcards_give_arrays()
    {
        BatchExpansion expansion = Expand(
            [Op("delete_elements", """{ "ids": "$read.1.data.items[*].element.id", "count": "$read.1.data.totalCount", "total": "$read.return.total" }""")],
            Rows(Walls, Json("""{ "rows": [], "total": 7 }""")));

        JsonElement arguments = expansion.Operations.Single().Arguments;
        arguments.GetProperty("ids").EnumerateArray().Select(e => e.GetInt64()).Should().Equal(11, 12);
        arguments.GetProperty("count").GetInt32().Should().Be(2);
        arguments.GetProperty("total").GetInt32().Should().Be(7);
    }

    [Fact]
    public void Foreach_may_go_over_the_rows_of_the_return_clause()
    {
        BatchExpansion expansion = Expand(
            [Op("x", """{ "ids": { "forEach": "$read.return.rows", "item": "$item.element.id" } }""")],
            Rows(Walls, Json("""{ "rows": [{ "element": { "id": 12 } }], "total": 1 }""")));

        expansion.Operations.Single().Arguments.GetProperty("ids").EnumerateArray().Select(e => e.GetInt64()).Should().Equal(12);
    }

    [Theory]
    [InlineData(499, 1)]
    [InlineData(500, 1)]
    [InlineData(501, 2)]
    [InlineData(1500, 3)]
    public void An_array_longer_than_the_maximum_of_its_argument_splits_the_operation_in_row_order(int rows, int operations)
    {
        BatchExpansion expansion = Expand(
            [Op("set_parameters", """{ "changes": { "forEach": "$read.1.data.items", "item": { "id": "$item.element.id", "parameter": "Comments", "value": "Revu" } } }""")],
            Rows(ManyWalls(rows)),
            (tool, path) => tool == "set_parameters" && path.SequenceEqual(["changes"]) ? 500 : null);

        expansion.Rows.Should().Be(rows);
        expansion.Operations.Should().HaveCount(operations);
        expansion.Operations.Should().OnlyContain(o => o.Arguments.GetProperty("changes").GetArrayLength() <= 500);
        expansion.Operations.SelectMany(o => o.Arguments.GetProperty("changes").EnumerateArray().Select(c => c.GetProperty("id").GetInt64()))
            .Should().Equal(Enumerable.Range(1, rows).Select(i => (long)i), "every row once, in row order");
    }

    [Fact]
    public void The_maximum_is_looked_up_at_the_path_of_the_array_inside_the_arguments()
    {
        var asked = new List<string>();
        _ = Expand(
            [Op("x", """{ "groups": [{ "members": { "forEach": "$read.1.data.items", "item": "$item.element.id" } }] }""")],
            Rows(Walls),
            (_, path) =>
            {
                asked.Add(string.Join("/", path));
                return null;
            });

        asked.Should().Equal("groups/[]/members");
    }

    [Fact]
    public void Two_arrays_over_their_maximum_in_one_operation_are_refused()
    {
        Action act = () => Expand(
            [Op("x", """{ "a": { "forEach": "$read.1.data.items", "item": 1 }, "b": { "forEach": "$read.1.data.items", "item": 2 } }""")],
            Rows(Walls),
            (_, _) => 1);

        Code(act).Should().Be(ErrorCodes.InvalidArguments);
    }

    [Fact]
    public void References_to_earlier_operations_are_renumbered_after_the_expansion()
    {
        BatchExpansion expansion = Expand(
            [
                Op("create_level", """{ "name": "L1", "elevation": 3 }"""),
                Op("set_parameters", """{ "changes": { "forEach": "$read.1.data.items", "item": { "id": "$item.element.id", "parameter": "Comments", "value": "x" } } }"""),
                Op("create_level", """{ "name": "L2", "elevation": 6 }"""),
                Op("set_parameters", """{ "changes": [{ "id": "$1.created[0].id", "parameter": "Name", "value": "Level $3.created[0].id" }], "escaped": "\\$3.created[0].id" }"""),
            ],
            Rows(ManyWalls(3)),
            (tool, _) => tool == "set_parameters" ? 2 : null);

        expansion.Operations.Select(o => o.Tool).Should().Equal("create_level", "set_parameters", "set_parameters", "create_level", "set_parameters");
        JsonElement last = expansion.Operations[4].Arguments;
        last.GetProperty("changes")[0].GetProperty("id").GetString().Should().Be("$1.created[0].id");
        last.GetProperty("changes")[0].GetProperty("value").GetString().Should().Be("Level $4.created[0].id", "embedded references are renumbered too");
        last.GetProperty("escaped").GetString().Should().Be("\\$3.created[0].id", "escaped text is not a reference");
    }

    [Fact]
    public void A_reference_to_a_split_or_repeated_operation_is_refused()
    {
        Action split = () => Expand(
            [
                Op("set_parameters", """{ "changes": { "forEach": "$read.1.data.items", "item": { "id": "$item.element.id", "parameter": "Comments", "value": "x" } } }"""),
                Op("create_level", """{ "name": "$1.data.appliedCount", "elevation": 3 }"""),
            ],
            Rows(Walls),
            (_, _) => 1);
        Action repeated = () => Expand(
            [
                Op("move_element", """{ "id": "$item.element.id" }""", forEach: "$read.1.data.items"),
                Op("create_level", """{ "name": "x $1.modified[0].id", "elevation": 3 }"""),
            ],
            Rows(Walls));

        MessageOf(split).Should().Contain("Operation 2").And.Contain("$1.data.appliedCount");
        MessageOf(repeated).Should().Contain("Operation 2");
    }

    [Fact]
    public void Zero_rows_refuse_the_whole_batch_with_chain_no_rows_naming_the_read_step()
    {
        Action builder = () => Expand(
            [Op("set_parameters", """{ "changes": { "forEach": "$read.1.data.empty", "item": { "id": "$item.element.id" } } }""")],
            Rows(Walls));
        Action perRow = () => Expand([Op("x", """{ "id": "$item" }""", forEach: "$read.1.data.empty")], Rows(Walls));
        Action fromReturn = () => Expand(
            [Op("x", """{ "ids": { "forEach": "$read.return.rows", "item": "$item" } }""")],
            Rows(Walls, Json("""{ "rows": [] }""")));

        foreach (Action act in new[] { builder, perRow })
        {
            BimproxyException ex = act.Should().Throw<BimproxyException>().Which;
            ex.Code.Should().Be(ErrorCodes.ChainNoRows);
            ex.Message.Should().Contain("read step 1 (query_elements)").And.Contain("Nothing was changed");
        }

        fromReturn.Should().Throw<BimproxyException>().Which.Message.Should().Contain("return clause");
    }

    [Fact]
    public void More_than_100_operations_after_expansion_are_refused_with_limit_exceeded()
    {
        Action act = () => Expand([Op("x", """{ "id": "$item.element.id" }""", forEach: "$read.1.data.items")], Rows(ManyWalls(101)));

        BimproxyException ex = act.Should().Throw<BimproxyException>().Which;
        ex.Code.Should().Be(ErrorCodes.LimitExceeded);
        ex.Message.Should().Contain("101 row(s)").And.Contain("101 operation(s)");
    }

    public static TheoryData<string, string?> InvalidOperations() => new()
    {
        { """{ "id": "$item.element.id" }""", null },
        { """{ "id": "$item" }""", null },
        { """{ "id": "$item." }""", "$read.1.data.items" },
        { """{ "id": "$read.2.data.items[0].element.id" }""", null },
        { """{ "id": "$read.return.total" }""", null },
        { """{ "id": "$read.1.data.missing" }""", null },
        { """{ "id": "$read.x" }""", null },
        { """{ "id": "$read" }""", null },
        { """{ "ids": { "forEach": "$1.created", "item": 1 } }""", null },
        { """{ "ids": { "forEach": "$read.1.data.totalCount", "item": 1 } }""", null },
        { """{ "ids": { "forEach": 3, "item": 1 } }""", null },
        { """{ "ids": { "forEach": "$read.1.data.items", "item": { "inner": { "forEach": "$read.1.data.items", "item": 1 } } } }""", null },
        { """{ "ids": { "forEach": "$read.1.data.items", "item": 1 } }""", "$read.1.data.items" },
        { "{}", "$read.1.data" },
    };

    [Theory]
    [MemberData(nameof(InvalidOperations))]
    public void Invalid_forms_are_refused_with_invalid_arguments_naming_the_operation(string arguments, string? forEach)
    {
        Action act = () => Expand([Op("create_level", "{}"), Op("set_parameters", arguments, forEach)], Rows(Walls));

        BimproxyException ex = act.Should().Throw<BimproxyException>().Which;
        ex.Code.Should().Be(ErrorCodes.InvalidArguments, ex.Message);
        ex.Message.Should().StartWith("Operation 2 (set_parameters)");
    }

    [Fact]
    public void A_masked_value_cannot_be_copied_into_a_write()
    {
        JsonElement read = Json("""{ "data": { "items": [{ "element": { "id": 1 }, "comment": "[MASKED:5]" }] } }""");
        Aliases.MaskPrefix.Should().Be("[MASKED:");

        Action act = () => Expand([Op("set_parameters", """{ "changes": { "forEach": "$read.1.data.items", "item": { "id": "$item.element.id", "parameter": "Mark", "value": "$item.comment" } } }""")], Rows(read));

        BimproxyException ex = act.Should().Throw<BimproxyException>().Which;
        ex.Code.Should().Be(ErrorCodes.InvalidArguments);
        ex.Message.Should().Contain("masked").And.StartWith("Operation 1 (set_parameters)");
    }

    [Fact]
    public void A_truncated_value_cannot_replace_the_full_text()
    {
        JsonElement read = Json("{ \"data\": { \"items\": [{ \"element\": { \"id\": 1 }, \"comment\": \"long text" + ModelText.TruncationMarker + "\" }] } }");

        Action act = () => Expand([Op("set_parameters", """{ "changes": { "forEach": "$read.1.data.items", "item": { "id": "$item.element.id", "parameter": "Mark", "value": "$item.comment" } } }""")], Rows(read));

        BimproxyException ex = act.Should().Throw<BimproxyException>().Which;
        ex.Code.Should().Be(ErrorCodes.InvalidArguments);
        ex.Message.Should().Contain("truncated");
    }

    [Fact]
    public void A_copied_value_that_looks_like_a_reference_is_escaped_so_the_add_in_writes_it_unchanged()
    {
        JsonElement read = Json("""{ "data": { "items": [{ "element": { "id": 1 }, "comment": "see $1.created[0].id and \\$2.x and $10.50" }] } }""");

        BatchExpansion expansion = Expand(
            [Op("set_parameters", """{ "changes": { "forEach": "$read.1.data.items", "item": { "id": "$item.element.id", "parameter": "Mark", "value": "$item.comment" } } }""")],
            Rows(read));

        string sent = expansion.Operations[0].Arguments.GetProperty("changes")[0].GetProperty("value").GetString()!;
        sent.Should().Be("see \\$1.created[0].id and \\\\$2.x and $10.50");
        JsonElement resolved = BatchReferenceResolver.ResolveArguments(
            5,
            "set_parameters",
            new Dictionary<string, JsonElement> { ["v"] = JsonSerializer.SerializeToElement(sent) },
            [Json("{}"), Json("{}"), Json("{}"), Json("{}")]);
        resolved.GetProperty("v").GetString().Should().Be("see $1.created[0].id and \\$2.x and $10.50", "the add-in gives back the text that was read");
    }

    [Theory]
    [InlineData("plain")]
    [InlineData("$1.created[0].id")]
    [InlineData("\\$1.created[0].id")]
    [InlineData("cost $10.50")]
    [InlineData("a $2[3] b")]
    public void Escaping_round_trips_through_the_resolver_of_the_add_in(string text)
    {
        string? escaped = BatchReadExpander.EscapeForBatch(text);

        escaped.Should().NotBeNull();
        BatchReferenceResolver.ResolveArguments(
            1,
            "x",
            new Dictionary<string, JsonElement> { ["v"] = JsonSerializer.SerializeToElement(escaped) },
            []).GetProperty("v").GetString().Should().Be(text);
    }

    [Fact]
    public void A_value_the_add_in_cannot_give_back_is_refused()
    {
        BatchReadExpander.EscapeForBatch("$1.").Should().BeNull("the add-in refuses it as a malformed reference");
    }

    [Fact]
    public void Literal_strings_written_by_the_ai_are_left_as_they_are()
    {
        BatchExpansion expansion = Expand(
            [Op("x", """{ "a": "$items", "b": "$10", "c": "Revu", "ids": { "forEach": "$read.1.data.items", "item": "$item.element.id" } }""")],
            Rows(Walls));

        JsonElement arguments = expansion.Operations[0].Arguments;
        arguments.GetProperty("a").GetString().Should().Be("$items");
        arguments.GetProperty("b").GetString().Should().Be("$10");
        arguments.GetProperty("c").GetString().Should().Be("Revu");
    }

    [Fact]
    public void A_batch_without_read_refuses_every_form_that_needs_one_and_accepts_the_others()
    {
        BatchReadExpander.RefuseWithoutRead([Op("create_level", """{ "name": "$1.created[0].id", "x": "$items", "o": { "forEach": 1 } }""")]);

        foreach (ExecuteBatchOperation operation in new[]
        {
            Op("x", "{}", forEach: "$read.1.data.items"),
            Op("x", """{ "ids": { "forEach": "$read.1.data.items", "item": 1 } }"""),
            Op("x", """{ "ids": ["$read.1.data.items[*].id"] }"""),
            Op("x", """{ "id": "$item.id" }"""),
            Op("x", """{ "id": "$item" }"""),
        })
        {
            Action act = () => BatchReadExpander.RefuseWithoutRead([Op("create_level", "{}"), operation]);
            BimproxyException ex = act.Should().Throw<BimproxyException>().Which;
            ex.Code.Should().Be(ErrorCodes.InvalidArguments);
            ex.Message.Should().StartWith("Operation 2 (x)");
        }
    }

    // ---- helpers ----

    private static BatchExpansion Expand(IReadOnlyList<ExecuteBatchOperation> operations, BatchReadRows rows, Func<string, IReadOnlyList<string>, int?>? maxItems = null) =>
        BatchReadExpander.Expand(operations, rows, maxItems ?? ((_, _) => null));

    private static BatchReadRows Rows(JsonElement step1, JsonElement? returned = null) => new([step1], ["query_elements"], returned);

    private static JsonElement ManyWalls(int count)
    {
        var builder = new StringBuilder("{\"data\":{\"items\":[");
        for (int i = 1; i <= count; i++)
        {
            builder.Append(i == 1 ? string.Empty : ",").Append("{\"element\":{\"id\":").Append(i).Append("}}");
        }

        return Json(builder.Append("]},\"modelVersion\":\"v\"}").ToString());
    }

    private static ExecuteBatchOperation Op(string tool, string arguments, string? forEach = null)
    {
        using JsonDocument document = JsonDocument.Parse(arguments);
        return new ExecuteBatchOperation
        {
            Tool = tool,
            Arguments = document.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone(), StringComparer.Ordinal),
            ForEach = forEach,
        };
    }

    private static string Code(Action act) => act.Should().Throw<BimproxyException>().Which.Code;

    private static string MessageOf(Action act)
    {
        BimproxyException ex = act.Should().Throw<BimproxyException>().Which;
        ex.Code.Should().Be(ErrorCodes.InvalidArguments);
        return ex.Message;
    }

    private static JsonElement Json(string json)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }
}
