// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using BIMproxy.Core.Analysis;
using BIMproxy.Core.Errors;

namespace BIMproxy.Core.Tests.Analysis;

public sealed class WarningFilterTests
{
    private const string Overlap = "OverlapFailures.WallsOverlap";
    private const string Rooms = "RoomFailures.RoomsInSameRegionRooms";

    // Element n sits in [10n, 10n + 1] on x.
    private static AnalysisBox? Unit(long id) => id == 99 ? null : new AnalysisBox(id, 10 * id, 0, 0, (10 * id) + 1, 1, 1);

    private static AnalysisBox Zone(double x0, double x1) => WarningFilter.ZoneOf((x0, -1, -1), (x1, 2, 2));

    [Fact]
    public void Without_a_filter_every_warning_matches()
    {
        var filter = new WarningFilter(null, null, null, Unit);

        filter.IsEmpty.Should().BeTrue();
        filter.Matches(null, [1]).Should().BeTrue();
    }

    [Fact]
    public void Ids_match_when_the_warning_involves_at_least_one()
    {
        var filter = new WarningFilter([5, 7], null, null, Unit);

        filter.Matches(Overlap, [1, 7]).Should().BeTrue("every element of the warning counts, not only the first");
        filter.Matches(Overlap, [1, 2]).Should().BeFalse();
    }

    [Fact]
    public void A_zone_matches_when_one_element_box_touches_it_edges_included()
    {
        var filter = new WarningFilter(null, Zone(20, 30), null, Unit);

        filter.Matches(Overlap, [1, 2]).Should().BeTrue("element 2 is inside");
        filter.Matches(Overlap, [3]).Should().BeTrue("element 3 starts on the edge");
        filter.Matches(Overlap, [1]).Should().BeFalse();
        filter.Matches(Overlap, [99]).Should().BeFalse("an element without a box touches nothing");
        filter.Matches(Overlap, []).Should().BeFalse();
    }

    [Fact]
    public void A_flat_zone_given_in_any_order_is_valid()
    {
        AnalysisBox zone = WarningFilter.ZoneOf((30, 2, 1), (20, -1, 1));

        zone.MinX.Should().Be(20);
        zone.MaxX.Should().Be(30);
        new WarningFilter(null, zone, null, Unit).Matches(Overlap, [2]).Should().BeTrue();
    }

    [Fact]
    public void Failure_names_keep_only_the_named_failures_and_never_a_failure_without_a_name()
    {
        var filter = new WarningFilter(null, null, [Rooms], Unit);

        filter.Matches(Rooms, [1]).Should().BeTrue();
        filter.Matches(Overlap, [1]).Should().BeFalse();
        filter.Matches(null, [1]).Should().BeFalse();
    }

    [Fact]
    public void The_filters_combine()
    {
        var filter = new WarningFilter([2], Zone(20, 30), [Overlap], Unit);

        filter.Matches(Overlap, [2]).Should().BeTrue();
        filter.Matches(Rooms, [2]).Should().BeFalse();
        filter.Matches(Overlap, [3]).Should().BeFalse("outside the ids");
        filter.Matches(Overlap, [2, 1]).Should().BeTrue();
        new WarningFilter([1], Zone(20, 30), [Overlap], Unit).Matches(Overlap, [1]).Should().BeFalse("outside the zone");
    }

    [Fact]
    public void The_box_of_an_element_is_read_once()
    {
        var reads = new List<long>();
        var filter = new WarningFilter(null, Zone(20, 30), null, id =>
        {
            reads.Add(id);
            return Unit(id);
        });

        _ = filter.Matches(Overlap, [1, 2]);
        _ = filter.Matches(Rooms, [2, 1]);

        reads.Should().Equal(1, 2);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(501)]
    public void The_number_of_ids_is_bounded(int count)
    {
        long[] ids = new long[count];
        for (int i = 0; i < count; i++)
        {
            ids[i] = i + 1;
        }

        System.Action act = () => WarningFilter.ValidateIds(ids);

        act.Should().Throw<BimproxyException>();
    }

    [Fact]
    public void An_id_that_is_not_positive_is_refused()
    {
        System.Action act = () => WarningFilter.ValidateIds([3, 0]);

        act.Should().Throw<BimproxyException>();
        WarningFilter.ValidateIds(null);
        WarningFilter.ValidateIds([1, 500]);
    }
}
