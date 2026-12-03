// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Globalization;

namespace BIMproxy.Core.Documents;

/// <summary>
/// Model version token returned in every response: <c>{documentId}.{epoch}.{counter}</c>.
/// The epoch changes with each Revit session, the counter with each committed, undone or redone transaction.
/// A write carrying an older token is reported or refused. See docs/adr/0006-tool-contract-model.md.
/// </summary>
/// <param name="DocumentId">Document id.</param>
/// <param name="Epoch">Host session epoch.</param>
/// <param name="Counter">Change counter of the document.</param>
public readonly record struct ModelVersionToken(string DocumentId, string Epoch, long Counter)
{
    /// <inheritdoc />
    public override string ToString() =>
        DocumentId + "." + Epoch + "." + Counter.ToString(CultureInfo.InvariantCulture);

    /// <summary>Parses a token supplied by the AI.</summary>
    /// <param name="value">The token.</param>
    /// <param name="token">The parsed token.</param>
    /// <returns>True when the token is well formed.</returns>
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
    /// <param name="current">The current token.</param>
    /// <returns>True when the model changed since this token was issued.</returns>
    public bool IsStaleComparedTo(ModelVersionToken current) =>
        !string.Equals(DocumentId, current.DocumentId, StringComparison.Ordinal)
        || !string.Equals(Epoch, current.Epoch, StringComparison.Ordinal)
        || Counter != current.Counter;
}
