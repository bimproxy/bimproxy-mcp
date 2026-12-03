// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Linq;
using BIMproxy.Core.Geometry;

namespace BIMproxy.Core.Tests.Geometry;

public sealed class DimensionChainOrderTests
{
    [Fact]
    public void Sorts_by_position_whatever_the_id_order()
    {
        var items = new[] { (Id: 3L, Position: 9.0), (Id: 1L, Position: 2.0), (Id: 2L, Position: 5.5) };

        DimensionChainOrder.ByPosition(items, i => i.Position).Select(i => i.Id).Should().Equal(1L, 2L, 3L);
    }

    [Fact]
    public void Is_stable_for_equal_positions_and_handles_negatives()
    {
        var items = new[] { (Id: 10L, Position: 0.0), (Id: 11L, Position: -4.0), (Id: 12L, Position: 0.0) };

        DimensionChainOrder.ByPosition(items, i => i.Position).Select(i => i.Id).Should().Equal(11L, 10L, 12L);
    }
}
