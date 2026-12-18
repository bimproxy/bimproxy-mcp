// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Linq;
using BIMproxy.Core.Writes;

namespace BIMproxy.Core.Tests.Writes;

public sealed class TypeChoicesTests
{
    [Fact]
    public void Format_lists_names_with_ids_or_none()
    {
        TypeChoices.Format([]).Should().Be("(none)");
        TypeChoices.Format([("Floor Plan", 101), ("Structural Plan", 205)]).Should().Be("Floor Plan (id 101), Structural Plan (id 205)");
    }

    [Fact]
    public void Format_counts_the_types_past_the_limit()
    {
        (string, long)[] types = Enumerable.Range(1, TypeChoices.MaxListed + 3).Select(i => ("T" + i, (long)i)).ToArray();

        string text = TypeChoices.Format(types);

        text.Should().StartWith("T1 (id 1), ").And.EndWith("T50 (id 50) (+3 more)");
    }
}
