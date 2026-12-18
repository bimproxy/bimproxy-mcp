// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using BIMproxy.Contracts.Tools.Architecture;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Geometry;

namespace BIMproxy.Core.Tests.Geometry;

/// <summary>Openings: the arguments each kind takes and the rectangle of a wall opening.</summary>
public sealed class OpeningRulesTests
{
    private static readonly double[][] Square = [[0, 0], [1, 0], [1, 1], [0, 1]];

    [Fact]
    public void A_wall_opening_gives_its_rectangle_and_the_bottom_defaults_to_the_base()
    {
        WallOpeningRectangle? rectangle = OpeningRules.Check(new CreateOpeningRequest { Kind = "wall", HostId = 10, From = 1, To = 2.2, Top = 2.1 });

        rectangle.Should().Be(new WallOpeningRectangle(1, 2.2, 0, 2.1));
    }

    [Fact]
    public void A_wall_opening_needs_a_host_and_its_extent()
    {
        Refusal(() => OpeningRules.Check(new CreateOpeningRequest { Kind = "wall", From = 1, To = 2, Top = 2 })).Message.Should().Contain("hostId");
        Refusal(() => OpeningRules.Check(new CreateOpeningRequest { Kind = "wall", HostId = 10, From = 1, To = 2 })).Message.Should().Contain("'from', 'to' and 'top'");
        Refusal(() => OpeningRules.Check(new CreateOpeningRequest { Kind = "wall", HostId = 10, From = 2, To = 1, Top = 2 })).Message.Should().Contain("'from' must be less than 'to'");
        Refusal(() => OpeningRules.Check(new CreateOpeningRequest { Kind = "wall", HostId = 10, From = 1, To = 2, Bottom = 2, Top = 1 })).Message.Should().Contain("'bottom' must be less than 'top'");
        Refusal(() => OpeningRules.Check(new CreateOpeningRequest { Kind = "wall", HostId = 10, From = 1, To = double.NaN, Top = 2 })).Message.Should().Contain("'to'");
        Refusal(() => OpeningRules.Check(new CreateOpeningRequest { Kind = "wall", HostId = 10, From = 1, To = 2, Top = 2, Profile = Square })).Message.Should().Contain("do not apply");
    }

    [Fact]
    public void A_shaft_needs_two_different_levels_and_a_profile_and_no_host()
    {
        OpeningRules.Check(new CreateOpeningRequest { Kind = "shaft", BottomLevelId = 1, TopLevelId = 2, Profile = Square }).Should().BeNull();

        Refusal(() => OpeningRules.Check(new CreateOpeningRequest { Kind = "shaft", BottomLevelId = 1, Profile = Square })).Message.Should().Contain("'bottomLevelId' and 'topLevelId'");
        Refusal(() => OpeningRules.Check(new CreateOpeningRequest { Kind = "shaft", BottomLevelId = 1, TopLevelId = 1, Profile = Square })).Message.Should().Contain("same level");
        Refusal(() => OpeningRules.Check(new CreateOpeningRequest { Kind = "shaft", BottomLevelId = 1, TopLevelId = 2 })).Message.Should().Contain("'profile'");
        Refusal(() => OpeningRules.Check(new CreateOpeningRequest { Kind = "shaft", BottomLevelId = 1, TopLevelId = 2, Profile = Square, HostId = 5 })).Message.Should().Contain("do not apply");
    }

    [Theory]
    [InlineData("vertical")]
    [InlineData("by_face")]
    public void An_opening_in_a_host_needs_the_host_and_a_profile(string kind)
    {
        OpeningRules.Check(new CreateOpeningRequest { Kind = kind, HostId = 5, Profile = Square }).Should().BeNull();

        Refusal(() => OpeningRules.Check(new CreateOpeningRequest { Kind = kind, Profile = Square })).Message.Should().Contain("hostId");
        Refusal(() => OpeningRules.Check(new CreateOpeningRequest { Kind = kind, HostId = 5, Profile = [[0, 0], [1, 1]] })).Message.Should().Contain("3 to 200");
        Refusal(() => OpeningRules.Check(new CreateOpeningRequest { Kind = kind, HostId = 5, Profile = Square, TopLevelId = 3 })).Message.Should().Contain("do not apply");
    }

    [Fact]
    public void An_unknown_kind_is_refused_with_the_choices()
    {
        BimproxyException error = Refusal(() => OpeningRules.Check(new CreateOpeningRequest { Kind = "dormer" }));

        error.Message.Should().Contain("wall, shaft, vertical or by_face");
    }

    [Fact]
    public void A_wall_opening_must_lie_inside_the_wall()
    {
        var rectangle = new WallOpeningRectangle(1, 2, 0, 2.1);

        OpeningRules.CheckInsideWall(rectangle, 5, 2.7, 0.001);
        OpeningRules.CheckInsideWall(new WallOpeningRectangle(0, 5, 0, 2.7), 5, 2.7, 0.001);

        Refusal(() => OpeningRules.CheckInsideWall(new WallOpeningRectangle(-0.5, 2, 0, 2), 5, 2.7, 0.001)).Message.Should().Contain("along the wall");
        Refusal(() => OpeningRules.CheckInsideWall(new WallOpeningRectangle(1, 5.5, 0, 2), 5, 2.7, 0.001)).Message.Should().Contain("5 m");
        Refusal(() => OpeningRules.CheckInsideWall(new WallOpeningRectangle(1, 2, 0, 3), 5, 2.7, 0.001)).Message.Should().Contain("higher than the wall");
        Refusal(() => OpeningRules.CheckInsideWall(new WallOpeningRectangle(1, 1.0001, 0, 2), 5, 2.7, 0.001)).Message.Should().Contain("too small");
    }

    private static BimproxyException Refusal(Action action)
    {
        BimproxyException error = Assert.Throws<BimproxyException>(action);
        error.Code.Should().Be("invalid_arguments");
        error.Hint.Should().NotBeNullOrWhiteSpace();
        return error;
    }
}
