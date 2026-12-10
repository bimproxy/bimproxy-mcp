// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using BIMproxy.Contracts.Tools.Meta;

namespace BIMproxy.Contracts.Tests;

public sealed class UndoActionContractTests
{
    [Fact]
    public void A_call_id_alone_is_valid()
    {
        new UndoActionRequest { CallId = "abc" }.Validate().Should().BeNull();
    }

    [Fact]
    public void Scope_pending_alone_is_valid()
    {
        new UndoActionRequest { Scope = "pending" }.Validate().Should().BeNull();
    }

    [Fact]
    public void Both_or_neither_is_refused()
    {
        new UndoActionRequest { CallId = "abc", Scope = "pending" }.Validate().Should().Contain("not both");
        new UndoActionRequest().Validate().Should().Contain("callId").And.Contain("pending");
        new UndoActionRequest { CallId = "  " }.Validate().Should().NotBeNull();
    }

    [Fact]
    public void An_unknown_scope_is_refused()
    {
        new UndoActionRequest { Scope = "all" }.Validate().Should().Contain("pending");
    }

    [Fact]
    public void The_result_omits_the_call_for_a_pending_undo()
    {
        var result = new UndoActionResult(null, null, 12, 4, 3);
        result.UndoneCalls.Should().Be(3);
        new UndoActionResult("abc", "create_wall", 1, 0).UndoneCalls.Should().Be(1);
    }

    [Fact]
    public void The_description_mentions_the_scope()
    {
        UndoActionTool.Descriptor.Description.Should().Contain("pending");
    }
}
