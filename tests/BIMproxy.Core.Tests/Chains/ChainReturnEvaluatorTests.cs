// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Tools;
using BIMproxy.Core.Chains;
using BIMproxy.Core.Errors;

namespace BIMproxy.Core.Tests.Chains;

public sealed class ChainReturnEvaluatorTests
{
    // Step 1: doors. Step 2: walls. Step 3: rooms. Step 4: sheets (placed view ids). Step 5: views.
    internal static readonly ChainStepResult Doors = new(
        Json("""
            {
              "data": { "items": [
                { "element": { "id": 1 }, "name": "Door A", "hostId": 10, "fireRating": "EI30", "comment": "PERSON_1 checked", "width": 0.9 },
                { "element": { "id": 2 }, "name": "Door B", "hostId": 11, "fireRating": "", "comment": "", "width": 1.2 },
                { "element": { "id": 3 }, "name": "Door C", "hostId": 10, "fireRating": null, "comment": "old", "width": 0.8 },
                { "element": { "id": 4 }, "name": "Door D", "hostId": 12, "comment": "[MASKED:FreeText:5]", "width": "n/a" },
                { "element": { "id": 5 }, "name": "Door E", "hostId": null, "fireRating": "EI60", "comment": "x", "width": 1.0 }
              ] },
              "document": { "title": "FILE_1" },
              "modelVersion": "v1"
            }
            """),
        [
            new ModelField("document.title", DataClass.FilePath),
            new ModelField("data.items[].name", DataClass.Technical),
            new ModelField("data.items[].fireRating", DataClass.Technical),
            new ModelField("data.items[].comment", DataClass.FreeText),
        ]);

    internal static readonly ChainStepResult Walls = new(
        Json("""
            {
              "data": { "items": [
                { "element": { "id": 10 }, "name": "Wall 10", "typeName": "Type X", "levelId": 100, "levelName": "LEVEL 1", "length": 4.5 },
                { "element": { "id": 11 }, "name": "Wall 11", "typeName": "Type Y", "levelId": 100, "levelName": "LEVEL 1", "length": 2.25 },
                { "element": { "id": 12 }, "name": "Wall 12", "typeName": "Type X", "levelId": 200, "levelName": "LEVEL 2", "length": 3.0 },
                { "element": { "id": 13 }, "name": "Wall 13", "typeName": "Type X", "levelId": 200, "levelName": "LEVEL 2", "length": 1.25 }
              ] },
              "modelVersion": "v1"
            }
            """),
        [
            new ModelField("data.items[].name", DataClass.Technical),
            new ModelField("data.items[].typeName", DataClass.Technical),
            new ModelField("data.items[].levelName", DataClass.Technical),
        ]);

    internal static readonly ChainStepResult Rooms = new(
        Json("""
            {
              "data": { "items": [
                { "id": 20, "number": "R1", "area": 100, "programArea": 100 },
                { "id": 21, "number": "R2", "area": 102, "programArea": 100 },
                { "id": 22, "number": "R3", "area": 102.5, "programArea": 100 },
                { "id": 23, "number": "R4", "area": 97.5, "programArea": 100 },
                { "id": 24, "number": "R5", "area": 50 },
                { "id": 25, "number": "R6", "area": "[MASKED:FreeText:3]", "programArea": 100 }
              ] }
            }
            """),
        [new ModelField("data.items[].number", DataClass.Technical)]);

    internal static readonly ChainStepResult Sheets = new(
        Json("""{ "data": { "items": [ { "viewIds": [ 30, 31 ] }, { "viewIds": [ 33 ] } ] } }"""),
        []);

    internal static readonly ChainStepResult Views = new(
        Json("""
            {
              "data": { "items": [
                { "element": { "id": 30 }, "name": "Plan 1", "levelName": "LEVEL 1" },
                { "element": { "id": 31 }, "name": "Plan 2", "levelName": "LEVEL 2" },
                { "element": { "id": 32 }, "name": "Draft", "levelName": "LEVEL 1" },
                { "element": { "id": 33 }, "name": "Section", "levelName": null },
                { "element": { "id": 34 }, "name": "Plan 3", "levelName": "LEVEL 1" }
              ] }
            }
            """),
        [new ModelField("data.items[].name", DataClass.Technical), new ModelField("data.items[].levelName", DataClass.Technical)]);

    internal static readonly ChainStepResult[] Steps = [Doors, Walls, Rooms, Sheets, Views];

    [Fact]
    public void Without_operators_every_row_is_returned_whole_with_its_model_fields()
    {
        ChainReturnResult result = Evaluate(new ChainReturnSpec { From = "$2.data.items" });

        Ids(result, "rows", "element.id").Should().Equal(10, 11, 12, 13);
        result.Data.GetProperty("total").GetInt32().Should().Be(4);
        result.Data.GetProperty("returned").GetInt32().Should().Be(4);
        result.Data.GetProperty("truncated").GetBoolean().Should().BeFalse();
        result.ModelFields.Should().BeEquivalentTo(new[]
        {
            new ModelField("rows[].name", DataClass.Technical),
            new ModelField("rows[].typeName", DataClass.Technical),
            new ModelField("rows[].levelName", DataClass.Technical),
        });
    }

    [Fact]
    public void Wildcard_from_reaches_nested_rows()
    {
        ChainReturnResult result = Evaluate(new ChainReturnSpec { From = "$4.data.items[*].viewIds[*]" });

        result.Data.GetProperty("rows").EnumerateArray().Select(e => e.GetInt64()).Should().Equal(30, 31, 33);
    }

    [Fact]
    public void From_must_reach_an_array_and_name_an_existing_step()
    {
        Action notArray = () => Evaluate(new ChainReturnSpec { From = "$1.modelVersion" });
        Action noStep = () => Evaluate(new ChainReturnSpec { From = "$6.data.items" });
        Action zero = () => Evaluate(new ChainReturnSpec { From = "$0.data.items" });
        Action notReference = () => Evaluate(new ChainReturnSpec { From = "data.items" });
        Action missing = () => Evaluate(new ChainReturnSpec { From = "$1.data.nothing" });

        foreach (Action act in new[] { notArray, noStep, zero, notReference, missing })
        {
            act.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.InvalidArguments);
        }
    }

    [Fact]
    public void Inner_join_and_where_on_a_constant_answer_doors_in_walls_of_type_x_without_fire_rating()
    {
        ChainReturnResult result = Evaluate(new ChainReturnSpec
        {
            From = "$1.data.items",
            Joins = [new ChainJoin("$2.data.items", "hostId", "element.id", "host")],
            Where =
            [
                new ChainCondition("host.typeName", ChainComparison.Eq, Value: Json("\"Type X\"")),
                new ChainCondition("fireRating", ChainComparison.Missing),
            ],
            Select = ["element.id", "name", "host.name"],
        });

        JsonElement rows = result.Data.GetProperty("rows");
        rows.GetArrayLength().Should().Be(2);
        rows[0].GetProperty("element").GetProperty("id").GetInt64().Should().Be(3);
        rows[0].GetProperty("host").GetProperty("name").GetString().Should().Be("Wall 10");
        rows[1].GetProperty("element").GetProperty("id").GetInt64().Should().Be(4);
        result.ModelFields.Should().BeEquivalentTo(new[]
        {
            new ModelField("rows[].name", DataClass.Technical),
            new ModelField("rows[].host.name", DataClass.Technical),
        });
    }

    [Fact]
    public void Inner_join_drops_rows_without_match_or_with_a_null_key_and_repeats_rows_with_several_matches()
    {
        ChainStepResult duplicated = new(
            Json("""{ "data": { "items": [ { "id": 10, "tag": "a" }, { "id": 10, "tag": "b" }, { "id": 11, "tag": "c" } ] } }"""),
            []);

        ChainReturnResult result = ChainReturnEvaluator.Evaluate(
            new ChainReturnSpec { From = "$1.data.items", Joins = [new ChainJoin("$2.data.items", "hostId", "id", "w")], Select = ["element.id", "w.tag"] },
            [Doors, duplicated],
            PrivacyLevel.Protected);

        result.Data.GetProperty("rows").EnumerateArray()
            .Select(r => r.GetProperty("element").GetProperty("id").GetInt64() + ":" + r.GetProperty("w").GetProperty("tag").GetString())
            .Should().Equal("1:a", "1:b", "2:c", "3:a", "3:b");
    }

    [Fact]
    public void Left_join_keeps_unmatched_rows_once_with_null_joined_fields()
    {
        ChainReturnResult result = Evaluate(new ChainReturnSpec
        {
            From = "$1.data.items",
            Joins = [new ChainJoin("$2.data.items[*]", "hostId", "element.id", "host", ChainJoinKind.Left)],
            Select = ["element.id", "host.levelId"],
        });

        JsonElement rows = result.Data.GetProperty("rows");
        rows.GetArrayLength().Should().Be(5);
        rows[4].GetProperty("host").GetProperty("levelId").ValueKind.Should().Be(JsonValueKind.Null);
        rows[3].GetProperty("host").GetProperty("levelId").GetInt64().Should().Be(200);
    }

    [Fact]
    public void Left_join_without_select_nests_the_joined_row_under_its_alias()
    {
        ChainReturnResult result = Evaluate(new ChainReturnSpec
        {
            From = "$1.data.items",
            Joins = [new ChainJoin("$2.data.items", "hostId", "element.id", "host", ChainJoinKind.Left)],
            Limit = 5,
        });

        JsonElement rows = result.Data.GetProperty("rows");
        rows[0].GetProperty("host").GetProperty("typeName").GetString().Should().Be("Type X");
        rows[4].GetProperty("host").ValueKind.Should().Be(JsonValueKind.Null);
        result.ModelFields.Should().Contain(new ModelField("rows[].host.typeName", DataClass.Technical));
        result.ModelFields.Should().Contain(new ModelField("rows[].comment", DataClass.FreeText));
        result.ModelFields.Should().NotContain(f => f.Path.StartsWith("document", StringComparison.Ordinal));
    }

    [Fact]
    public void Anti_join_answers_views_not_on_a_sheet_grouped_by_level()
    {
        ChainReturnResult result = Evaluate(new ChainReturnSpec
        {
            From = "$5.data.items",
            Joins = [new ChainJoin("$4.data.items[*].viewIds[*]", "element.id", ".", "placed", ChainJoinKind.Anti)],
            GroupBy = ["levelName"],
            Count = true,
        });

        JsonElement groups = result.Data.GetProperty("groups");
        groups.GetArrayLength().Should().Be(1);
        groups[0].GetProperty("key").GetProperty("levelName").GetString().Should().Be("LEVEL 1");
        groups[0].GetProperty("count").GetInt32().Should().Be(2);
        result.ModelFields.Should().BeEquivalentTo(new[] { new ModelField("groups[].key.levelName", DataClass.Technical) });
    }

    [Fact]
    public void Anti_join_adds_no_field_to_whole_rows()
    {
        ChainReturnResult result = Evaluate(new ChainReturnSpec
        {
            From = "$5.data.items",
            Joins = [new ChainJoin("$4.data.items[*].viewIds[*]", "element.id", ".", "placed", ChainJoinKind.Anti)],
        });

        Ids(result, "rows", "element.id").Should().Equal(32, 34);
        result.Data.GetProperty("rows")[0].TryGetProperty("placed", out _).Should().BeFalse();
    }

    [Fact]
    public void A_later_join_can_use_the_alias_of_an_earlier_one()
    {
        ChainStepResult levels = new(Json("""{ "data": { "items": [ { "id": 100, "elevation": 0 }, { "id": 200, "elevation": 3.5 } ] } }"""), []);

        ChainReturnResult result = ChainReturnEvaluator.Evaluate(
            new ChainReturnSpec
            {
                From = "$1.data.items",
                Joins = [new ChainJoin("$2.data.items", "hostId", "element.id", "host"), new ChainJoin("$3.data.items", "host.levelId", "id", "level")],
                Where = [new ChainCondition("level.elevation", ChainComparison.Gt, Value: Json("1"))],
                Select = ["element.id"],
            },
            [Doors, Walls, levels],
            PrivacyLevel.Protected);

        Ids(result, "rows", "element.id").Should().Equal(4);
    }

    [Fact]
    public void Join_key_types_compare_by_value_numbers_and_strings_never_equal()
    {
        ChainStepResult keys = new(Json("""{ "data": { "items": [ { "id": 10.0, "t": "num" }, { "id": "11", "t": "text" } ] } }"""), []);

        ChainReturnResult result = ChainReturnEvaluator.Evaluate(
            new ChainReturnSpec { From = "$1.data.items", Joins = [new ChainJoin("$2.data.items", "hostId", "id", "k")], Select = ["element.id", "k.t"] },
            [Doors, keys],
            PrivacyLevel.Protected);

        Ids(result, "rows", "element.id").Should().Equal(1, 3);
    }

    [Fact]
    public void Masked_join_keys_are_incomparable_and_counted()
    {
        ChainStepResult masked = new(Json("""{ "data": { "items": [ { "key": "[MASKED:FreeText:4]", "n": 1 }, { "key": "abcd", "n": 2 } ] } }"""), []);
        ChainStepResult lookup = new(Json("""{ "data": { "items": [ { "key": "[MASKED:FreeText:4]" }, { "key": "abcd" } ] } }"""), []);

        ChainReturnResult result = ChainReturnEvaluator.Evaluate(
            new ChainReturnSpec { From = "$1.data.items", Joins = [new ChainJoin("$2.data.items", "key", "key", "m")], Select = ["n"] },
            [masked, lookup],
            PrivacyLevel.Protected);

        result.Data.GetProperty("rows").EnumerateArray().Select(r => r.GetProperty("n").GetInt32()).Should().Equal(2);
        result.Data.GetProperty("incomparable").GetInt32().Should().Be(2, "one masked key on each side");
    }

    [Theory]
    [InlineData("", "missing alias")]
    [InlineData("1host", "not an identifier")]
    [InlineData("host", "duplicate alias")]
    public void Join_aliases_must_be_new_identifiers(string secondAlias, string because)
    {
        Action act = () => Evaluate(new ChainReturnSpec
        {
            From = "$1.data.items",
            Joins = [new ChainJoin("$2.data.items", "hostId", "element.id", "host"), new ChainJoin("$2.data.items", "hostId", "element.id", secondAlias)],
        });

        act.Should().Throw<BimproxyException>(because).Which.Message.Should().Contain("return.join[1].as");
    }

    [Theory]
    [InlineData(ChainComparison.Eq, "0.9", new long[] { 1 })]
    [InlineData(ChainComparison.Ne, "0.9", new long[] { 2, 3, 5 })]
    [InlineData(ChainComparison.Lt, "1.0", new long[] { 1, 3 })]
    [InlineData(ChainComparison.Le, "1.0", new long[] { 1, 3, 5 })]
    [InlineData(ChainComparison.Gt, "0.9", new long[] { 2, 5 })]
    [InlineData(ChainComparison.Ge, "0.9", new long[] { 1, 2, 5 })]
    public void Numeric_comparisons_with_a_constant(ChainComparison op, string constant, long[] expected)
    {
        ChainReturnResult result = Evaluate(new ChainReturnSpec
        {
            From = "$1.data.items",
            Where = [new ChainCondition("width", op, Value: Json(constant))],
        });

        Ids(result, "rows", "element.id").Should().Equal(expected);
        result.Data.GetProperty("incomparable").GetInt32().Should().Be(1, "door 4 has a text width");
    }

    [Fact]
    public void String_and_boolean_equality_is_ordinal()
    {
        ChainStepResult flags = new(Json("""{ "data": { "items": [ { "id": 1, "on": true, "name": "a" }, { "id": 2, "on": false, "name": "A" } ] } }"""), []);

        Ids(Evaluate(Where(flags, new ChainCondition("on", ChainComparison.Eq, Value: Json("true")))), "rows", "id").Should().Equal(1);
        Ids(Evaluate(Where(flags, new ChainCondition("on", ChainComparison.Ne, Value: Json("true")))), "rows", "id").Should().Equal(2);
        Ids(Evaluate(Where(flags, new ChainCondition("name", ChainComparison.Eq, Value: Json("\"A\"")))), "rows", "id").Should().Equal(2);
        Ids(Evaluate(Where(flags, new ChainCondition("name", ChainComparison.Ne, Value: Json("\"A\"")))), "rows", "id").Should().Equal(1);
    }

    [Fact]
    public void Exists_and_missing_treat_absent_null_and_empty_text_as_missing()
    {
        Ids(Evaluate(new ChainReturnSpec { From = "$1.data.items", Where = [new ChainCondition("fireRating", ChainComparison.Missing)] }), "rows", "element.id")
            .Should().Equal(2, 3, 4);
        Ids(Evaluate(new ChainReturnSpec { From = "$1.data.items", Where = [new ChainCondition("fireRating", ChainComparison.Exists)] }), "rows", "element.id")
            .Should().Equal(1, 5);
    }

    [Fact]
    public void A_mask_of_an_empty_text_is_missing_and_a_mask_of_a_text_exists()
    {
        ChainStepResult masked = new(Json("""{ "data": { "items": [ { "id": 1, "c": "[MASKED:FreeText:0]" }, { "id": 2, "c": "[MASKED:FreeText:9]" } ] } }"""), []);

        Ids(Evaluate(Where(masked, new ChainCondition("c", ChainComparison.Missing))), "rows", "id").Should().Equal(1);
        Ids(Evaluate(Where(masked, new ChainCondition("c", ChainComparison.Exists))), "rows", "id").Should().Equal(2);
    }

    [Fact]
    public void Missing_or_null_operands_never_satisfy_a_comparison_and_are_not_counted_as_incomparable()
    {
        ChainReturnResult equal = Evaluate(new ChainReturnSpec { From = "$1.data.items", Where = [new ChainCondition("fireRating", ChainComparison.Ne, Value: Json("\"EI30\""))] });

        Ids(equal, "rows", "element.id").Should().Equal(2, 5);
        equal.Data.GetProperty("incomparable").GetInt32().Should().Be(0);
    }

    [Fact]
    public void Field_against_field_with_relative_tolerance_answers_rooms_off_programme_by_more_than_two_percent()
    {
        ChainReturnResult result = Evaluate(new ChainReturnSpec
        {
            From = "$3.data.items",
            Where = [new ChainCondition("area", ChainComparison.Ne, OtherField: "programArea", Tolerance: new ChainTolerance(null, 0.02m))],
            Select = ["number", "area"],
        });

        result.Data.GetProperty("rows").EnumerateArray().Select(r => r.GetProperty("number").GetString()).Should().Equal("R3", "R4");
        result.Data.GetProperty("incomparable").GetInt32().Should().Be(1, "R6 has a masked area");
        result.ModelFields.Should().BeEquivalentTo(new[] { new ModelField("rows[].number", DataClass.Technical) });
    }

    [Theory]
    [InlineData(ChainComparison.Eq, "2", new long[] { 20, 21 })]
    [InlineData(ChainComparison.Eq, "1.99", new long[] { 20 })]
    [InlineData(ChainComparison.Ne, "2", new long[] { 22, 23 })]
    [InlineData(ChainComparison.Lt, "2.5", new long[] { })]
    [InlineData(ChainComparison.Lt, "2.49", new long[] { 23 })]
    [InlineData(ChainComparison.Le, "2", new long[] { 20, 21, 23 })]
    [InlineData(ChainComparison.Gt, "2", new long[] { 22 })]
    [InlineData(ChainComparison.Gt, "2.5", new long[] { })]
    [InlineData(ChainComparison.Ge, "2.5", new long[] { 20, 21, 22, 23 })]
    [InlineData(ChainComparison.Ge, "2.49", new long[] { 20, 21, 22 })]
    public void Absolute_tolerance_boundaries_are_inclusive_for_eq_and_exact(ChainComparison op, string tolerance, long[] expected)
    {
        ChainReturnResult result = Evaluate(new ChainReturnSpec
        {
            From = "$3.data.items",
            Where = [new ChainCondition("area", op, OtherField: "programArea", Tolerance: new ChainTolerance(decimal.Parse(tolerance, System.Globalization.CultureInfo.InvariantCulture), null))],
        });

        Ids(result, "rows", "id").Should().Equal(expected);
    }

    [Fact]
    public void Relative_tolerance_is_a_share_of_the_right_operand_and_its_boundary_is_exact()
    {
        ChainReturnResult result = Evaluate(new ChainReturnSpec
        {
            From = "$3.data.items",
            Where = [new ChainCondition("area", ChainComparison.Eq, Value: Json("100"), Tolerance: new ChainTolerance(null, 0.025m))],
        });

        Ids(result, "rows", "id").Should().Equal(20, 21, 22, 23);
    }

    [Fact]
    public void Text_against_number_and_ordering_of_texts_are_incomparable()
    {
        ChainReturnResult textVsNumber = Evaluate(new ChainReturnSpec { From = "$3.data.items", Where = [new ChainCondition("number", ChainComparison.Eq, OtherField: "area")] });
        ChainReturnResult textOrder = Evaluate(new ChainReturnSpec { From = "$1.data.items", Where = [new ChainCondition("name", ChainComparison.Lt, OtherField: "comment")] });

        textVsNumber.Data.GetProperty("rows").GetArrayLength().Should().Be(0);
        textVsNumber.Data.GetProperty("incomparable").GetInt32().Should().Be(6);
        textOrder.Data.GetProperty("rows").GetArrayLength().Should().Be(0);
        textOrder.Data.GetProperty("incomparable").GetInt32().Should().Be(5, "texts are not ordered and door 4's comment is masked");
    }

    [Fact]
    public void Several_conditions_must_all_hold()
    {
        ChainReturnResult result = Evaluate(new ChainReturnSpec
        {
            From = "$2.data.items",
            Where =
            [
                new ChainCondition("typeName", ChainComparison.Eq, Value: Json("\"Type X\"")),
                new ChainCondition("length", ChainComparison.Ge, Value: Json("3")),
            ],
        });

        Ids(result, "rows", "element.id").Should().Equal(10, 12);
    }

    [Theory]
    [InlineData("""{ "field": "width", "op": "exists", "value": 1 }""")]
    [InlineData("""{ "field": "width", "op": "eq" }""")]
    [InlineData("""{ "field": "width", "op": "eq", "value": 1, "otherField": "width" }""")]
    [InlineData("""{ "field": "width", "op": "lt", "value": "a" }""")]
    [InlineData("""{ "field": "width", "op": "eq", "value": [1] }""")]
    [InlineData("""{ "field": "width", "op": "eq", "value": {} }""")]
    [InlineData("""{ "field": "width", "op": "eq", "value": "[MASKED:FreeText:3]" }""")]
    [InlineData("""{ "field": "width", "op": "eq", "value": 1, "tolerance": {} }""")]
    [InlineData("""{ "field": "width", "op": "eq", "value": 1, "tolerance": { "absolute": 1, "relative": 1 } }""")]
    [InlineData("""{ "field": "width", "op": "eq", "value": 1, "tolerance": { "absolute": -1 } }""")]
    [InlineData("""{ "field": "width", "op": "eq", "value": 1, "tolerance": { "relative": 1000000001 } }""")]
    [InlineData("""{ "field": "name", "op": "eq", "value": "a", "tolerance": { "absolute": 1 } }""")]
    [InlineData("""{ "field": "", "op": "eq", "value": 1 }""")]
    [InlineData("""{ "field": "a..b", "op": "eq", "value": 1 }""")]
    [InlineData("""{ "field": "a[*]", "op": "eq", "value": 1 }""")]
    [InlineData("""{ "field": "$1.data", "op": "eq", "value": 1 }""")]
    public void Invalid_conditions_are_refused_before_any_row_is_read(string condition)
    {
        Action act = () => Evaluate(ChainReturnSpec.Parse(Json("{ \"from\": \"$1.data.items\", \"where\": [" + condition + "] }")));

        act.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.InvalidArguments);
    }

    [Fact]
    public void Group_by_with_count_sum_min_and_max_answers_wall_length_by_type_and_level()
    {
        ChainReturnResult result = Evaluate(new ChainReturnSpec
        {
            From = "$2.data.items",
            GroupBy = ["typeName", "levelName"],
            Count = true,
            Sum = ["length"],
            Min = ["length"],
            Max = ["length"],
        });

        JsonElement groups = result.Data.GetProperty("groups");
        groups.GetArrayLength().Should().Be(3);
        JsonElement first = groups[0];
        first.GetProperty("key").GetProperty("typeName").GetString().Should().Be("Type X");
        first.GetProperty("key").GetProperty("levelName").GetString().Should().Be("LEVEL 1");
        first.GetProperty("count").GetInt32().Should().Be(1);
        JsonElement third = groups[2];
        third.GetProperty("key").GetProperty("levelName").GetString().Should().Be("LEVEL 2");
        third.GetProperty("count").GetInt32().Should().Be(2);
        third.GetProperty("sum").GetProperty("length").GetRawText().Should().Be("4.25");
        third.GetProperty("min").GetProperty("length").GetRawText().Should().Be("1.25");
        third.GetProperty("max").GetProperty("length").GetRawText().Should().Be("3.0");
        result.Data.GetProperty("total").GetInt32().Should().Be(3);
        result.ModelFields.Should().BeEquivalentTo(new[]
        {
            new ModelField("groups[].key.typeName", DataClass.Technical),
            new ModelField("groups[].key.levelName", DataClass.Technical),
        });
    }

    [Fact]
    public void Group_by_nested_fields_mirrors_their_path_and_keeps_null_keys()
    {
        ChainReturnResult result = Evaluate(new ChainReturnSpec
        {
            From = "$1.data.items",
            Joins = [new ChainJoin("$2.data.items", "hostId", "element.id", "host", ChainJoinKind.Left)],
            GroupBy = ["host.levelName"],
            Count = true,
        });

        JsonElement groups = result.Data.GetProperty("groups");
        groups.EnumerateArray().Select(g => g.GetProperty("key").GetProperty("host").GetProperty("levelName").ValueKind == JsonValueKind.Null
                ? "null"
                : g.GetProperty("key").GetProperty("host").GetProperty("levelName").GetString())
            .Should().Equal("LEVEL 1", "LEVEL 2", "null");
        groups.EnumerateArray().Select(g => g.GetProperty("count").GetInt32()).Should().Equal(3, 1, 1);
        result.ModelFields.Should().BeEquivalentTo(new[] { new ModelField("groups[].key.host.levelName", DataClass.Technical) });
    }

    [Fact]
    public void Group_by_numbers_merges_equal_values_and_masked_keys_are_incomparable()
    {
        ChainStepResult values = new(Json("""{ "data": { "items": [ { "k": 1, "v": 1 }, { "k": 1.0, "v": 2 }, { "k": "[MASKED:FreeText:2]", "v": 4 }, { "k": [1], "v": 8 } ] } }"""), []);

        ChainReturnResult result = Evaluate(new ChainReturnSpec { From = "$1.data.items", GroupBy = ["k"], Sum = ["v"] }, values);

        JsonElement groups = result.Data.GetProperty("groups");
        groups.GetArrayLength().Should().Be(1);
        groups[0].GetProperty("key").GetProperty("k").GetRawText().Should().Be("1");
        groups[0].GetProperty("sum").GetProperty("v").GetRawText().Should().Be("3");
        groups[0].TryGetProperty("count", out _).Should().BeFalse("count was not asked");
        result.Data.GetProperty("incomparable").GetInt32().Should().Be(2);
    }

    [Fact]
    public void Aggregates_skip_and_count_missing_and_non_numeric_values()
    {
        ChainReturnResult result = Evaluate(new ChainReturnSpec { From = "$1.data.items", Sum = ["width"], Min = ["width"], Max = ["width"], Count = true });

        result.Data.GetProperty("count").GetInt32().Should().Be(5);
        result.Data.GetProperty("sum").GetProperty("width").GetRawText().Should().Be("3.9");
        result.Data.GetProperty("min").GetProperty("width").GetRawText().Should().Be("0.8");
        result.Data.GetProperty("max").GetProperty("width").GetRawText().Should().Be("1.2");
        result.Data.GetProperty("skippedValues").GetInt32().Should().Be(3, "door 4's text width is skipped by sum, min and max");
        result.ModelFields.Should().BeEmpty("computed numbers are Technical");
    }

    [Fact]
    public void Totals_over_no_row_are_zero_and_null()
    {
        ChainReturnResult result = Evaluate(new ChainReturnSpec
        {
            From = "$1.data.items",
            Where = [new ChainCondition("width", ChainComparison.Gt, Value: Json("100"))],
            Count = true,
            Sum = ["width"],
            Min = ["width"],
            Max = ["width"],
        });

        result.Data.GetProperty("count").GetInt32().Should().Be(0);
        result.Data.GetProperty("sum").GetProperty("width").GetRawText().Should().Be("0");
        result.Data.GetProperty("min").GetProperty("width").ValueKind.Should().Be(JsonValueKind.Null);
        result.Data.GetProperty("max").GetProperty("width").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Fact]
    public void Sums_are_exact_for_decimal_values_and_fall_back_to_double_beyond_decimal()
    {
        ChainStepResult tenths = new(Json("""{ "data": { "items": [ { "v": 0.1 }, { "v": 0.2 } ] } }"""), []);
        ChainStepResult huge = new(Json("""{ "data": { "items": [ { "v": 1e300 }, { "v": 1e300 } ] } }"""), []);
        ChainStepResult overflow = new(Json("""{ "data": { "items": [ { "v": 1e308 }, { "v": 1e308 } ] } }"""), []);

        Evaluate(new ChainReturnSpec { From = "$1.data.items", Sum = ["v"] }, tenths).Data.GetProperty("sum").GetProperty("v").GetRawText().Should().Be("0.3");
        Evaluate(new ChainReturnSpec { From = "$1.data.items", Sum = ["v"] }, huge).Data.GetProperty("sum").GetProperty("v").GetDouble().Should().Be(2e300);
        Evaluate(new ChainReturnSpec { From = "$1.data.items", Sum = ["v"] }, overflow).Data.GetProperty("sum").GetProperty("v").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Fact]
    public void Limit_cuts_rows_and_groups_and_reports_the_total()
    {
        ChainReturnResult rows = Evaluate(new ChainReturnSpec { From = "$1.data.items", Select = ["element.id"], Limit = 2 });
        ChainReturnResult groups = Evaluate(new ChainReturnSpec { From = "$2.data.items", GroupBy = ["levelId"], Limit = 1 });

        Ids(rows, "rows", "element.id").Should().Equal(1, 2);
        rows.Data.GetProperty("total").GetInt32().Should().Be(5);
        rows.Data.GetProperty("returned").GetInt32().Should().Be(2);
        rows.Data.GetProperty("truncated").GetBoolean().Should().BeTrue();
        groups.Data.GetProperty("groups").GetArrayLength().Should().Be(1);
        groups.Data.GetProperty("total").GetInt32().Should().Be(2);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(BimproxyLimits.MaxChainItemsPerStep + 1)]
    public void Limit_out_of_range_is_refused(int limit)
    {
        Action act = () => Evaluate(new ChainReturnSpec { From = "$1.data.items", Limit = limit });

        act.Should().Throw<BimproxyException>().Which.Message.Should().Contain("return.limit");
    }

    [Fact]
    public void Select_mirrors_nested_paths_writes_null_for_missing_fields_and_copies_whole_objects()
    {
        ChainReturnResult result = Evaluate(new ChainReturnSpec { From = "$1.data.items", Select = ["element", "fireRating", "comment"], Limit = 5 });

        JsonElement rows = result.Data.GetProperty("rows");
        rows[0].GetProperty("element").GetProperty("id").GetInt64().Should().Be(1);
        rows[3].GetProperty("fireRating").ValueKind.Should().Be(JsonValueKind.Null);
        result.ModelFields.Should().BeEquivalentTo(new[]
        {
            new ModelField("rows[].fireRating", DataClass.Technical),
            new ModelField("rows[].comment", DataClass.FreeText),
        });
    }

    [Fact]
    public void Selecting_a_joined_row_whole_propagates_every_model_field_under_it()
    {
        ChainReturnResult result = Evaluate(new ChainReturnSpec
        {
            From = "$1.data.items",
            Joins = [new ChainJoin("$2.data.items", "hostId", "element.id", "host")],
            Select = ["element.id", "host"],
        });

        result.ModelFields.Should().BeEquivalentTo(new[]
        {
            new ModelField("rows[].host.name", DataClass.Technical),
            new ModelField("rows[].host.typeName", DataClass.Technical),
            new ModelField("rows[].host.levelName", DataClass.Technical),
        });
    }

    [Theory]
    [InlineData("""{ "select": ["element", "element.id"] }""")]
    [InlineData("""{ "select": ["name", "name"] }""")]
    [InlineData("""{ "select": ["parameters[0].value"] }""")]
    [InlineData("""{ "select": ["."] }""")]
    [InlineData("""{ "select": ["name"], "groupBy": ["name"] }""")]
    [InlineData("""{ "select": ["name"], "count": true }""")]
    [InlineData("""{ "sum": ["."] }""")]
    [InlineData("""{ "groupBy": ["a[0]"] }""")]
    public void Invalid_output_fields_are_refused(string clause)
    {
        string json = clause.Replace("{ ", "{ \"from\": \"$1.data.items\", ", StringComparison.Ordinal);

        Action act = () => Evaluate(ChainReturnSpec.Parse(Json(json)));

        act.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.InvalidArguments);
    }

    [Fact]
    public void Rows_that_are_not_objects_need_a_select_to_carry_joined_rows()
    {
        Action act = () => Evaluate(new ChainReturnSpec
        {
            From = "$4.data.items[*].viewIds[*]",
            Joins = [new ChainJoin("$5.data.items", ".", "element.id", "view")],
        });

        act.Should().Throw<BimproxyException>().Which.Message.Should().Contain("select");
    }

    [Fact]
    public void Rows_of_scalars_can_be_joined_with_the_self_field_and_selected()
    {
        ChainReturnResult result = Evaluate(new ChainReturnSpec
        {
            From = "$4.data.items[*].viewIds[*]",
            Joins = [new ChainJoin("$5.data.items", ".", "element.id", "view")],
            Select = ["view.name"],
        });

        result.Data.GetProperty("rows").EnumerateArray().Select(r => r.GetProperty("view").GetProperty("name").GetString())
            .Should().Equal("Plan 1", "Plan 2", "Section");
        result.ModelFields.Should().BeEquivalentTo(new[] { new ModelField("rows[].view.name", DataClass.Technical) });
    }

    [Fact]
    public void Strict_refuses_comparisons_joins_and_groups_on_free_text()
    {
        ChainReturnSpec[] refused =
        [
            new() { From = "$1.data.items", Where = [new ChainCondition("comment", ChainComparison.Eq, Value: Json("\"old\""))] },
            new() { From = "$1.data.items", Where = [new ChainCondition("name", ChainComparison.Ne, OtherField: "comment")] },
            new() { From = "$1.data.items", Joins = [new ChainJoin("$1.data.items", "comment", "name", "self")] },
            new() { From = "$1.data.items", Joins = [new ChainJoin("$1.data.items", "name", "comment", "self")] },
            new() { From = "$1.data.items", GroupBy = ["comment"] },
        ];

        foreach (ChainReturnSpec spec in refused)
        {
            Action strict = () => ChainReturnEvaluator.Evaluate(spec, Steps, PrivacyLevel.Strict);
            strict.Should().Throw<BimproxyException>().Which.Message.Should().Contain("free text");

            Action protectedLevel = () => ChainReturnEvaluator.Evaluate(spec, Steps, PrivacyLevel.Protected);
            protectedLevel.Should().NotThrow();
        }
    }

    [Fact]
    public void Strict_allows_presence_tests_selection_and_comparisons_on_other_classes()
    {
        ChainReturnResult result = ChainReturnEvaluator.Evaluate(
            new ChainReturnSpec
            {
                From = "$1.data.items",
                Where = [new ChainCondition("comment", ChainComparison.Exists), new ChainCondition("name", ChainComparison.Ne, Value: Json("\"Door E\""))],
                Select = ["element.id", "comment"],
            },
            Steps,
            PrivacyLevel.Strict);

        Ids(result, "rows", "element.id").Should().Equal(1, 3, 4);
        result.ModelFields.Should().ContainSingle().Which.Should().Be(new ModelField("rows[].comment", DataClass.FreeText));
    }

    [Fact]
    public void Strict_refusal_applies_to_free_text_reached_inside_a_declared_field_and_to_the_most_protective_class()
    {
        ChainStepResult nested = new(
            Json("""{ "data": { "items": [ { "notes": { "text": "a" }, "label": "b" } ] } }"""),
            [new ModelField("data.items[].notes", DataClass.FreeText), new ModelField("data.items[].label", DataClass.Technical), new ModelField("data.items[].label", DataClass.FreeText)]);

        Action inside = () => ChainReturnEvaluator.Evaluate(
            new ChainReturnSpec { From = "$1.data.items", Where = [new ChainCondition("notes.text", ChainComparison.Eq, Value: Json("\"a\""))] },
            [nested],
            PrivacyLevel.Strict);
        Action twice = () => ChainReturnEvaluator.Evaluate(
            new ChainReturnSpec { From = "$1.data.items", GroupBy = ["label"] },
            [nested],
            PrivacyLevel.Strict);

        inside.Should().Throw<BimproxyException>();
        twice.Should().Throw<BimproxyException>();
    }

    [Fact]
    public void Dictionary_model_fields_with_a_star_propagate_to_rows()
    {
        ChainStepResult types = new(
            Json("""{ "data": { "types": { "7": { "name": "T7", "familyName": "F" } }, "items": [ { "id": 1, "typeId": 7 } ] } }"""),
            [new ModelField("data.types.*.name", DataClass.Technical), new ModelField("data.types.*.familyName", DataClass.Technical)]);

        ChainReturnResult whole = Evaluate(new ChainReturnSpec { From = "$1.data.items", Select = ["id"] }, types);
        ChainReturnResult nested = ChainReturnEvaluator.Evaluate(
            new ChainReturnSpec { From = "$1.data[*]", Select = ["types"] },
            [new ChainStepResult(Json("""{ "data": [ { "types": { "7": { "name": "T7" } } } ] }"""), [new ModelField("data[].types.*.name", DataClass.Technical)])],
            PrivacyLevel.Protected);

        whole.ModelFields.Should().BeEmpty();
        nested.ModelFields.Should().BeEquivalentTo(new[] { new ModelField("rows[].types.*.name", DataClass.Technical) });
    }

    [Fact]
    public void Join_producing_more_rows_than_the_item_cap_is_limit_exceeded()
    {
        string many = string.Join(",", Enumerable.Range(0, 150).Select(_ => "{\"k\":1}"));
        ChainStepResult side = new(Json("{\"data\":{\"items\":[" + many + "]}}"), []);

        Action act = () => ChainReturnEvaluator.Evaluate(
            new ChainReturnSpec { From = "$1.data.items", Joins = [new ChainJoin("$1.data.items", "k", "k", "other")] },
            [side],
            PrivacyLevel.Protected);

        act.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.LimitExceeded);
    }

    [Fact]
    public void A_source_with_more_rows_than_the_item_cap_is_limit_exceeded()
    {
        string many = string.Join(",", Enumerable.Range(0, BimproxyLimits.MaxChainItemsPerStep + 1).Select(_ => "0"));
        ChainStepResult big = new(Json("{\"data\":{\"items\":[" + many + "]}}"), []);

        Action plain = () => Evaluate(new ChainReturnSpec { From = "$1.data.items" }, big);
        Action wildcard = () => Evaluate(new ChainReturnSpec { From = "$1.data.items[*]" }, big);

        plain.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.LimitExceeded);
        wildcard.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.LimitExceeded);
    }

    [Fact]
    public void Empty_sources_give_empty_rows_and_groups()
    {
        ChainStepResult empty = new(Json("""{ "data": { "items": [] } }"""), []);

        Evaluate(new ChainReturnSpec { From = "$1.data.items" }, empty).Data.GetProperty("rows").GetArrayLength().Should().Be(0);
        Evaluate(new ChainReturnSpec { From = "$1.data.items", GroupBy = ["a"] }, empty).Data.GetProperty("groups").GetArrayLength().Should().Be(0);
        Evaluate(new ChainReturnSpec { From = "$1.data.items[*]" }, empty).Data.GetProperty("total").GetInt32().Should().Be(0);
    }

    [Fact]
    public void Evaluation_is_deterministic()
    {
        var spec = new ChainReturnSpec
        {
            From = "$1.data.items",
            Joins = [new ChainJoin("$2.data.items", "hostId", "element.id", "host", ChainJoinKind.Left)],
            GroupBy = ["host.typeName"],
            Count = true,
            Sum = ["width"],
        };

        string first = Evaluate(spec).Data.GetRawText();
        for (int i = 0; i < 5; i++)
        {
            Evaluate(spec).Data.GetRawText().Should().Be(first);
        }
    }

    internal static JsonElement Json(string json)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    private static ChainReturnResult Evaluate(ChainReturnSpec spec) =>
        ChainReturnEvaluator.Evaluate(spec, Steps, PrivacyLevel.Protected);

    private static ChainReturnResult Evaluate(ChainReturnSpec spec, ChainStepResult only) =>
        ChainReturnEvaluator.Evaluate(spec, [only], PrivacyLevel.Protected);

    private static ChainReturnResult Evaluate((ChainReturnSpec Spec, ChainStepResult Step) input) =>
        Evaluate(input.Spec, input.Step);

    private static (ChainReturnSpec Spec, ChainStepResult Step) Where(ChainStepResult step, ChainCondition condition) =>
        (new ChainReturnSpec { From = "$1.data.items", Where = [condition] }, step);

    private static List<long> Ids(ChainReturnResult result, string array, string path)
    {
        var ids = new List<long>();
        foreach (JsonElement row in result.Data.GetProperty(array).EnumerateArray())
        {
            JsonElement value = row;
            foreach (string name in path.Split('.'))
            {
                value = value.GetProperty(name);
            }

            ids.Add(value.GetInt64());
        }

        return ids;
    }
}
