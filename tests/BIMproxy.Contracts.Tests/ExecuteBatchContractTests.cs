// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Text.Json;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Meta;

namespace BIMproxy.Contracts.Tests;

public sealed class ExecuteBatchContractTests
{
    [Fact]
    public void Execute_batch_descriptor_is_in_core_with_write_risk_and_write_model_fields()
    {
        ToolDescriptor descriptor = ExecuteBatchTool.Descriptor;

        descriptor.Name.Should().Be("execute_batch");
        descriptor.Version.Should().Be(1);
        descriptor.Toolset.Should().Be(Toolsets.Core);
        descriptor.Risk.Should().Be(RiskLevel.Write);
        descriptor.Annotations.ReadOnly.Should().BeFalse();
        descriptor.Annotations.Destructive.Should().BeTrue();
        descriptor.Annotations.OpenWorld.Should().BeFalse();
        descriptor.Description.Length.Should().BeLessThan(900);
        descriptor.ModelFields.Should().BeEquivalentTo(WriteModelFields.Base);
    }

    [Fact]
    public void Execute_batch_request_and_response_round_trip_via_source_generated_context()
    {
        const string requestJson = """
            {
              "operations": [
                {
                  "tool": "create_level",
                  "arguments": {
                    "name": "B L02",
                    "elevation": 6.4
                  }
                },
                {
                  "tool": "create_wall",
                  "arguments": {
                    "baseLevelId": "$1.created[0].id",
                    "points": [[0, 0], [10, 0]],
                    "height": 3.2
                  }
                }
              ],
              "dryRun": true,
              "confirm": false,
              "idempotencyKey": "batch-1",
              "modelVersion": "doc1.epoch.4"
            }
            """;

        ExecuteBatchRequest? request = JsonSerializer.Deserialize(requestJson, ContractsJsonContext.Default.ExecuteBatchRequest);
        request.Should().NotBeNull();
        request!.DryRun.Should().BeTrue();
        request.Confirm.Should().BeFalse();
        request.IdempotencyKey.Should().Be("batch-1");
        request.ModelVersion.Should().Be("doc1.epoch.4");
        request.Operations.Should().HaveCount(2);
        request.Operations[0].Tool.Should().Be("create_level");
        request.Operations[0].Arguments["name"].GetString().Should().Be("B L02");
        request.Operations[1].Tool.Should().Be("create_wall");
        request.Operations[1].Arguments["baseLevelId"].GetString().Should().Be("$1.created[0].id");

        var result = new ExecuteBatchResult(
            StepCount: 2,
            Steps:
            [
                new ExecuteBatchStepResult(
                    Step: 1,
                    Tool: "create_level",
                    Summary: "Create 1 level and 1 floor plan view.",
                    Created: [new ElementRef(101, "uid-101")],
                    Modified: [],
                    Deleted: [],
                    ChangeCount: 2),
                new ExecuteBatchStepResult(
                    Step: 2,
                    Tool: "create_wall",
                    Summary: "Create 1 basic wall.",
                    Created: [new ElementRef(201, "uid-201")],
                    Modified: [],
                    Deleted: [],
                    ChangeCount: 0),
            ]);

        string serialized = JsonSerializer.Serialize(result, ContractsJsonContext.Default.ExecuteBatchResult);
        ExecuteBatchResult? deserialized = JsonSerializer.Deserialize(serialized, ContractsJsonContext.Default.ExecuteBatchResult);
        deserialized.Should().NotBeNull();
        deserialized!.StepCount.Should().Be(2);
        deserialized.Steps.Should().HaveCount(2);
        deserialized.Steps[0].Created.Should().ContainSingle().Which.Id.Should().Be(101);
        deserialized.Steps[1].Tool.Should().Be("create_wall");
    }

    [Fact]
    public void Execute_batch_request_rejects_unknown_properties()
    {
        const string badRootJson = """
            {
              "operations": [
                { "tool": "create_level", "arguments": { "name": "L2", "elevation": 3.0 } }
              ],
              "unexpected": true
            }
            """;
        const string badOperationJson = """
            {
              "operations": [
                { "tool": "create_level", "arguments": {}, "extra": 1 }
              ]
            }
            """;

        System.Action parseRoot = () => JsonSerializer.Deserialize(badRootJson, ContractsJsonContext.Default.ExecuteBatchRequest);
        System.Action parseOp = () => JsonSerializer.Deserialize(badOperationJson, ContractsJsonContext.Default.ExecuteBatchRequest);

        parseRoot.Should().Throw<JsonException>();
        parseOp.Should().Throw<JsonException>();
    }

    [Fact]
    public void Execute_batch_operation_arguments_rejects_non_object()
    {
        const string badArgsJson = """
            {
              "operations": [
                { "tool": "create_level", "arguments": [1, 2, 3] }
              ]
            }
            """;

        System.Action parse = () => JsonSerializer.Deserialize(badArgsJson, ContractsJsonContext.Default.ExecuteBatchRequest);

        parse.Should().Throw<JsonException>();
    }
}
