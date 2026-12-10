// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Globalization;

namespace BIMproxy.Core.Documents;

/// <summary>Model version token returned in every response: <c>{documentId}.{epoch}.{counter}</c>.</summary>
public readonly record struct ModelVersionToken(string DocumentId, string Epoch, long Counter)
{
    /// <inheritdoc />
    public override string ToString() =>
        DocumentId + "." + Epoch + "." + Counter.ToString(CultureInfo.InvariantCulture);

    /// <summary>Parses a token supplied by the AI.</summary>
    public static bool TryParse(string? value, out ModelVersionToken token)
    {
        token = default;
        if (string.IsNullOrEmpty(value))
        {
            return false;
        }

        string[] parts = value!.Split('.');
        if (parts.Length != 3 || parts[0].Length == 0 || parts[1].Length == 0
            || !long.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out long counter))
        {
            return false;
        }

        token = new ModelVersionToken(parts[0], parts[1], counter);
        return true;
    }

    /// <summary>Tells whether this token is older than <paramref name="current"/> for the same document.</summary>
    public bool IsStaleComparedTo(ModelVersionToken current) =>
        !string.Equals(DocumentId, current.DocumentId, StringComparison.Ordinal)
        || !string.Equals(Epoch, current.Epoch, StringComparison.Ordinal)
        || Counter != current.Counter;
}
