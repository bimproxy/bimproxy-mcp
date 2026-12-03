// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using BIMproxy.Core.Writes;

namespace BIMproxy.Core.Tests;

public sealed class ParameterCellConflictsTests
{
    [Fact]
    public void The_first_row_wins_and_a_later_row_with_another_value_conflicts_with_it()
    {
        var conflicts = new ParameterCellConflicts();

        conflicts.Register(100, "ALL_MODEL_TYPE_COMMENTS", 3, ConvertedParameterValue.FromText("A")).Should().BeNull();
        conflicts.Register(100, "ALL_MODEL_TYPE_COMMENTS", 7, ConvertedParameterValue.FromText("B")).Should().Be(3);
        conflicts.Register(100, "ALL_MODEL_TYPE_COMMENTS", 9, ConvertedParameterValue.FromText("B")).Should().Be(3, "the first row still owns the target");
    }

    [Fact]
    public void The_same_value_from_another_row_is_not_a_conflict()
    {
        var conflicts = new ParameterCellConflicts();

        conflicts.Register(100, "P", 0, ConvertedParameterValue.FromRealNumber(1.5)).Should().BeNull();
        conflicts.Register(100, "P", 1, ConvertedParameterValue.FromRealNumber(1.5 + 1e-12)).Should().BeNull();
        conflicts.Register(100, "P", 2, ConvertedParameterValue.FromRealNumber(2)).Should().Be(0);
    }

    [Fact]
    public void Other_targets_and_other_parameters_never_conflict()
    {
        var conflicts = new ParameterCellConflicts();

        conflicts.Register(100, "P", 0, ConvertedParameterValue.FromWholeNumber(1)).Should().BeNull();
        conflicts.Register(101, "P", 1, ConvertedParameterValue.FromWholeNumber(2)).Should().BeNull();
        conflicts.Register(100, "Q", 2, ConvertedParameterValue.FromWholeNumber(2)).Should().BeNull();
        conflicts.Register(100, "P", 0, ConvertedParameterValue.FromWholeNumber(5)).Should().BeNull("a row never conflicts with itself");
    }

    [Fact]
    public void A_table_of_2000_rows_by_100_values_is_checked_in_well_under_a_second_or_two()
    {
        var conflicts = new ParameterCellConflicts();
        var clock = Stopwatch.StartNew();

        int found = 0;
        for (int row = 0; row < 2000; row++)
        {
            for (int column = 0; column < 100; column++)
            {
                // Every row writes its own element, and every row also writes the same shared type: same value, no conflict.
                if (conflicts.Register(row, "P" + column, row, ConvertedParameterValue.FromText("v")) is not null
                    || conflicts.Register(-1, "P" + column, row, ConvertedParameterValue.FromText("shared")) is not null)
                {
                    found++;
                }
            }
        }

        clock.Stop();
        found.Should().Be(0);
        clock.ElapsedMilliseconds.Should().BeLessThan(2000, "400000 registrations must not be a bottleneck");
    }
}
