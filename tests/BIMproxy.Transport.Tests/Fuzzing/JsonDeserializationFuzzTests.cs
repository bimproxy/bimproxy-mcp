// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using BIMproxy.Contracts.Serialization;
using CsCheck;

namespace BIMproxy.Transport.Tests.Fuzzing;

/// <summary>
/// Property-based fuzz tests for JSON-RPC and tool-argument deserialization.
/// Iteration counts are chosen so the entire fuzz suite finishes well within the 30 s CI budget:
/// - Standard byte/type/truncation/duplicate generators: 300-500 iterations each
/// - Nesting depth 1..200: 300 random iterations plus an exhaustive sweep of every depth 1..200
/// - Huge strings up to 1 MiB: 20 iterations each (up to ~20 MiB total scanned per test)
/// Only <see cref="JsonException"/> (or clean deserialization) is permitted.
/// </summary>
public sealed class JsonDeserializationFuzzTests
{
    private const int StandardIterations = 500;
    private const int StructuralIterations = 300;
    private const int HugeStringIterations = 20;

    [Fact]
    public void JsonRpcMessage_random_and_invalid_utf8_only_throws_JsonException()
    {
        FuzzGenerators.RandomOrInvalidUtf8Bytes().Sample(
            bytes => AssertOnlyJsonExceptionOrSuccess(bytes, ContractsJsonContext.Default.JsonRpcMessage),
            iter: StandardIterations);
    }

    [Fact]
    public void JsonRpcMessage_truncated_valid_messages_only_throws_JsonException()
    {
        FuzzGenerators.TruncatedValidBytes(FuzzGenerators.ValidJsonRpcSamples).Sample(
            bytes => AssertOnlyJsonExceptionOrSuccess(bytes, ContractsJsonContext.Default.JsonRpcMessage),
            iter: StructuralIterations);
    }

    [Fact]
    public void JsonRpcMessage_wrong_types_for_every_property_only_throws_JsonException()
    {
        FuzzGenerators.WrongTypeJsonObject(FuzzGenerators.JsonRpcProperties).Sample(
            bytes => AssertOnlyJsonExceptionOrSuccess(bytes, ContractsJsonContext.Default.JsonRpcMessage),
            iter: StandardIterations);
    }

    [Fact]
    public void JsonRpcMessage_nesting_depth_1_to_200_only_throws_JsonException()
    {
        for (int depth = 1; depth <= 200; depth++)
        {
            byte[] payload = FuzzGenerators.BuildNestedJson("params", depth, depth % 3);
            AssertOnlyJsonExceptionOrSuccess(payload, ContractsJsonContext.Default.JsonRpcMessage);
        }

        FuzzGenerators.DeeplyNestedJson("params", 1, 200).Sample(
            bytes => AssertOnlyJsonExceptionOrSuccess(bytes, ContractsJsonContext.Default.JsonRpcMessage),
            iter: StructuralIterations);
    }

    [Fact]
    public void JsonRpcMessage_huge_strings_up_to_1_MiB_only_throws_JsonException()
    {
        FuzzGenerators.HugeStringJson("method", 1024 * 1024).Sample(
            bytes => AssertOnlyJsonExceptionOrSuccess(bytes, ContractsJsonContext.Default.JsonRpcMessage),
            iter: HugeStringIterations);
    }

    [Fact]
    public void JsonRpcMessage_duplicate_properties_only_throws_JsonException()
    {
        FuzzGenerators.DuplicatePropertiesJson(FuzzGenerators.JsonRpcProperties).Sample(
            bytes => AssertOnlyJsonExceptionOrSuccess(bytes, ContractsJsonContext.Default.JsonRpcMessage),
            iter: StructuralIterations);
    }

    [Fact]
    public void ListLevelsRequest_random_and_invalid_utf8_only_throws_JsonException()
    {
        FuzzGenerators.RandomOrInvalidUtf8Bytes().Sample(
            bytes => AssertOnlyJsonExceptionOrSuccess(bytes, ContractsJsonContext.Default.ListLevelsRequest),
            iter: StandardIterations);
    }

    [Fact]
    public void ListLevelsRequest_truncated_valid_messages_only_throws_JsonException()
    {
        FuzzGenerators.TruncatedValidBytes(FuzzGenerators.ValidListLevelsSamples).Sample(
            bytes => AssertOnlyJsonExceptionOrSuccess(bytes, ContractsJsonContext.Default.ListLevelsRequest),
            iter: StructuralIterations);
    }

    [Fact]
    public void ListLevelsRequest_wrong_types_for_every_property_only_throws_JsonException()
    {
        FuzzGenerators.WrongTypeJsonObject(FuzzGenerators.ListLevelsProperties).Sample(
            bytes => AssertOnlyJsonExceptionOrSuccess(bytes, ContractsJsonContext.Default.ListLevelsRequest),
            iter: StandardIterations);
    }

    [Fact]
    public void ListLevelsRequest_nesting_depth_1_to_200_only_throws_JsonException()
    {
        for (int depth = 1; depth <= 200; depth++)
        {
            byte[] payload = FuzzGenerators.BuildNestedJson(null, depth, depth % 3);
            AssertOnlyJsonExceptionOrSuccess(payload, ContractsJsonContext.Default.ListLevelsRequest);
        }

        FuzzGenerators.DeeplyNestedJson(null, 1, 200).Sample(
            bytes => AssertOnlyJsonExceptionOrSuccess(bytes, ContractsJsonContext.Default.ListLevelsRequest),
            iter: StructuralIterations);
    }

    [Fact]
    public void ListLevelsRequest_huge_strings_up_to_1_MiB_only_throws_JsonException()
    {
        FuzzGenerators.HugeStringJson("cursor", 1024 * 1024).Sample(
            bytes => AssertOnlyJsonExceptionOrSuccess(bytes, ContractsJsonContext.Default.ListLevelsRequest),
            iter: HugeStringIterations);
    }

    [Fact]
    public void ListLevelsRequest_duplicate_properties_only_throws_JsonException()
    {
        FuzzGenerators.DuplicatePropertiesJson(FuzzGenerators.ListLevelsProperties).Sample(
            bytes => AssertOnlyJsonExceptionOrSuccess(bytes, ContractsJsonContext.Default.ListLevelsRequest),
            iter: StructuralIterations);
    }

    internal static void AssertOnlyJsonExceptionOrSuccess<T>(ReadOnlySpan<byte> utf8, JsonTypeInfo<T> typeInfo)
    {
        try
        {
            _ = JsonSerializer.Deserialize(utf8, typeInfo);
        }
        catch (JsonException)
        {
            // Expected for malformed, invalid UTF-8, oversized-depth, or wrong-type JSON.
        }
    }
}
