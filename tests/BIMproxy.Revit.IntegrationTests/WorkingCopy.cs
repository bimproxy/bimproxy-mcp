// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Revit.IntegrationTests;
using BIMproxy.Transport.Discovery;
using BIMproxy.Transport.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

[assembly: AssemblyFixture(typeof(WorkingCopy))]

namespace BIMproxy.Revit.IntegrationTests;

/// <summary>
/// Saves the working copy of the active test model once, when the whole integration run ends.
/// Every test leaves the model as it found it (undo_action, rollback, or deleting what it made), so the save persists no
/// test's change. It is needed because Revit marks a document modified after any committed transaction, an undo included,
/// and <c>scripts/stop-revit.ps1</c> refuses to close a modified document. Saving per test would hide a test that leaks a
/// change into the tests after it; saving once at the end does not, and the copy in <c>tests/models/.work</c> is replaced
/// by <c>start-revit.ps1</c> anyway.
/// </summary>
public sealed class WorkingCopy : IAsyncDisposable
{
    private const string MutateLevelMethod = IpcProtocol.DevMethodPrefix + "mutateLevel";
    private const int MaxMessageBytes = 16 * 1024 * 1024;

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Environment.GetEnvironmentVariable("BIMPROXY_INTEGRATION") != "1")
        {
            return;
        }

        IReadOnlyList<SessionInfo> sessions = new SessionStore().ListLive();
        if (sessions.Count == 0)
        {
            return;
        }

        using ClientSession session = await PipeClient.ConnectAsync(
            sessions[0], "BIMproxy.IntegrationTests", "0", MaxMessageBytes, TimeSpan.FromSeconds(10), NullLogger.Instance, CancellationToken.None);
        using JsonDocument save = JsonDocument.Parse("{\"action\":\"save\"}");
        _ = await session.Connection.SendRequestAsync(MutateLevelMethod, save.RootElement.Clone(), CancellationToken.None);
    }
}
