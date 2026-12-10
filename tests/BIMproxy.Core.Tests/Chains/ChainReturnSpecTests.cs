// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Text.Json;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Core.Chains;
using BIMproxy.Core.Errors;

namespace BIMproxy.Core.Tests.Chains;

public sealed class ChainReturnSpecTests
{
    [Fact]
    public void Parse_reads_every_member()
    {
        ChainReturnSpec spec = ChainReturnSpec.Parse(ChainReturnEvaluatorTests.Json("""
            {
              "from": "$1.data.items",
              "join": [ { "from": "$2.data.items[*]", "on": "hostId", "equals": "element.id", "as": "host", "kind": "left" } ],
              "where": [
                { "field": "area", "op": "ne", "otherField": "programArea", "tolerance": { "relative": 0.02 } },
                { "field": "name", "op": "eq", "value": "A" },
                { "field": "comment", "op": "missing" }
              ],
              "groupBy": [ "levelId" ],
              "count": true,
              "sum": [ "length" ],
              "min": [ "width" ],
              "max": [ "height" ],
              "select": [ "id" ],
              "limit": 7
            }
            """));

        spec.From.Should().Be("$1.data.items");
        spec.Joins.Should().ContainSingle().Which.Should().Be(new ChainJoin("$2.data.items[*]", "hostId", "element.id", "host", ChainJoinKind.Left));
        spec.Where.Should().HaveCount(3);
        spec.Where[0].Op.Should().Be(ChainComparison.Ne);
        spec.Where[0].OtherField.Should().Be("programArea");
        spec.Where[0].Tolerance.Should().Be(new ChainTolerance(null, 0.02m));
        spec.Where[1].Value!.Value.GetString().Should().Be("A");
        spec.Where[2].Op.Should().Be(ChainComparison.Missing);
        spec.GroupBy.Should().Equal("levelId");
        spec.Count.Should().BeTrue();
        spec.Sum.Should().Equal("length");
        spec.Min.Should().Equal("width");
        spec.Max.Should().Equal("height");
        spec.Select.Should().Equal("id");
        spec.Limit.Should().Be(7);
    }

    [Theory]
    [InlineData("eq", ChainComparison.Eq)]
    [InlineData("ne", ChainComparison.Ne)]
    [InlineData("lt", ChainComparison.Lt)]
    [InlineData("le", ChainComparison.Le)]
    [InlineData("gt", ChainComparison.Gt)]
    [InlineData("ge", ChainComparison.Ge)]
    [InlineData("exists", ChainComparison.Exists)]
    [InlineData("missing", ChainComparison.Missing)]
    public void Parse_maps_every_operator_name(string name, ChainComparison expected)
    {
        ChainReturnSpec spec = ChainReturnSpec.Parse(ChainReturnEvaluatorTests.Json("{ \"from\": \"$1.a\", \"where\": [ { \"field\": \"x\", \"op\": \"" + name + "\" } ] }"));

        spec.Where[0].Op.Should().Be(expected);
    }

    [Theory]
    [InlineData("inner", ChainJoinKind.Inner)]
    [InlineData("left", ChainJoinKind.Left)]
    [InlineData("anti", ChainJoinKind.Anti)]
    public void Parse_maps_every_join_kind_and_defaults_to_inner(string name, ChainJoinKind expected)
    {
        string json = "{ \"from\": \"$1.a\", \"join\": [ { \"from\": \"$1.a\", \"on\": \"x\", \"equals\": \"y\", \"as\": \"j\", \"kind\": \"" + name + "\" } ] }";
        ChainReturnSpec.Parse(ChainReturnEvaluatorTests.Json(json)).Joins[0].Kind.Should().Be(expected);

        ChainReturnSpec.Parse(ChainReturnEvaluatorTests.Json("""{ "from": "$1.a", "join": [ { "from": "$1.a", "on": "x", "equals": "y", "as": "j" } ] }"""))
            .Joins[0].Kind.Should().Be(ChainJoinKind.Inner);
    }

    [Theory]
    [InlineData("""[]""", "return")]
    [InlineData("""{ "from": "$1.a", "script": "x" }""", "return.script")]
    [InlineData("""{ "from": 1 }""", "return.from")]
    [InlineData("""{ "from": "$1.a", "where": {} }""", "return.where")]
    [InlineData("""{ "from": "$1.a", "where": [ { "field": "x", "op": "like", "value": "a" } ] }""", "return.where[0].op")]
    [InlineData("""{ "from": "$1.a", "where": [ { "field": "x", "op": "EQ", "value": "a" } ] }""", "return.where[0].op")]
    [InlineData("""{ "from": "$1.a", "where": [ { "field": "x", "value": "a" } ] }""", "return.where[0].op")]
    [InlineData("""{ "from": "$1.a", "where": [ { "field": "x", "op": "eq", "value": 1, "function": "len" } ] }""", "return.where[0].function")]
    [InlineData("""{ "from": "$1.a", "where": [ { "field": "x", "op": "eq", "value": 1, "tolerance": { "percent": 2 } } ] }""", "return.where[0].tolerance.percent")]
    [InlineData("""{ "from": "$1.a", "where": [ { "field": "x", "op": "eq", "value": 1, "tolerance": { "absolute": "1" } } ] }""", "return.where[0].tolerance.absolute")]
    [InlineData("""{ "from": "$1.a", "join": [ { "from": "$1.a", "on": "x", "equals": "y", "as": "j", "kind": "outer" } ] }""", "return.join[0].kind")]
    [InlineData("""{ "from": "$1.a", "join": [ { "from": "$1.a", "on": "x", "equals": "y", "as": "j", "tool": "get_element" } ] }""", "return.join[0].tool")]
    [InlineData("""{ "from": "$1.a", "groupBy": "x" }""", "return.groupBy")]
    [InlineData("""{ "from": "$1.a", "select": [ 1 ] }""", "return.select[0]")]
    [InlineData("""{ "from": "$1.a", "count": "yes" }""", "return.count")]
    [InlineData("""{ "from": "$1.a", "limit": 1.5 }""", "return.limit")]
    [InlineData("""{ "from": "$1.a", "limit": "10" }""", "return.limit")]
    public void Parse_refuses_unknown_members_names_and_types_with_their_path(string json, string path)
    {
        Action act = () => ChainReturnSpec.Parse(ChainReturnEvaluatorTests.Json(json));

        BimproxyException error = act.Should().Throw<BimproxyException>().Which;
        error.Code.Should().Be(ErrorCodes.InvalidArguments);
        error.Details!["path"].Value.Should().Be(path);
    }

    [Fact]
    public void Parse_defaults_to_rows_of_the_source()
    {
        ChainReturnSpec spec = ChainReturnSpec.Parse(ChainReturnEvaluatorTests.Json("""{ "from": "$1.data.items" }"""));

        spec.Joins.Should().BeEmpty();
        spec.Where.Should().BeEmpty();
        spec.GroupBy.Should().BeEmpty();
        spec.Count.Should().BeFalse();
        spec.Select.Should().BeEmpty();
        spec.Limit.Should().BeNull();
    }

    [Fact]
    public void A_constant_or_a_row_value_that_looks_like_a_reference_is_never_resolved()
    {
        ChainStepResult rows = new(
            ChainReturnEvaluatorTests.Json("""{ "data": { "items": [ { "id": 1, "name": "$2.data.items[0].name" }, { "id": 2, "name": "Wall 10" } ] } }"""),
            []);
        ChainReturnSpec spec = ChainReturnSpec.Parse(ChainReturnEvaluatorTests.Json("""
            { "from": "$1.data.items", "where": [ { "field": "name", "op": "eq", "value": "$2.data.items[0].name" } ], "select": [ "id", "name" ] }
            """));

        ChainReturnResult result = ChainReturnEvaluator.Evaluate(spec, [rows, ChainReturnEvaluatorTests.Walls], PrivacyLevel.Protected);

        JsonElement only = result.Data.GetProperty("rows").EnumerateArray().Should().ContainSingle().Subject;
        only.GetProperty("id").GetInt32().Should().Be(1);
        only.GetProperty("name").GetString().Should().Be("$2.data.items[0].name");
    }
}
