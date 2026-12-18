// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Coordination;
using BIMproxy.Core.Coordination;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Settings;

namespace BIMproxy.Core.Tests.Coordination;

public sealed class CentralModelRulesTests
{
    private static CentralModelRequest Request(string operation, string? comment = null, bool? relinquishAll = null) =>
        new() { Operation = operation, Comment = comment, RelinquishAll = relinquishAll };

    private static BimproxyException Refused(Action act) => act.Should().Throw<BimproxyException>().Which;

    [Fact]
    public void A_synchronization_needs_a_clean_comment()
    {
        Refused(() => CentralModelRules.Check(Request("synchronize"))).Message.Should().Contain("comment");
        Refused(() => CentralModelRules.Check(Request("synchronize", new string('x', 301)))).Message.Should().Contain("too long");
        Refused(() => CentralModelRules.Check(Request("synchronize", "a\nb"))).Message.Should().Contain("control");

        CentralModelPlan plan = CentralModelRules.Check(Request("synchronize", "  Walls moved  ", true));

        plan.Comment.Should().Be("Walls moved");
        plan.RelinquishAll.Should().BeTrue();
        plan.NeedsHumanApproval.Should().BeTrue();
    }

    [Theory]
    [InlineData("reload_latest")]
    [InlineData("relinquish")]
    public void Other_operations_take_no_comment(string operation)
    {
        Refused(() => CentralModelRules.Check(Request(operation, "x"))).Message.Should().Contain("synchronize");
        CentralModelRules.Check(Request(operation)).NeedsHumanApproval.Should().BeFalse();
    }

    [Fact]
    public void Only_reload_latest_works_with_the_setting_off()
    {
        CentralModelRules.EnsureAllowed(CentralModelRules.Check(Request("reload_latest")), centralActionsEnabled: false);
        Refused(() => CentralModelRules.EnsureAllowed(CentralModelRules.Check(Request("relinquish")), false)).Message.Should().Contain("Synchronize with central");
        Refused(() => CentralModelRules.EnsureAllowed(CentralModelRules.Check(Request("synchronize", "c")), false)).Code.Should().Be(ErrorCodes.InvalidArguments);
        CentralModelRules.EnsureAllowed(CentralModelRules.Check(Request("synchronize", "c")), true);
    }

    [Fact]
    public void Enabling_worksharing_needs_the_setting()
    {
        CentralModelRules.EnsureEnableWorksharingAllowed(true);
        Refused(() => CentralModelRules.EnsureEnableWorksharingAllowed(false)).Message.Should().Contain("Synchronize with central");
    }

    [Fact]
    public void Documents_without_a_central_model_are_refused()
    {
        CentralModelRules.EnsureDocument(new CentralModelFacts(true, false, false, false, false));
        Refused(() => CentralModelRules.EnsureDocument(new CentralModelFacts(false, false, false, false, false))).Message.Should().Contain("not workshared");
        Refused(() => CentralModelRules.EnsureDocument(new CentralModelFacts(true, true, false, false, false))).Message.Should().Contain("detached");
        Refused(() => CentralModelRules.EnsureDocument(new CentralModelFacts(true, false, true, false, false))).Code.Should().Be(ErrorCodes.DocumentReadOnly);
        Refused(() => CentralModelRules.EnsureDocument(new CentralModelFacts(true, false, false, false, true))).Message.Should().Contain("project");
    }

    [Fact]
    public void The_tool_is_never_a_read_and_says_it_publishes_to_the_team()
    {
        CentralModelTool.Descriptor.Risk.Should().Be(RiskLevel.Write);
        CentralModelTool.Descriptor.Annotations.Destructive.Should().BeTrue();
        CentralModelTool.Descriptor.Description.Should().Contain("WHOLE TEAM").And.Contain("cannot undo").And.Contain("execute_batch");
    }

    [Fact]
    public void The_setting_is_off_by_default_and_round_trips()
    {
        BimproxySettings.Default.CentralActionsEnabled.Should().BeFalse();
        BimproxySettings.Parse("{}", out _).CentralActionsEnabled.Should().BeFalse();

        string path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "bimproxy-central-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            var store = new BimproxySettingsStore(BimproxySettings.Default, path);
            store.UpdateCentralActionsEnabled(true).Should().BeTrue();
            BimproxySettings.Load(path, out _).CentralActionsEnabled.Should().BeTrue();
            store.UpdateCentralActionsEnabled(false).Should().BeTrue();
            BimproxySettings.Load(path, out _).CentralActionsEnabled.Should().BeFalse();
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }
}
