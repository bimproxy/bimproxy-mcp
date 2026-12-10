// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;

namespace BIMproxy.Core.Content;

/// <summary>
/// The only way model text enters a response (ADR 0006): creates <see cref="ModelText"/> with the length limit.
/// Every model text carries an explicit data class.
/// </summary>
public sealed class ModelTextFactory
{
    private readonly int _maxLength;

    /// <summary>Initializes a new instance.</summary>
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
    /// <param name="dataClass">Data class of the value: it decides how the egress filter anonymizes it.</param>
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

        // Full value kept: the egress filter cuts the anonymized text, so a value split by the cut stays masked.
        return new ModelText(raw, isTruncated: true, dataClass, aliasCategory, _maxLength);
    }
}
