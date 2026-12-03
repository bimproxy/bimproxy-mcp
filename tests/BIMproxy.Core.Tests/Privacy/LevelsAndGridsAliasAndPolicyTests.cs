// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Grids;
using BIMproxy.Contracts.Tools.Levels;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Privacy;
using BIMproxy.Core.Writes;

namespace BIMproxy.Core.Tests.Privacy;

public sealed class LevelsAndGridsAliasAndPolicyTests
{
    [Fact]
    public void Create_level_modify_level_and_create_grid_rehydrate_name_aliases_and_reject_unknown_aliases()
    {
        var table = new AliasTable();
        string projectAlias = table.GetOrAdd("Canary Tower", Aliases.Project);
        var egress = new EgressFilter(PrivacyLevel.Protected, table);

        var createLevel = new CreateLevelRequest
        {
            Name = $"L02 {projectAlias}",
            Elevation = 6.4,
            IdempotencyKey = "REQ_999",
        };
        CreateLevelRequest rehydratedCreate = AliasRehydrator.Rehydrate(
            createLevel,
            ContractsJsonContext.Default.CreateLevelRequest,
            egress);
        rehydratedCreate.Name.Should().Be("L02 Canary Tower");
        rehydratedCreate.IdempotencyKey.Should().Be("REQ_999");

        var modifyLevel = new ModifyLevelRequest
        {
            Id = 311,
            Name = $"{projectAlias} Roof",
            Elevation = 9.6,
        };
        ModifyLevelRequest rehydratedModify = AliasRehydrator.Rehydrate(
            modifyLevel,
            ContractsJsonContext.Default.ModifyLevelRequest,
            egress);
        rehydratedModify.Name.Should().Be("Canary Tower Roof");

        var createGrid = new CreateGridRequest
        {
            Name = $"{projectAlias}-A",
            Start = [0, 0],
            End = [10, 0],
        };
        CreateGridRequest rehydratedGrid = AliasRehydrator.Rehydrate(
            createGrid,
            ContractsJsonContext.Default.CreateGridRequest,
            egress);
        rehydratedGrid.Name.Should().Be("Canary Tower-A");

        Action unknownLevelAlias = () => AliasRehydrator.Rehydrate(
            new CreateLevelRequest { Name = "L02 PROJECT_999", Elevation = 6.4 },
            ContractsJsonContext.Default.CreateLevelRequest,
            egress);
        unknownLevelAlias.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.UnknownAlias);

        Action unknownGridAlias = () => AliasRehydrator.Rehydrate(
            new CreateGridRequest { Name = "PROJECT_999-A", Start = [0, 0], End = [10, 0] },
            ContractsJsonContext.Default.CreateGridRequest,
            egress);
        unknownGridAlias.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.UnknownAlias);
    }

    [Fact]
    public void Delete_level_policy_always_requires_confirmation_even_for_a_single_level_without_dependents()
    {
        var impact = new WriteImpact(
            CreateCount: 0,
            ModifyCount: 0,
            DeleteCount: 1,
            DeletedKinds: SensitiveDeletedKinds.Level,
            Summary: "Delete 1 level (total 1 element(s): 1 level, 0 view(s), 0 hosted element(s)).",
            AlwaysConfirm: true);

        PolicyDecision unconfirmed = WritePolicy.Decide(
            DeleteLevelTool.Descriptor.Risk,
            impact,
            WriteThresholds.Default,
            confirm: false);
        unconfirmed.Action.Should().Be(PolicyAction.Confirm);
        unconfirmed.Reversible.Should().BeFalse();
        unconfirmed.EffectiveRisk.Should().Be(RiskLevel.Destructive);

        PolicyDecision confirmed = WritePolicy.Decide(
            DeleteLevelTool.Descriptor.Risk,
            impact,
            WriteThresholds.Default,
            confirm: true);
        confirmed.Action.Should().Be(PolicyAction.Run);
        confirmed.Reversible.Should().BeFalse();
    }
}
