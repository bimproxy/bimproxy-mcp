// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;

namespace BIMproxy.Core.Geometry;

/// <summary>Orders the elements of a dimension chain by their position along the dimension line.</summary>
public static class DimensionChainOrder
{
    /// <summary>Returns the items sorted by increasing position; items at the same position keep their input order.</summary>
    public static List<T> ByPosition<T>(IEnumerable<T> items, Func<T, double> position)
    {
        if (items is null)
        {
            throw new ArgumentNullException(nameof(items));
        }

        if (position is null)
        {
            throw new ArgumentNullException(nameof(position));
        }

        // OrderBy is stable.
        return items.OrderBy(position).ToList();
    }
}
