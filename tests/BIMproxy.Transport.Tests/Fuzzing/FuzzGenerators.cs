// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.Json;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools.Levels;
using CsCheck;

namespace BIMproxy.Transport.Tests.Fuzzing;

/// <summary>
/// CsCheck generators for transport and JSON contract fuzzing.
/// </summary>
internal static class FuzzGenerators
{
    private static readonly string[] WrongJsonValues =
    [
        "null",
        "true",
        "false",
        "0",
        "-1",
        "42",
        "9223372036854775808",
        "99999999999999999999999999999999",
        "1.5",
        "1e309",
        "\"\"",
        "\"not-the-expected-type\"",
        "\"\\u0000\\uD800\"",
        "[]",
        "[1, 2, 3]",
        "{}",
        "{\"unexpected\":1}",
        "{\"code\":\"bad\",\"message\":123,\"bimproxyCode\":true}",
        "{\"code\":1,\"message\":null}",
        "{\"code\":1}",
    ];

    private static readonly byte[][] InvalidUtf8Sequences =
    [
        [0x80],
        [0xBF],
        [0xC0, 0xAF],
        [0xC1, 0xBF],
        [0xE0, 0x80, 0xAF],
        [0xED, 0xA0, 0x80],
        [0xED, 0xBF, 0xBF],
        [0xF0, 0x80, 0x80, 0xAF],
        [0xF4, 0x90, 0x80, 0x80],
        [0xFE, 0xFF],
        [0xEF, 0xBB, 0xBF, 0xC0],
        [0xC2],
        [0xE2, 0x82],
        [0xF0, 0x9F, 0x92],
    ];

    public static readonly string[] JsonRpcProperties =
    [
        "jsonrpc",
        "id",
        "method",
        "params",
        "result",
        "error",
    ];

    public static readonly string[] ListLevelsProperties =
    [
        "documentId",
        "limit",
        "cursor",
    ];

    public static readonly byte[][] ValidJsonRpcSamples =
    [
        JsonSerializer.SerializeToUtf8Bytes(
            new JsonRpcMessage
            {
                Id = 1,
                Method = IpcProtocol.ToolsCallMethod,
                Params = JsonDocument.Parse("{\"tool\":\"list_levels\",\"arguments\":{\"limit\":50},\"callId\":\"c1\",\"clientName\":\"fuzz\"}").RootElement.Clone(),
            },
            ContractsJsonContext.Default.JsonRpcMessage),
        JsonSerializer.SerializeToUtf8Bytes(
            new JsonRpcMessage
            {
                Id = 2,
                Result = JsonDocument.Parse("{\"content\":[{\"type\":\"text\",\"text\":\"ok\"}],\"isError\":false}").RootElement.Clone(),
            },
            ContractsJsonContext.Default.JsonRpcMessage),
        JsonSerializer.SerializeToUtf8Bytes(
            new JsonRpcMessage
            {
                Id = 3,
                Error = new JsonRpcError(JsonRpcErrorCodes.InvalidParams, "Bad argument.", "invalid_argument"),
            },
            ContractsJsonContext.Default.JsonRpcMessage),
        JsonSerializer.SerializeToUtf8Bytes(
            new JsonRpcMessage
            {
                Method = IpcProtocol.CancelMethod,
                Params = JsonDocument.Parse("{\"id\":1}").RootElement.Clone(),
            },
            ContractsJsonContext.Default.JsonRpcMessage),
    ];

    public static readonly byte[][] ValidListLevelsSamples =
    [
        JsonSerializer.SerializeToUtf8Bytes(
            new ListLevelsRequest { DocumentId = "doc-1", Limit = 100, Cursor = "eyJvZmZzZXQiOjB9" },
            ContractsJsonContext.Default.ListLevelsRequest),
        JsonSerializer.SerializeToUtf8Bytes(
            new ListLevelsRequest { Limit = 500 },
            ContractsJsonContext.Default.ListLevelsRequest),
        JsonSerializer.SerializeToUtf8Bytes(
            new ListLevelsRequest(),
            ContractsJsonContext.Default.ListLevelsRequest),
    ];

    public static Gen<byte[]> RandomOrInvalidUtf8Bytes(int maxLength = 1024)
    {
        Gen<byte[]> rawBytes = Gen.Byte.Array[0, maxLength];
        Gen<byte[]> randomUtf8String = Gen.String[0, maxLength / 2].Select(Encoding.UTF8.GetBytes);
        Gen<byte[]> wrappedInvalidUtf8 = Gen.Select(
            Gen.Int[0, InvalidUtf8Sequences.Length - 1].Select(static i => InvalidUtf8Sequences[i]),
            Gen.Byte.Array[0, 32],
            Gen.Byte.Array[0, 32],
            static (bad, prefix, suffix) =>
            {
                byte[] open = Encoding.UTF8.GetBytes("{\"jsonrpc\":\"2.0\",\"method\":\"");
                byte[] close = Encoding.UTF8.GetBytes("\"}");
                byte[] combined = new byte[open.Length + prefix.Length + bad.Length + suffix.Length + close.Length];
                int offset = 0;
                Buffer.BlockCopy(open, 0, combined, offset, open.Length);
                offset += open.Length;
                Buffer.BlockCopy(prefix, 0, combined, offset, prefix.Length);
                offset += prefix.Length;
                Buffer.BlockCopy(bad, 0, combined, offset, bad.Length);
                offset += bad.Length;
                Buffer.BlockCopy(suffix, 0, combined, offset, suffix.Length);
                offset += suffix.Length;
                Buffer.BlockCopy(close, 0, combined, offset, close.Length);
                return combined;
            });

        return Gen.OneOf(rawBytes, randomUtf8String, wrappedInvalidUtf8);
    }

    public static Gen<byte[]> TruncatedValidBytes(byte[][] samples) =>
        Gen.Int[0, samples.Length - 1].SelectMany(index =>
        {
            byte[] sample = samples[index];
            return Gen.Int[0, Math.Max(0, sample.Length - 1)].Select(cut =>
            {
                byte[] truncated = new byte[cut];
                Buffer.BlockCopy(sample, 0, truncated, 0, cut);
                return truncated;
            });
        });

    public static Gen<byte[]> WrongTypeJsonObject(string[] properties) =>
        Gen.Select(
            Gen.Int[0, WrongJsonValues.Length - 1].Array[properties.Length],
            Gen.Bool,
            Gen.Bool,
            (valueIndices, includeUnmapped, includeExtraGarbage) =>
            {
                var sb = new StringBuilder(256);
                sb.Append('{');
                for (int i = 0; i < properties.Length; i++)
                {
                    if (i > 0)
                    {
                        sb.Append(',');
                    }

                    sb.Append('"').Append(properties[i]).Append("\":");
                    sb.Append(WrongJsonValues[valueIndices[i]]);
                }

                if (includeUnmapped)
                {
                    sb.Append(",\"unknownProperty\":123");
                }

                if (includeExtraGarbage)
                {
                    sb.Append(",\"extraNested\":{\"a\":[true,null]}");
                }

                sb.Append('}');
                return Encoding.UTF8.GetBytes(sb.ToString());
            });

    public static Gen<byte[]> DeeplyNestedJson(string? wrapperProperty, int minDepth = 1, int maxDepth = 200) =>
        Gen.Select(
            Gen.Int[minDepth, maxDepth],
            Gen.Int[0, 2],
            (depth, mode) => BuildNestedJson(wrapperProperty, depth, mode));

    public static byte[] BuildNestedJson(string? wrapperProperty, int depth, int mode)
    {
        var sb = new StringBuilder((depth * 6) + 32);
        if (wrapperProperty is not null)
        {
            sb.Append("{\"jsonrpc\":\"2.0\",\"").Append(wrapperProperty).Append("\":");
        }

        for (int i = 0; i < depth; i++)
        {
            bool useArray = mode == 1 || (mode == 2 && (i & 1) == 1);
            sb.Append(useArray ? "[" : "{\"a\":");
        }

        sb.Append('0');

        for (int i = depth - 1; i >= 0; i--)
        {
            bool useArray = mode == 1 || (mode == 2 && (i & 1) == 1);
            sb.Append(useArray ? ']' : '}');
        }

        if (wrapperProperty is not null)
        {
            sb.Append('}');
        }

        return Encoding.UTF8.GetBytes(sb.ToString());
    }

    public static Gen<byte[]> HugeStringJson(string propertyName, int maxBytes = 1024 * 1024) =>
        Gen.Select(
            Gen.Int[64 * 1024, maxBytes],
            Gen.Int[0, 2],
            (length, mode) => BuildHugeStringJson(propertyName, length, mode));

    public static byte[] BuildHugeStringJson(string propertyName, int length, int mode)
    {
        string prefix = string.Create(CultureInfo.InvariantCulture, $"{{\"{propertyName}\":\"");
        const string Suffix = "\"}";
        byte[] prefixBytes = Encoding.UTF8.GetBytes(prefix);
        byte[] suffixBytes = Encoding.UTF8.GetBytes(Suffix);

        int contentBytes = Math.Max(0, length - prefixBytes.Length - suffixBytes.Length);
        byte[] result = new byte[prefixBytes.Length + contentBytes + suffixBytes.Length];
        Buffer.BlockCopy(prefixBytes, 0, result, 0, prefixBytes.Length);

        int offset = prefixBytes.Length;
        switch (mode)
        {
            case 0:
                // Plain ASCII.
                Array.Fill(result, (byte)'A', offset, contentBytes);
                break;
            case 1:
                // Escaped quotes/backslashes (must stay valid escape pairs).
                for (int i = 0; i + 1 < contentBytes; i += 2)
                {
                    result[offset + i] = (byte)'\\';
                    result[offset + i + 1] = (byte)'"';
                }

                if ((contentBytes & 1) == 1)
                {
                    result[offset + contentBytes - 1] = (byte)'x';
                }

                break;
            default:
                // 3-byte UTF-8 character (U+20AC, Euro sign: E2 82 AC).
                int pos = 0;
                while (pos + 3 <= contentBytes)
                {
                    result[offset + pos] = 0xE2;
                    result[offset + pos + 1] = 0x82;
                    result[offset + pos + 2] = 0xAC;
                    pos += 3;
                }

                while (pos < contentBytes)
                {
                    result[offset + pos] = (byte)'z';
                    pos++;
                }

                break;
        }

        Buffer.BlockCopy(suffixBytes, 0, result, offset + contentBytes, suffixBytes.Length);
        return result;
    }

    public static Gen<byte[]> DuplicatePropertiesJson(string[] properties) =>
        Gen.Select(
            Gen.Int[0, properties.Length - 1],
            Gen.Int[2, 5],
            Gen.Int[0, WrongJsonValues.Length - 1].Array[5],
            (propIndex, repeatCount, valueIndices) =>
            {
                string prop = properties[propIndex];
                var sb = new StringBuilder(128);
                sb.Append('{');
                for (int i = 0; i < repeatCount; i++)
                {
                    if (i > 0)
                    {
                        sb.Append(',');
                    }

                    sb.Append('"').Append(prop).Append("\":");
                    sb.Append(WrongJsonValues[valueIndices[i]]);
                }

                sb.Append('}');
                return Encoding.UTF8.GetBytes(sb.ToString());
            });

    public static byte[] WrapInFrame(byte[] payload)
    {
        byte[] framed = new byte[4 + payload.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(framed, (uint)payload.Length);
        Buffer.BlockCopy(payload, 0, framed, 4, payload.Length);
        return framed;
    }

    public static Gen<byte[]> RandomPayloadFrames(int maxPayloadBytes = 4096) =>
        Gen.OneOf(
            Gen.Byte.Array[1, maxPayloadBytes].Select(WrapInFrame),
            Gen.Byte.Array[1, maxPayloadBytes]);

    public static Gen<byte[]> ValidFramesWithGarbageJson()
    {
        byte[][] edgeCaseJsonRpc =
        [
            Encoding.UTF8.GetBytes("null"),
            Encoding.UTF8.GetBytes("{\"jsonrpc\":\"1.0\",\"id\":1,\"method\":\"echo\"}"),
            Encoding.UTF8.GetBytes("{\"jsonrpc\":\"2.0\",\"method\":\"$/cancelRequest\",\"params\":\"bad\"}"),
            Encoding.UTF8.GetBytes("{\"jsonrpc\":\"2.0\",\"method\":\"$/cancelRequest\",\"params\":{\"id\":\"bad\"}}"),
            Encoding.UTF8.GetBytes("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"echo\",\"params\":null}"),
            Encoding.UTF8.GetBytes("{\"jsonrpc\":\"2.0\",\"id\":999,\"result\":null}"),
        ];

        Gen<byte[]> singlePayload = Gen.OneOf(
            RandomOrInvalidUtf8Bytes(512).Where(static b => b.Length > 0),
            TruncatedValidBytes(ValidJsonRpcSamples).Where(static b => b.Length > 0),
            WrongTypeJsonObject(JsonRpcProperties),
            DeeplyNestedJson("params", 1, 100),
            DuplicatePropertiesJson(JsonRpcProperties),
            Gen.Int[0, edgeCaseJsonRpc.Length - 1].Select(i => edgeCaseJsonRpc[i]));

        Gen<byte[]> singleFrame = singlePayload.Select(WrapInFrame);
        Gen<byte[]> multiFrameBurst = singleFrame.Array[2, 12].Select(Concatenate);
        return Gen.OneOf(singleFrame, multiFrameBurst);
    }

    private static byte[] Concatenate(byte[][] chunks)
    {
        int total = 0;
        for (int i = 0; i < chunks.Length; i++)
        {
            total += chunks[i].Length;
        }

        byte[] combined = new byte[total];
        int offset = 0;
        for (int i = 0; i < chunks.Length; i++)
        {
            Buffer.BlockCopy(chunks[i], 0, combined, offset, chunks[i].Length);
            offset += chunks[i].Length;
        }

        return combined;
    }

    public static Gen<byte[]> OversizedOrZeroLengthFrames(int maxMessageBytes)
    {
        uint[] lengths =
        [
            0u,
            (uint)(maxMessageBytes + 1),
            (uint)(maxMessageBytes + 1024),
            (16u * 1024u * 1024u) + 1u,
            (uint)int.MaxValue,
            uint.MaxValue,
        ];

        return Gen.Select(
            Gen.Int[0, lengths.Length - 1].Select(i => lengths[i]),
            Gen.Byte.Array[0, 32],
            static (declaredLength, trailing) =>
            {
                byte[] frame = new byte[4 + trailing.Length];
                BinaryPrimitives.WriteUInt32LittleEndian(frame, declaredLength);
                Buffer.BlockCopy(trailing, 0, frame, 4, trailing.Length);
                return frame;
            });
    }

    public static Gen<byte[]> HalfFrames()
    {
        Gen<byte[]> halfHeader = Gen.Byte.Array[1, 3];
        Gen<byte[]> halfPayload = Gen.Select(
            Gen.Int[8, 4096],
            Gen.Byte.Array[0, 64],
            static (declaredLength, actualBytes) =>
            {
                int sent = Math.Min(actualBytes.Length, declaredLength - 1);
                byte[] frame = new byte[4 + sent];
                BinaryPrimitives.WriteUInt32LittleEndian(frame, (uint)declaredLength);
                Buffer.BlockCopy(actualBytes, 0, frame, 4, sent);
                return frame;
            });

        return Gen.OneOf(halfHeader, halfPayload);
    }

    public static Gen<byte[]> MixedHostilePipeFrames(int maxMessageBytes) =>
        Gen.OneOf(
            RandomPayloadFrames(2048),
            ValidFramesWithGarbageJson(),
            OversizedOrZeroLengthFrames(maxMessageBytes),
            HalfFrames());
}
