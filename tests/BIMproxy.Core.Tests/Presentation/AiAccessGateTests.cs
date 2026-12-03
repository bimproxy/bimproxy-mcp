// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Core.Access;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Privacy;

namespace BIMproxy.Core.Tests.Presentation;

public sealed class AiAccessGateTests
{
    [Fact]
    public void Gate_starts_enabled_by_default_and_raises_event_only_on_change()
    {
        var gate = new AiAccessGate();
        var observed = new List<bool>();
        gate.Changed += (_, enabled) => observed.Add(enabled);

        gate.IsEnabled.Should().BeTrue();
        AiAccessGate.Evaluate(gate).Should().BeNull();

        gate.SetEnabled(true);
        observed.Should().BeEmpty();

        gate.SetEnabled(false);
        gate.IsEnabled.Should().BeFalse();
        observed.Should().Equal(false);

        gate.SetEnabled(false);
        observed.Should().Equal(false);

        gate.SetEnabled(true);
        gate.IsEnabled.Should().BeTrue();
        observed.Should().Equal(false, true);
    }

    [Fact]
    public void Refusal_when_off_has_exact_code_message_and_hint_and_renders_via_egress_filter()
    {
        var gate = new AiAccessGate();
        gate.SetEnabled(false);

        BimproxyException? refusal = AiAccessGate.Evaluate(gate);
        refusal.Should().NotBeNull();
        refusal!.Code.Should().Be(ErrorCodes.AiAccessOff);
        refusal.Message.Should().Be("AI access is turned off in Revit.");
        refusal.Hint.Should().Be("Ask the user to turn AI access back on in the BIMproxy panel.");

        var filter = new EgressFilter(PrivacyLevel.Protected, new AliasTable());
        ToolCallResult result = filter.Failure(refusal, "call-42");

        result.IsError.Should().BeTrue();
        string json = result.Content[0].Text!;
        json.Should().Contain("\"code\":\"ai_access_off\"")
            .And.Contain("AI access is turned off in Revit.")
            .And.Contain("Ask the user to turn AI access back on in the BIMproxy panel.");
    }
}
