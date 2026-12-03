// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools.Views;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Privacy;

namespace BIMproxy.Core.Tests.Privacy;

/// <summary>Verifies write-side alias rehydration for the view requests.</summary>
public sealed class ViewsAliasRehydrationTests
{
    [Fact]
    public void View_name_aliases_are_rehydrated_while_technical_fields_stay_untouched()
    {
        var aliases = new AliasTable();
        string projectAlias = aliases.GetOrAdd("Canary Tower", Aliases.Project);

        var createReq = new CreateViewRequest
        {
            Kind = CreateViewKinds.FloorPlan,
            Name = "L01 " + projectAlias,
            LevelId = 311,
            IdempotencyKey = "PROJECT_999",
        };
        CreateViewRequest rehydratedCreate = AliasRehydrator.Rehydrate(
            createReq,
            ContractsJsonContext.Default.CreateViewRequest,
            PrivacyLevel.Protected,
            aliases);
        rehydratedCreate.Name.Should().Be("L01 Canary Tower");
        rehydratedCreate.Kind.Should().Be(CreateViewKinds.FloorPlan);
        rehydratedCreate.IdempotencyKey.Should().Be("PROJECT_999");

        var renameReq = new RenameViewRequest
        {
            ViewId = 601,
            Name = projectAlias + " - \\PROJECT_999",
        };
        RenameViewRequest rehydratedRename = AliasRehydrator.Rehydrate(
            renameReq,
            ContractsJsonContext.Default.RenameViewRequest,
            PrivacyLevel.Protected,
            aliases);
        rehydratedRename.Name.Should().Be("Canary Tower - PROJECT_999");

        var dupReq = new DuplicateViewRequest
        {
            ViewId = 601,
            Mode = DuplicateViewModes.WithDetailing,
            Name = "Copy " + projectAlias,
        };
        DuplicateViewRequest rehydratedDup = AliasRehydrator.Rehydrate(
            dupReq,
            ContractsJsonContext.Default.DuplicateViewRequest,
            PrivacyLevel.Protected,
            aliases);
        rehydratedDup.Name.Should().Be("Copy Canary Tower");
        rehydratedDup.Mode.Should().Be(DuplicateViewModes.WithDetailing);
    }

    [Fact]
    public void Invented_alias_in_view_name_throws_unknown_alias()
    {
        var aliases = new AliasTable();
        _ = aliases.GetOrAdd("Canary Tower", Aliases.Project);

        var createReq = new CreateViewRequest
        {
            Kind = CreateViewKinds.ThreeD,
            Name = "3D PROJECT_999",
        };

        Action act = () => _ = AliasRehydrator.Rehydrate(
            createReq,
            ContractsJsonContext.Default.CreateViewRequest,
            PrivacyLevel.Protected,
            aliases);

        act.Should().Throw<BimproxyException>()
            .Which.Code.Should().Be(ErrorCodes.UnknownAlias);
    }
}
