// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Globalization;
using System.Text.Json;

namespace BIMproxy.Core.Chains;

/// <summary>A sum kept exact in decimal while it fits, then approximate in double.</summary>
internal sealed class ChainSumAccumulator
{
    private const decimal MaxExactSum = 10_000_000_000_000_000_000_000_000m;

    private decimal _exact;
    private double _approximate;
    private bool _isExact = true;

    public void Add(ChainNumber number)
    {
        if (_isExact && number.IsExact && Math.Abs(_exact) <= MaxExactSum && Math.Abs(number.Exact) <= MaxExactSum)
        {
            _exact += number.Exact;
            _approximate = (double)_exact;
            return;
        }

        _isExact = false;
        _approximate += number.Approximate;
    }

    public JsonElement? ToJson()
    {
        if (!_isExact && (double.IsInfinity(_approximate) || double.IsNaN(_approximate)))
        {
            return null;
        }

        string text = _isExact
            ? (_exact / 1.0000000000000000000000000000m).ToString(CultureInfo.InvariantCulture)
            : _approximate.ToString("R", CultureInfo.InvariantCulture);
        using JsonDocument document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }
}
