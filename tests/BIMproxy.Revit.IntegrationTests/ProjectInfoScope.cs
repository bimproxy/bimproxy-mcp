// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Text.Json;
using System.Threading.Tasks;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Transport.Hosting;

namespace BIMproxy.Revit.IntegrationTests;

/// <summary>
/// Sets Project Information through the Debug-only <c>bimproxy/dev/setProjectInfo</c> and puts the previous values back when
/// disposed, also when the test fails: a test leaves the shared test model as it found it.
/// Use: <c>await using ProjectInfoScope info = await ProjectInfoScope.SetAsync(dev, json);</c>.
/// </summary>
internal sealed class ProjectInfoScope : IAsyncDisposable
{
    private const string SetProjectInfoMethod = IpcProtocol.DevMethodPrefix + "setProjectInfo";

    private readonly ClientSession _session;
    private readonly JsonElement _previous;

    private ProjectInfoScope(ClientSession session, JsonElement result)
    {
        _session = session;
        Result = result;
        _previous = result.GetProperty("previous").Clone();
    }

    /// <summary>Gets the answer of the hook (<c>projectKey</c>, <c>previous</c>).</summary>
    public JsonElement Result { get; }

    /// <summary>Sets the given Project Information values and remembers the previous ones.</summary>
    /// <param name="session">Dev session.</param>
    /// <param name="values">JSON object with <c>clientName</c>, <c>projectName</c>, <c>address</c>, <c>author</c> (each optional).</param>
    /// <returns>The scope; dispose it to restore.</returns>
    public static async Task<ProjectInfoScope> SetAsync(ClientSession session, string values)
    {
        using JsonDocument parameters = JsonDocument.Parse(values);
        JsonElement result = await session.Connection.SendRequestAsync(SetProjectInfoMethod, parameters.RootElement.Clone(), TestContext.Current.CancellationToken);
        return new ProjectInfoScope(session, result.Clone());
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync() =>
        _ = await _session.Connection.SendRequestAsync(SetProjectInfoMethod, _previous, TestContext.Current.CancellationToken);
}
