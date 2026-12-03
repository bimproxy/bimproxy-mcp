// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Threading;
using BIMproxy.Core.Activity;

namespace BIMproxy.Core.Tests.Activity;

public sealed class ActiveCallCancellerTests
{
    [Fact]
    public void Local_cancel_triggers_linked_token_and_prevents_double_cancel()
    {
        var canceller = new ActiveCallCanceller();
        canceller.CanCancel("call-1").Should().BeFalse();
        canceller.TryCancel("call-1").Should().BeFalse();

        using CallCancellationRegistration registration = canceller.Register("call-1", CancellationToken.None);

        canceller.CanCancel("call-1").Should().BeTrue();
        registration.Token.IsCancellationRequested.Should().BeFalse();
        registration.IsLocallyCancelled.Should().BeFalse();

        canceller.TryCancel("call-1").Should().BeTrue();

        registration.Token.IsCancellationRequested.Should().BeTrue();
        registration.IsLocallyCancelled.Should().BeTrue();
        canceller.CanCancel("call-1").Should().BeFalse();
    }

    [Fact]
    public void External_cancellation_cancels_linked_token_without_marking_local()
    {
        var canceller = new ActiveCallCanceller();
        using var external = new CancellationTokenSource();
        using CallCancellationRegistration registration = canceller.Register("call-2", external.Token);

        external.Cancel();

        registration.Token.IsCancellationRequested.Should().BeTrue();
        registration.IsLocallyCancelled.Should().BeFalse();
    }

    [Fact]
    public void Disposing_registration_unregisters_call()
    {
        var canceller = new ActiveCallCanceller();
        CallCancellationRegistration registration = canceller.Register("call-3", CancellationToken.None);
        canceller.CanCancel("call-3").Should().BeTrue();

        registration.Dispose();

        canceller.CanCancel("call-3").Should().BeFalse();
        canceller.TryCancel("call-3").Should().BeFalse();
    }

    [Fact]
    public void Empty_or_unknown_call_id_is_rejected_cleanly()
    {
        var canceller = new ActiveCallCanceller();
        canceller.CanCancel(string.Empty).Should().BeFalse();
        canceller.TryCancel(string.Empty).Should().BeFalse();
        canceller.CanCancel("missing").Should().BeFalse();
        canceller.TryCancel("missing").Should().BeFalse();
    }
}
