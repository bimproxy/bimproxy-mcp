// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BIMproxy.Contracts.Tools.Walls;

/// <summary>What <c>modify_wall</c> detaches: the listed targets, or every attachment of the wall.</summary>
[JsonConverter(typeof(WallDetachJsonConverter))]
public sealed class WallDetach
{
    /// <summary>The literal that means every attachment.</summary>
    public const string AllLiteral = "all";

    /// <summary>The largest number of ids in one call.</summary>
    public const int MaxIds = 10;

    private WallDetach(bool all, IReadOnlyList<long> ids)
    {
        All = all;
        Ids = ids;
    }

    /// <summary>Gets a value indicating whether every attachment is detached.</summary>
    public bool All { get; }

    /// <summary>Gets the ids of the targets to detach (empty when <see cref="All"/>).</summary>
    public IReadOnlyList<long> Ids { get; }

    /// <summary>Creates the "detach everything" value.</summary>
    public static WallDetach EveryAttachment() => new(true, []);

    /// <summary>Creates a value that detaches the listed targets (1 to <see cref="MaxIds"/>).</summary>
    public static WallDetach FromIds(IReadOnlyList<long> ids)
    {
        if (ids is null)
        {
            throw new ArgumentNullException(nameof(ids));
        }

        return ids.Count is >= 1 and <= MaxIds
            ? new WallDetach(false, ids)
            : throw new ArgumentOutOfRangeException(nameof(ids), "1 to " + MaxIds + " ids.");
    }
}

/// <summary>JSON form of <see cref="WallDetach"/>: an array of 1 to 10 ids, or the string <c>"all"</c>.</summary>
public sealed class WallDetachJsonConverter : JsonConverter<WallDetach>
{
    private const string Forms = "'detach' is 1 to 10 element ids, or \"all\".";

    /// <inheritdoc />
    public override WallDetach? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.String:
                return string.Equals(reader.GetString()?.Trim(), WallDetach.AllLiteral, StringComparison.OrdinalIgnoreCase)
                    ? WallDetach.EveryAttachment()
                    : throw new JsonException(Forms);
            case JsonTokenType.StartArray:
                var ids = new List<long>();
                while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                {
                    if (reader.TokenType != JsonTokenType.Number || !reader.TryGetInt64(out long id) || ids.Count >= WallDetach.MaxIds)
                    {
                        throw new JsonException(Forms);
                    }

                    ids.Add(id);
                }

                return reader.TokenType == JsonTokenType.EndArray && ids.Count > 0 ? WallDetach.FromIds(ids) : throw new JsonException(Forms);
            default:
                throw new JsonException(Forms);
        }
    }

    /// <inheritdoc />
    public override void Write(Utf8JsonWriter writer, WallDetach value, JsonSerializerOptions options)
    {
        if (writer is null)
        {
            throw new ArgumentNullException(nameof(writer));
        }

        if (value is null)
        {
            throw new ArgumentNullException(nameof(value));
        }

        if (value.All)
        {
            writer.WriteStringValue(WallDetach.AllLiteral);
            return;
        }

        writer.WriteStartArray();
        foreach (long id in value.Ids)
        {
            writer.WriteNumberValue(id);
        }

        writer.WriteEndArray();
    }
}
