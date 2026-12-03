// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using BIMproxy.Core.Execution;

namespace BIMproxy.Core.Tests.Execution;

public sealed class ShutdownStateTests
{
    [Fact]
    public void Begin_raises_the_flag_once_and_is_idempotent()
    {
        ShutdownState.ResetForTests();
        try
        {
            ShutdownState.IsShuttingDown.Should().BeFalse();
            ShutdownState.Begin().Should().BeTrue();
            ShutdownState.IsShuttingDown.Should().BeTrue();
            ShutdownState.Begin().Should().BeFalse();
            ShutdownState.IsShuttingDown.Should().BeTrue();
        }
        finally
        {
            ShutdownState.ResetForTests();
        }
    }
}
