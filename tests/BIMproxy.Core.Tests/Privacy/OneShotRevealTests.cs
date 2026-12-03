// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools.Levels;
using BIMproxy.Core.Privacy;

namespace BIMproxy.Core.Tests.Privacy;

public sealed class OneShotRevealTests
{
    [Fact]
    public void Authorized_alias_is_sent_in_clear_for_next_response_only_then_masked_again()
    {
        var table = new AliasTable();
        string projectAlias = table.GetOrAdd("Tour Horizon Canary", Aliases.Project);
        string clientAlias = table.GetOrAdd("Acme Canary Holdings", Aliases.Client);

        var reveals = new OneShotRevealStore();
        var baseFilter = new EgressFilter(PrivacyLevel.Protected, table);

        // Before reveal: both project and client are masked everywhere.
        ToolCallResult before = BuildSampleResponse(baseFilter);
        string beforeJson = before.Content[0].Text!;
        beforeJson.Should().Contain(projectAlias).And.Contain(clientAlias);
        beforeJson.Should().NotContain("Tour Horizon Canary").And.NotContain("Acme Canary Holdings");

        // User authorizes one-shot reveal for PROJECT_1 only in session-1.
        reveals.Grant("session-1", "proj-A", projectAlias).Should().BeTrue();
        reveals.IsPending("proj-A", projectAlias).Should().BeTrue();
        reveals.IsPending("proj-A", clientAlias).Should().BeFalse();

        // Next response in session-1: PROJECT_1 is sent in clear (both direct identity field and inline text),
        // while CLIENT_1 remains masked.
        IReadOnlyCollection<string> granted = reveals.ConsumeForNextResponse("session-1", "proj-A");
        granted.Should().ContainSingle().Which.Should().Be(projectAlias);
        reveals.IsPending("proj-A", projectAlias).Should().BeFalse();

        ToolCallResult revealedResult = BuildSampleResponse(baseFilter.WithRevealedAliases(granted));
        string revealedJson = revealedResult.Content[0].Text!;
        revealedJson.Should().Contain("Tour Horizon Canary");
        revealedJson.Should().NotContain(projectAlias);
        revealedJson.Should().Contain(clientAlias);
        revealedJson.Should().NotContain("Acme Canary Holdings");

        // Following response in session-1: grant was consumed, so PROJECT_1 is masked again.
        IReadOnlyCollection<string> secondCallGranted = reveals.ConsumeForNextResponse("session-1", "proj-A");
        secondCallGranted.Should().BeEmpty();

        ToolCallResult after = BuildSampleResponse(baseFilter.WithRevealedAliases(secondCallGranted));
        string afterJson = after.Content[0].Text!;
        afterJson.Should().Contain(projectAlias).And.Contain(clientAlias);
        afterJson.Should().NotContain("Tour Horizon Canary").And.NotContain("Acme Canary Holdings");

        // AliasTable itself was never altered: rehydration still restores the real value.
        table.Rehydrate("Comment for " + projectAlias).Should().Be("Comment for Tour Horizon Canary");
    }

    [Fact]
    public void One_shot_reveal_is_isolated_to_its_own_mcp_session_and_cleared_on_disconnect()
    {
        var reveals = new OneShotRevealStore();
        reveals.Grant("session-A", "proj-1", "PROJECT_1").Should().BeTrue();

        // Different MCP session never sees session-A's reveal and does not consume it.
        reveals.ConsumeForNextResponse("session-B", "proj-1").Should().BeEmpty();
        reveals.IsPendingForSession("session-A", "proj-1", "PROJECT_1").Should().BeTrue();

        // Disconnecting session-A immediately wipes the unconsumed reveal.
        reveals.ClearSession("session-A");
        reveals.IsPending("proj-1", "PROJECT_1").Should().BeFalse();
        reveals.ConsumeForNextResponse("session-A", "proj-1").Should().BeEmpty();
    }

    [Fact]
    public void Next_response_on_a_different_project_still_consumes_session_grant_so_it_never_lingers()
    {
        var reveals = new OneShotRevealStore();
        reveals.Grant("session-1", "proj-A", "PROJECT_1").Should().BeTrue();

        // Next response in session-1 targets proj-B -> gets nothing for proj-B, and proj-A's grant is consumed.
        reveals.ConsumeForNextResponse("session-1", "proj-B").Should().BeEmpty();
        reveals.IsPending("proj-A", "PROJECT_1").Should().BeFalse();
        reveals.ConsumeForNextResponse("session-1", "proj-A").Should().BeEmpty();
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not_an_alias")]
    [InlineData("PROJECT_1 extra")]
    [InlineData("Tour Horizon")]
    public void Store_rejects_non_alias_tokens(string invalidAlias)
    {
        var reveals = new OneShotRevealStore();
        Action act = () => reveals.Grant("session-1", "proj-1", invalidAlias);
        act.Should().Throw<ArgumentException>();
        OneShotRevealStore.IsValidAlias(invalidAlias).Should().BeFalse();
    }

    private static ToolCallResult BuildSampleResponse(EgressFilter filter)
    {
        var doc = new DocumentRef(
            "doc-1",
            new ModelText("Tour Horizon Canary", false, DataClass.ProjectIdentity, Aliases.Project),
            true);
        var levels = new Page<LevelInfo>(
            [
                new LevelInfo(
                    new ElementRef(101, "u-101"),
                    new ModelText("Level 0 - Tour Horizon Canary / Acme Canary Holdings", false, DataClass.FreeText),
                    0.0,
                    true),
            ],
            1,
            null);
        var response = new ToolResponse<Page<LevelInfo>>(
            levels,
            doc,
            "doc-1.epoch.1",
            UnitsInfo.MetresProject,
            ListLevelsTool.Descriptor.UntrustedFields,
            []);
        return filter.Success(response, ContractsJsonContext.Default.ToolResponsePageLevelInfo);
    }
}
