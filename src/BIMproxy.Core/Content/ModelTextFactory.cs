// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;

namespace BIMproxy.Core.Content;

/// <summary>
/// Creates <see cref="ModelText"/> values from strings read from the Revit file, applying the length limit.
/// This is the only way model text enters a response (docs/adr/0006-tool-contract-model.md).
/// </summary>
public sealed class ModelTextFactory
{
    private readonly int _maxLength;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="limits">Limits to apply.</param>
    public ModelTextFactory(BimproxyLimits limits)
    {
        if (limits is null)
        {
            throw new ArgumentNullException(nameof(limits));
        }

        if (limits.MaxModelTextLength < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(limits), "MaxModelTextLength must be positive.");
        }

        _maxLength = limits.MaxModelTextLength;
    }

    /// <summary>Wraps a string read from the model. Null becomes an empty text.</summary>
    /// <param name="raw">The raw string.</param>
    /// <param name="dataClass">Data class of the value: it decides how the egress filter anonymizes it. No default on purpose.</param>
    /// <param name="aliasCategory">Alias category (see <c>Aliases</c>); null for the default of the class.</param>
    /// <returns>The wrapped text; the length limit is applied when it is rendered.</returns>
    public ModelText Create(string? raw, DataClass dataClass, string? aliasCategory = null)
    {
        if (raw is null || raw.Length == 0)
        {
            return new ModelText(string.Empty, isTruncated: false, dataClass, aliasCategory);
        }

        if (raw.Length <= _maxLength)
        {
            return new ModelText(raw, isTruncated: false, dataClass, aliasCategory);
        }

        // The full value is kept: the egress filter cuts the rendered (anonymized) text at the limit, so that a sensitive
        // value split by the cut is still masked.
        return new ModelText(raw, isTruncated: true, dataClass, aliasCategory, _maxLength);
    }
}
