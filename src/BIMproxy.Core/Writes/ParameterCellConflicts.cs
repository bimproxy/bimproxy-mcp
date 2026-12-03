// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using BIMproxy.Core.Query;

namespace BIMproxy.Core.Writes;

/// <summary>
/// Finds table cells that ask different new values for the same target parameter. Rows of a table may reach the same element
/// type (a type parameter is shared by every instance of the type): the first row to ask a new value wins, a later row that asks
/// another value for the same target conflicts, and one that asks the same value does not.
/// </summary>
public sealed class ParameterCellConflicts
{
    private const double RealTolerance = 1e-9;

    private readonly Dictionary<(long Target, string Parameter), (int Row, ConvertedParameterValue Value)> _first = [];

    /// <summary>Checks a cell without registering it.</summary>
    /// <param name="targetElementId">Id of the element that receives the value (the type for a type parameter).</param>
    /// <param name="parameterId">Canonical id of the parameter.</param>
    /// <param name="row">Index of the row of the cell.</param>
    /// <param name="value">The converted value.</param>
    /// <returns>The index of the first row that asked a different value for the same target, or null when there is no conflict.</returns>
    public int? Find(long targetElementId, string parameterId, int row, ConvertedParameterValue value) =>
        _first.TryGetValue((targetElementId, parameterId), out (int Row, ConvertedParameterValue Value) existing)
        && existing.Row != row
        && !Same(existing.Value, value)
            ? existing.Row
            : null;

    /// <summary>Registers a cell that changes the model.</summary>
    /// <param name="targetElementId">Id of the element that receives the value (the type for a type parameter).</param>
    /// <param name="parameterId">Canonical id of the parameter.</param>
    /// <param name="row">Index of the row of the cell.</param>
    /// <param name="value">The converted value.</param>
    /// <returns>The index of the first row that asked a different value for the same target, or null when there is no conflict.</returns>
    public int? Register(long targetElementId, string parameterId, int row, ConvertedParameterValue value)
    {
        (long, string) key = (targetElementId, parameterId);
        if (!_first.TryGetValue(key, out (int Row, ConvertedParameterValue Value) existing))
        {
            _first[key] = (row, value);
            return null;
        }

        return existing.Row == row || Same(existing.Value, value) ? null : existing.Row;
    }

    private static bool Same(ConvertedParameterValue a, ConvertedParameterValue b) =>
        a.StorageKind == b.StorageKind
        && (a.StorageKind == ParameterStorageKind.RealNumber
            ? Math.Abs(a.DoubleValue - b.DoubleValue) <= RealTolerance
            : a.Equals(b));
}
