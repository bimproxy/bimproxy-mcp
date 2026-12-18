// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using BIMproxy.Contracts.Tools.Structural;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Analytical;

namespace BIMproxy.Core.Tests.Analytical;

public sealed class AnalyticalStateTests
{
    [Fact]
    public void A_member_state_round_trips_through_the_undo_record()
    {
        var state = new AnalyticalState("Pinned", "000000", "UserDefined", "000110", 0.5235987755982988, 4321, "StructuralRoleBeam", "Gravity", -1, null);

        AnalyticalState.IsEncoded(state.Encode()).Should().BeTrue();
        AnalyticalState.Decode(state.Encode()).Should().Be(state);
    }

    [Fact]
    public void A_panel_state_keeps_only_what_a_panel_has()
    {
        var state = new AnalyticalState(null, null, null, null, null, null, "StructuralRoleFloor", "SlabTwoWay", 77, 0.65617);

        AnalyticalState.Decode(state.Encode()).Should().Be(state);
    }

    [Fact]
    public void Other_records_are_not_analytical()
    {
        AnalyticalState.IsEncoded("regions\n").Should().BeFalse();
        AnalyticalState.IsEncoded(null).Should().BeFalse();
        FluentActions.Invoking(() => AnalyticalState.Decode("regions\n")).Should().Throw<FormatException>();
        FluentActions.Invoking(() => AnalyticalState.Decode("analytical\nnobar")).Should().Throw<FormatException>();
    }

    [Fact]
    public void Every_contract_name_maps_to_an_api_name_and_back()
    {
        foreach (string role in AnalyticalRoleNames.All)
        {
            AnalyticalNames.RoleFromApi(AnalyticalNames.RoleToApi(role)).Should().Be(role);
        }

        foreach (string analyzeAs in AnalyzeAsNames.All)
        {
            AnalyticalNames.AnalyzeAsFromApi(AnalyticalNames.AnalyzeAsToApi(analyzeAs)).Should().Be(analyzeAs);
        }

        AnalyticalNames.RoleToApi("unset").Should().Be("Unset");
        AnalyticalNames.RoleToApi("girder").Should().Be("StructuralRoleGirder");
        AnalyticalNames.AnalyzeAsToApi("gravity_lateral").Should().Be("GravityLateral");
        AnalyticalNames.ReleaseTypeToApi("bending_moment").Should().Be("BendingMoment");
        AnalyticalNames.ReleaseTypeFromApi("UserDefined").Should().Be("user_defined");
    }

    [Fact]
    public void Released_forces_and_moments_become_flags_and_back()
    {
        AnalyticalNames.Flags(["mz", "fx"]).Should().Be("100001");
        AnalyticalNames.Flags([]).Should().Be("000000");
        AnalyticalNames.Released("100001").Should().Equal("fx", "mz");
        AnalyticalNames.Released("bad").Should().BeEmpty();
    }

    [Theory]
    [InlineData("roof")]
    [InlineData("Beam")]
    public void An_unknown_role_is_refused(string role)
    {
        FluentActions.Invoking(() => AnalyticalNames.RoleToApi(role)).Should().Throw<BimproxyException>();
    }

    [Fact]
    public void An_unknown_degree_of_freedom_or_release_is_refused()
    {
        FluentActions.Invoking(() => AnalyticalNames.Flags(["fw"])).Should().Throw<BimproxyException>();
        FluentActions.Invoking(() => AnalyticalNames.ReleaseTypeToApi("user_defined")).Should().Throw<BimproxyException>();
        FluentActions.Invoking(() => AnalyticalNames.AnalyzeAsToApi("two_way")).Should().Throw<BimproxyException>();
    }
}
