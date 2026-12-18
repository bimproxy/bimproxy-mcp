// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Meta;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Writes;

namespace BIMproxy.Core.Tests.Writes;

public sealed class BatchReferenceResolverTests
{
    private static readonly Dictionary<string, ToolDescriptor> Catalog =
        ToolCatalog.All.ToDictionary(d => d.Name, StringComparer.Ordinal);

    private static ToolDescriptor? Resolve(string name) =>
        Catalog.TryGetValue(name, out ToolDescriptor? descriptor) ? descriptor : null;

    [Fact]
    public void Validate_rejects_empty_or_null_operations()
    {
        Action empty = () => BatchReferenceResolver.ValidateOperations([], Resolve);
        Action missing = () => BatchReferenceResolver.ValidateOperations(null, Resolve);

        empty.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.InvalidArguments);
        missing.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.InvalidArguments);
    }

    [Fact]
    public void Validate_enforces_maximum_of_100_operations()
    {
        List<ExecuteBatchOperation> hundred = Enumerable.Range(0, ExecuteBatchTool.MaxOperations)
            .Select(i => MakeOp("create_level", $"{{\"name\":\"L{i}\",\"elevation\":{i}}}"))
            .ToList();
        BatchReferenceResolver.ValidateOperations(hundred, Resolve).Should().HaveCount(100);

        List<ExecuteBatchOperation> tooMany = [.. hundred, MakeOp("create_level", "{\"name\":\"L100\",\"elevation\":100}")];
        Action act = () => BatchReferenceResolver.ValidateOperations(tooMany, Resolve);
        act.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.InvalidArguments);
    }

    [Theory]
    [InlineData("create_grid")]
    [InlineData("modify_wall")]
    [InlineData("rename_elements")]
    [InlineData("create_view")]
    public void Validate_accepts_write_tools_of_optional_toolsets_inside_a_batch(string optionalWriteTool)
    {
        ToolDescriptor descriptor = Resolve(optionalWriteTool)!;
        descriptor.Toolset.Should().NotBe(Toolsets.Core, "the batch accepts any toolset (ADR 0022)");

        ExecuteBatchOperation[] ops =
        [
            MakeOp("create_level", "{\"name\":\"L02\",\"elevation\":3.2}"),
            MakeOp(optionalWriteTool, "{}"),
        ];

        IReadOnlyList<ToolDescriptor> resolved = BatchReferenceResolver.ValidateOperations(ops, Resolve);

        resolved.Select(d => d.Name).Should().Equal("create_level", optionalWriteTool);
    }

    [Theory]
    [InlineData("list_levels")]
    [InlineData("get_element")]
    [InlineData("query_elements")]
    [InlineData("capture_view")]
    [InlineData("set_selection")]
    [InlineData("execute_csharp")]
    [InlineData("set_dialog_answers")]
    public void Validate_refuses_read_and_view_tools_inside_batch(string forbiddenTool)
    {
        ExecuteBatchOperation[] ops =
        [
            MakeOp("create_level", "{\"name\":\"L02\",\"elevation\":3.2}"),
            MakeOp(forbiddenTool, "{}"),
        ];

        Action act = () => BatchReferenceResolver.ValidateOperations(ops, Resolve);

        BimproxyException ex = act.Should().Throw<BimproxyException>().Which;
        ex.Code.Should().Be(ErrorCodes.InvalidArguments);
        ex.Message.Should().Contain("Step 2").And.Contain(forbiddenTool);
        ex.Details!["step"].Value.Should().Be("2");
        ex.Details["tool"].Value.Should().Be(forbiddenTool);
    }

    [Fact]
    public void Validate_refuses_nested_execute_batch()
    {
        ExecuteBatchOperation[] ops =
        [
            MakeOp("execute_batch", "{\"operations\":[]}"),
        ];

        Action act = () => BatchReferenceResolver.ValidateOperations(ops, Resolve);

        BimproxyException ex = act.Should().Throw<BimproxyException>().Which;
        ex.Code.Should().Be(ErrorCodes.InvalidArguments);
        ex.Message.Should().Contain("Nested 'execute_batch'");
        ex.Details!["step"].Value.Should().Be("1");
    }

    [Fact]
    public void Validate_refuses_unknown_tool()
    {
        ExecuteBatchOperation[] ops =
        [
            MakeOp("does_not_exist", "{}"),
        ];

        Action act = () => BatchReferenceResolver.ValidateOperations(ops, Resolve);

        BimproxyException ex = act.Should().Throw<BimproxyException>().Which;
        ex.Code.Should().Be(ErrorCodes.InvalidArguments);
        ex.Message.Should().Contain("Unknown tool").And.Contain("does_not_exist");
    }

    [Theory]
    [InlineData("{\"name\":\"L2\",\"elevation\":3.2,\"dryRun\":true}")]
    [InlineData("{\"name\":\"L2\",\"elevation\":3.2,\"confirm\":true}")]
    [InlineData("{\"name\":\"L2\",\"elevation\":3.2,\"idempotencyKey\":\"k1\"}")]
    [InlineData("{\"name\":\"L2\",\"elevation\":3.2,\"modelVersion\":\"doc.e.1\"}")]
    [InlineData("{\"name\":\"L2\",\"elevation\":3.2,\"documentId\":\"doc1\"}")]
    [InlineData("{\"name\":\"L2\",\"elevation\":3.2,\"onWarning\":\"rollback\"}")]
    [InlineData("{\"name\":\"L2\",\"elevation\":3.2,\"acceptWarnings\":[\"RoomFailures.RoomNotEnclosed\"]}")]
    public void Validate_refuses_per_step_write_control_properties(string argsJson)
    {
        ExecuteBatchOperation[] ops = [MakeOp("create_level", argsJson)];

        Action act = () => BatchReferenceResolver.ValidateOperations(ops, Resolve);

        BimproxyException ex = act.Should().Throw<BimproxyException>().Which;
        ex.Code.Should().Be(ErrorCodes.InvalidArguments);
        ex.Hint.Should().Contain("execute_batch itself");
    }

    [Theory]
    [InlineData("$0.created[0].id", "1-based")]
    [InlineData("$1.created[0].id", "not executed before step 1")]
    [InlineData("$2.created[0].id", "not executed before step 1")]
    [InlineData("$1.", "Malformed")]
    [InlineData("$1.created[]", "Malformed")]
    [InlineData("$1..id", "Malformed")]
    [InlineData("$1.created[-1].id", "Malformed")]
    public void Validate_refuses_invalid_zero_forward_self_or_malformed_references(string reference, string expectedText)
    {
        ExecuteBatchOperation[] ops =
        [
            MakeOp("create_wall", $"{{\"baseLevelId\":\"{reference}\"}}"),
        ];

        Action act = () => BatchReferenceResolver.ValidateOperations(ops, Resolve);

        BimproxyException ex = act.Should().Throw<BimproxyException>().Which;
        ex.Code.Should().Be(ErrorCodes.InvalidArguments);
        ex.Message.Should().Contain(expectedText);
        ex.Details!["step"].Value.Should().Be("1");
    }

    [Fact]
    public void Validate_allows_write_and_destructive_tools_and_currency_strings()
    {
        ExecuteBatchOperation[] ops =
        [
            MakeOp("create_level", "{\"name\":\"L02 $10.50\",\"elevation\":6.4}"),
            MakeOp("create_wall", "{\"baseLevelId\":\"$1.created[0].id\",\"height\":3.2}"),
            MakeOp("delete_elements", "{\"ids\":[\"$2.created[0].id\"]}"),
        ];

        IReadOnlyList<ToolDescriptor> descriptors = BatchReferenceResolver.ValidateOperations(ops, Resolve);
        descriptors.Select(d => d.Name).Should().Equal("create_level", "create_wall", "delete_elements");
    }

    [Fact]
    public void Resolve_preserves_exact_json_types_for_whole_string_references()
    {
        JsonElement step1Result = ParseJson("""
            {
              "data": {
                "level": {
                  "element": { "id": 500123, "uniqueId": "uid-lvl-1" },
                  "name": "B L02",
                  "elevation": 6.4,
                  "isBuildingStory": true
                },
                "floorPlanView": { "id": 500124, "uniqueId": "uid-view-1" }
              },
              "summary": "Create 1 level and 1 floor plan view.",
              "created": [
                { "id": 500123, "uniqueId": "uid-lvl-1" },
                { "id": 500124, "uniqueId": "uid-view-1" }
              ],
              "modified": [],
              "deleted": []
            }
            """);

        Dictionary<string, JsonElement> rawArgs = ParseArgs("""
            {
              "baseLevelId": "$1.created[0].id",
              "planViewId": "$1.data.floorPlanView.id",
              "levelRef": "$1.data.level.element",
              "isStory": "$1.data.level.isBuildingStory",
              "levelName": "$1.data.level.name",
              "elevation": "$1.data.level.elevation",
              "ids": ["$1.created[0].id", "$1.created[1].id"]
            }
            """);

        JsonElement resolved = BatchReferenceResolver.ResolveArguments(2, "create_wall", rawArgs, [step1Result]);

        resolved.GetProperty("baseLevelId").ValueKind.Should().Be(JsonValueKind.Number);
        resolved.GetProperty("baseLevelId").GetInt64().Should().Be(500123);
        resolved.GetProperty("planViewId").GetInt64().Should().Be(500124);
        resolved.GetProperty("levelRef").ValueKind.Should().Be(JsonValueKind.Object);
        resolved.GetProperty("levelRef").GetProperty("uniqueId").GetString().Should().Be("uid-lvl-1");
        resolved.GetProperty("isStory").ValueKind.Should().Be(JsonValueKind.True);
        resolved.GetProperty("levelName").GetString().Should().Be("B L02");
        resolved.GetProperty("elevation").GetDouble().Should().Be(6.4);
        resolved.GetProperty("ids").EnumerateArray().Select(e => e.GetInt64()).Should().Equal(500123, 500124);
    }

    [Fact]
    public void Resolve_handles_multi_step_chaining_interpolation_escapes_and_currency()
    {
        JsonElement step1Result = ParseJson("""
            {
              "data": { "level": { "element": { "id": 1001, "uniqueId": "u1" }, "name": "PROJECT_1 L02" } },
              "created": [{ "id": 1001, "uniqueId": "u1" }]
            }
            """);
        JsonElement step2Result = ParseJson("""
            {
              "data": { "walls": [{ "element": { "id": 2001, "uniqueId": "u2" } }, { "element": { "id": 2002, "uniqueId": "u3" } }] },
              "created": [{ "id": 2001, "uniqueId": "u2" }, { "id": 2002, "uniqueId": "u3" }]
            }
            """);

        Dictionary<string, JsonElement> rawArgs = ParseArgs("""
            {
              "changes": [
                {
                  "id": "$2.data.walls[1].element.id",
                  "parameter": "ALL_MODEL_INSTANCE_COMMENTS",
                  "value": "Level $1.data.level.name (#$1.created[0].id), price $10.50, literal \\$1.created[0].id"
                }
              ],
              "escapedWhole": "\\$1.created[0].id"
            }
            """);

        JsonElement resolved = BatchReferenceResolver.ResolveArguments(3, "set_parameters", rawArgs, [step1Result, step2Result]);

        JsonElement change = resolved.GetProperty("changes")[0];
        change.GetProperty("id").GetInt64().Should().Be(2002);
        change.GetProperty("value").GetString().Should().Be("Level PROJECT_1 L02 (#1001), price $10.50, literal $1.created[0].id");
        resolved.GetProperty("escapedWhole").GetString().Should().Be("$1.created[0].id");
    }

    [Theory]
    [InlineData("$1.created[5].id", "out of range")]
    [InlineData("$1.nonexistent.id", "does not exist")]
    [InlineData("$1.summary[0]", "cannot apply array index")]
    [InlineData("$1.created[0].id.sub", "cannot access property")]
    [InlineData("prefix $1.created[0] suffix", "cannot be interpolated")]
    public void Resolve_reports_clear_step_error_for_runtime_path_failures(string reference, string expectedReason)
    {
        JsonElement step1Result = ParseJson("""
            {
              "summary": "Create 1 level.",
              "created": [{ "id": 101, "uniqueId": "u1" }]
            }
            """);
        Dictionary<string, JsonElement> rawArgs = ParseArgs($"{{\"target\":\"{reference}\"}}");

        Action act = () => BatchReferenceResolver.ResolveArguments(2, "set_parameters", rawArgs, [step1Result]);

        BimproxyException ex = act.Should().Throw<BimproxyException>().Which;
        ex.Code.Should().Be(ErrorCodes.InvalidArguments);
        ex.Message.Should().Contain("Step 2 (set_parameters)").And.Contain(expectedReason);
        ex.Details!["step"].Value.Should().Be("2");
        ex.Details["tool"].Value.Should().Be("set_parameters");
    }

    [Fact]
    public void Wrap_step_exception_preserves_code_hint_and_classified_details_without_double_prefixing()
    {
        var inner = new BimproxyException(
            ErrorCodes.UnknownAlias,
            "The text contains an unknown alias.",
            "Use only aliases returned by BIMproxy.",
            new Dictionary<string, ModelText>(StringComparer.Ordinal)
            {
                ["unknownAliases"] = new("PROJECT_99", false, DataClass.Technical),
                ["sample"] = new("Canary text", false, DataClass.FreeText),
            });

        BimproxyException wrapped = BatchReferenceResolver.WrapStepException(3, "set_parameters", inner);
        BimproxyException doubleWrapped = BatchReferenceResolver.WrapStepException(3, "set_parameters", wrapped);

        wrapped.Code.Should().Be(ErrorCodes.UnknownAlias);
        wrapped.Message.Should().Be("Step 3 (set_parameters) failed: The text contains an unknown alias.");
        wrapped.Hint.Should().Be("Use only aliases returned by BIMproxy.");
        wrapped.Details!["step"].Value.Should().Be("3");
        wrapped.Details["tool"].Value.Should().Be("set_parameters");
        wrapped.Details["sample"].Class.Should().Be(DataClass.FreeText);
        doubleWrapped.Message.Should().Be(wrapped.Message);
    }

    [Fact]
    public void An_unexpected_step_failure_is_internal_error_naming_the_step_and_tool_without_the_message()
    {
        var cause = new InvalidOperationException("Canary text from the model");

        BimproxyException wrapped = BatchReferenceResolver.WrapUnexpectedStepException(2, "create_wall", cause);

        wrapped.Code.Should().Be(ErrorCodes.InternalError);
        wrapped.Message.Should().Be("Step 2 (create_wall) failed with an unexpected error; nothing was changed");
        wrapped.Details!["step"].Value.Should().Be("2");
        wrapped.Details["tool"].Value.Should().Be("create_wall");
        wrapped.InnerException.Should().BeSameAs(cause);
        wrapped.Message.Should().NotContain("Canary");
        ErrorSite.Describe(wrapped).Should().StartWith("System.InvalidOperationException").And.NotContain("Canary");
    }

    [Fact]
    public void The_error_site_names_the_type_and_the_first_bimproxy_frame_never_the_message()
    {
        Exception thrown;
        try
        {
            _ = Throws();
            thrown = new InvalidOperationException();
        }
        catch (InvalidOperationException ex)
        {
            thrown = ex;
        }

        string site = ErrorSite.Describe(thrown);

        site.Should().StartWith("System.InvalidOperationException at BIMproxy.Core.Tests.Writes.BatchReferenceResolverTests.Throws");
        site.Should().NotContain("Canary");
    }

    private static int Throws() => throw new InvalidOperationException("Canary text from the model");

    [Fact]
    public void Policy_evaluates_combined_batch_totals_and_upgrades_risk_when_thresholds_exceeded()
    {
        WriteThresholds thresholds = WriteThresholds.Default;

        // 2 steps of 300 modifications each = 600 > 500 -> Destructive + Confirm.
        var modifyTotal = new WriteImpact(0, 600, 0, SensitiveDeletedKinds.None, BatchReferenceResolver.BuildBatchSummary(2, 0, 600, 0));
        PolicyDecision modifyDecision = WritePolicy.Decide(RiskLevel.Write, modifyTotal, thresholds, confirm: false);
        modifyDecision.Action.Should().Be(PolicyAction.Confirm);
        modifyDecision.EffectiveRisk.Should().Be(RiskLevel.Destructive);

        // 2 steps of 30 deletions each = 60 > 50 -> Confirm, not reversible.
        var deleteTotal = new WriteImpact(0, 0, 60, SensitiveDeletedKinds.None, BatchReferenceResolver.BuildBatchSummary(2, 0, 0, 60));
        PolicyDecision deleteDecision = WritePolicy.Decide(RiskLevel.Destructive, deleteTotal, thresholds, confirm: false);
        deleteDecision.Action.Should().Be(PolicyAction.Confirm);
        deleteDecision.Reversible.Should().BeFalse();

        // Confirm: true allows the batch to run while keeping EffectiveRisk = Destructive.
        PolicyDecision confirmed = WritePolicy.Decide(RiskLevel.Destructive, deleteTotal, thresholds, confirm: true);
        confirmed.Action.Should().Be(PolicyAction.Run);
        confirmed.EffectiveRisk.Should().Be(RiskLevel.Destructive);
    }

    private static ExecuteBatchOperation MakeOp(string tool, string argsJson) =>
        new() { Tool = tool, Arguments = ParseArgs(argsJson) };

    private static JsonElement ParseJson(string json)
    {
        using JsonDocument doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    private static Dictionary<string, JsonElement> ParseArgs(string json)
    {
        using JsonDocument doc = JsonDocument.Parse(json);
        var dict = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (JsonProperty prop in doc.RootElement.EnumerateObject())
        {
            dict[prop.Name] = prop.Value.Clone();
        }

        return dict;
    }
}
