// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Linq;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Tools.Levels;
using BIMproxy.Core.Content;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Paging;
using BIMproxy.Core.Units;

namespace BIMproxy.Core.Tests;

public sealed class ModelTextFactoryTests
{
    private readonly ModelTextFactory _factory = new(BimproxyLimits.Default with { MaxModelTextLength = 5 });

    [Theory]
    [InlineData(null, "")]
    [InlineData("", "")]
    [InlineData("abc", "abc")]
    [InlineData("abcde", "abcde")]
    public void Short_texts_are_kept_verbatim(string? raw, string expected)
    {
        ModelText text = _factory.Create(raw, DataClass.FreeText);

        text.Value.Should().Be(expected);
        text.IsTruncated.Should().BeFalse();
    }

    [Fact]
    public void Long_texts_are_truncated_with_a_marker()
    {
        ModelText text = _factory.Create("abcdefgh", DataClass.FreeText);

        text.Value.Should().Be("abcdefgh");
        text.RenderLimit.Should().Be(5);
        text.IsTruncated.Should().BeTrue();
    }

    [Fact]
    public void Truncation_never_splits_a_surrogate_pair()
    {
        ModelText text = _factory.Create("abcd\U0001F600xyz", DataClass.FreeText);

        var filter = new BIMproxy.Core.Privacy.EgressFilter(BIMproxy.Contracts.Privacy.PrivacyLevel.Open, new BIMproxy.Core.Privacy.AliasTable());
        filter.Render(text).Should().Be("abcd" + ModelText.TruncationMarker);
    }

    [Fact]
    public void Invalid_limit_is_refused()
    {
        Action act = () => _ = new ModelTextFactory(BimproxyLimits.Default with { MaxModelTextLength = 0 });

        act.Should().Throw<ArgumentOutOfRangeException>();
    }
}

public sealed class PaginatorTests
{
    private static readonly int[] Items = Enumerable.Range(0, 250).ToArray();
    private readonly Paginator _paginator = new(BimproxyLimits.Default);

    [Fact]
    public void First_page_uses_the_default_size()
    {
        Page<int> page = Paginator.Paginate(Items, _paginator.GetWindow(new ListLevelsRequest()), i => i);

        page.Items.Should().HaveCount(100);
        page.TotalCount.Should().Be(250);
        page.NextCursor.Should().NotBeNull();
    }

    [Fact]
    public void Following_cursors_visits_every_item_once()
    {
        var seen = new System.Collections.Generic.List<int>();
        string? cursor = null;
        do
        {
            Page<int> page = Paginator.Paginate(Items, _paginator.GetWindow(new ListLevelsRequest { Limit = 70, Cursor = cursor }), i => i);
            seen.AddRange(page.Items);
            cursor = page.NextCursor;
        }
        while (cursor is not null);

        seen.Should().Equal(Items);
    }

    [Fact]
    public void Projection_runs_only_for_the_page()
    {
        int projected = 0;
        Paginator.Paginate(Items, _paginator.GetWindow(new ListLevelsRequest { Limit = 3 }), i => ++projected);

        projected.Should().Be(3);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(501)]
    public void Out_of_range_limit_is_a_structured_error(int limit)
    {
        Action act = () => _paginator.GetWindow(new ListLevelsRequest { Limit = limit });

        act.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.InvalidArguments);
    }

    [Theory]
    [InlineData("not-a-cursor")]
    [InlineData("")]
    [InlineData("bzE6LTE")]
    [InlineData("%%%")]
    public void Invalid_cursor_is_a_structured_error(string cursor)
    {
        Action act = () => _paginator.GetWindow(new ListLevelsRequest { Cursor = cursor });

        act.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.InvalidArguments);
    }

    [Fact]
    public void Cursor_beyond_the_end_returns_an_empty_last_page()
    {
        Page<int> page = Paginator.Paginate(Items, new PageWindow(1000, 10), i => i);

        page.Items.Should().BeEmpty();
        page.NextCursor.Should().BeNull();
    }

    [Fact]
    public void Cursor_round_trips()
    {
        Paginator.DecodeCursor(Paginator.EncodeCursor(1234)).Should().Be(1234);
    }
}

public sealed class QuantitiesTests
{
    [Theory]
    [InlineData(3.20000000001, 3.2)]
    [InlineData(-0.00001, 0)]
    [InlineData(1.23456, 1.2346)]
    [InlineData(-1.23455, -1.2346)]
    public void Lengths_are_rounded_to_a_tenth_of_a_millimetre(double input, double expected)
    {
        Quantities.RoundLength(input).Should().Be(expected);
    }

    [Fact]
    public void Negative_zero_is_normalized()
    {
        double.IsNegative(Quantities.RoundLength(-0.000001)).Should().BeFalse();
        double.IsNegative(Quantities.RoundArea(-0.000001)).Should().BeFalse();
        double.IsNegative(Quantities.RoundVolume(-0.000001)).Should().BeFalse();
        double.IsNegative(Quantities.RoundAngle(-0.00000001)).Should().BeFalse();
        double.IsNegative(Quantities.RoundNumber(-0.00000001)).Should().BeFalse();
    }

    [Theory]
    [InlineData(18.00000001, ParameterQuantityKind.Area, 18.0)]
    [InlineData(3.600049, ParameterQuantityKind.Volume, 3.6)]
    [InlineData(1.57079632679, ParameterQuantityKind.Angle, 1.570796)]
    [InlineData(0.30000000000000004, ParameterQuantityKind.Other, 0.3)]
    public void Try_round_finite_rounds_by_quantity_kind(double input, ParameterQuantityKind kind, double expected)
    {
        Quantities.TryRoundFinite(input, kind, out double rounded).Should().BeTrue();
        rounded.Should().Be(expected);
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    public void Try_round_finite_rejects_non_finite_values(double input)
    {
        Quantities.TryRoundFinite(input, ParameterQuantityKind.Length, out _).Should().BeFalse();
    }
}
