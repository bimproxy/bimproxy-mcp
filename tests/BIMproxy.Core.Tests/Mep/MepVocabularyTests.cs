// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using BIMproxy.Contracts.Tools.Mep;
using BIMproxy.Core.Mep;

namespace BIMproxy.Core.Tests.Mep;

public sealed class MepVocabularyTests
{
    [Theory]
    [InlineData("elbows", "Elbows")]
    [InlineData("mechanical_joints", "MechanicalJoints")]
    [InlineData("transitions_rectangular_to_round", "TransitionsRectangularToRound")]
    public void Routing_groups_map_to_the_Revit_names_and_back(string group, string revit)
    {
        MepVocabulary.RoutingGroupToRevit(group).Should().Be(revit);
        MepVocabulary.RoutingGroupFromRevit(revit).Should().Be(group);
    }

    [Fact]
    public void Every_routing_group_round_trips_and_unknown_groups_are_refused()
    {
        foreach (string group in RoutingGroups.All)
        {
            MepVocabulary.RoutingGroupFromRevit(MepVocabulary.RoutingGroupToRevit(group)!).Should().Be(group);
        }

        MepVocabulary.RoutingGroupToRevit("undefined").Should().BeNull();
        MepVocabulary.RoutingGroupToRevit(null).Should().BeNull();
    }

    [Theory]
    [InlineData(null, "PowerCircuit")]
    [InlineData("power", "PowerCircuit")]
    [InlineData("fire_alarm", "FireAlarm")]
    [InlineData("nurse_call", "NurseCall")]
    [InlineData("data", "Data")]
    [InlineData("power_balanced", null)]
    public void Circuit_types_map_to_the_Revit_names(string? type, string? revit) =>
        MepVocabulary.CircuitTypeToRevit(type).Should().Be(revit);

    [Fact]
    public void Ids_round_trip_and_malformed_parts_are_skipped()
    {
        string text = MepVocabulary.JoinIds([12, 3000000000L, 7]);

        text.Should().Be("12,3000000000,7");
        MepVocabulary.SplitIds(text).Should().Equal(12, 3000000000L, 7);
        MepVocabulary.SplitIds("4,x,,-1,5").Should().Equal(4, 5);
        MepVocabulary.SplitIds(null).Should().BeEmpty();
    }

    [Fact]
    public void Routing_rule_payload_round_trips_with_semicolons_in_the_description()
    {
        var rule = new RoutingRulePayload("Elbows", 2, 4567, 0.1, null, "a;b; c");

        RoutingRulePayload? read = RoutingRulePayload.Decode(rule.Encode());

        read.Should().Be(rule);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Elbows;x;1;;;d")]
    [InlineData("Elbows;1;2;abc;;d")]
    [InlineData(";1;2;;;d")]
    [InlineData("Elbows;1;2;;")]
    public void Malformed_routing_rule_payloads_are_refused(string? text) =>
        RoutingRulePayload.Decode(text).Should().BeNull();
}
