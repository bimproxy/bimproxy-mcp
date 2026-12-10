// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Reflection;
using System.Text.Json;
using System.Threading.Tasks;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Transport.Discovery;
using BIMproxy.Transport.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit.v3;

[assembly: BIMproxy.Revit.IntegrationTests.ResetWriteWindowBeforeEachTest]

namespace BIMproxy.Revit.IntegrationTests;

/// <summary>
/// Starts every integration test with an empty cumulative write window (ADR 0020). The window lives in the add-in's memory
/// and spans 10 minutes, so the unconfirmed deletes of the whole suite add up: whether the 50-delete threshold is crossed then
/// depends only on the order in which xunit runs the classes (it changes with the path of the build), not on the code under
/// test. The window itself is exercised by AuditHardeningInRevitTests, which resets it on its own.
/// </summary>
[AttributeUsage(AttributeTargets.Assembly)]
internal sealed class ResetWriteWindowBeforeEachTestAttribute : BeforeAfterTestAttribute
{
    private const string ResetWriteWindowMethod = IpcProtocol.DevMethodPrefix + "resetWriteWindow";

    public override void Before(MethodInfo methodUnderTest, IXunitTest test) =>
        Task.Run(ResetAsync).GetAwaiter().GetResult();

    private static async Task ResetAsync()
    {
        if (Environment.GetEnvironmentVariable("BIMPROXY_INTEGRATION") != "1")
        {
            return;
        }

        var sessions = new SessionStore().ListLive();
        if (sessions.Count == 0)
        {
            return;
        }

        try
        {
            using ClientSession dev = await PipeClient.ConnectAsync(
                sessions[0], "BIMproxy.IntegrationTests", "0", 1024 * 1024, TimeSpan.FromSeconds(10), NullLogger.Instance, TestContext.Current.CancellationToken);
            _ = await dev.Connection.SendRequestAsync(ResetWriteWindowMethod, JsonDocument.Parse("{}").RootElement.Clone(), TestContext.Current.CancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Without a reachable dev pipe the test itself fails with a clearer message.
        }
    }
}
