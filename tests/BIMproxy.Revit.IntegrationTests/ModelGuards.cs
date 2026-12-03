// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Text.Json;
using System.Threading.Tasks;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Transport.Hosting;

namespace BIMproxy.Revit.IntegrationTests;

/// <summary>
/// Skip guards shared by the integration tests whose fixture is a model with walls (Levels, Offset or Building): the MEP
/// model has none, and a test written for walls must skip there instead of failing.
/// </summary>
internal static class ModelGuards
{
    private const string ListTestWallsMethod = IpcProtocol.DevMethodPrefix + "listTestWalls";

    /// <summary>Skips the running test when the active model has no wall (the MEP model).</summary>
    public static async Task SkipUnlessModelHasWallsAsync(ClientSession dev)
    {
        JsonElement walls = await dev.Connection.SendRequestAsync(ListTestWallsMethod, JsonDocument.Parse("{}").RootElement.Clone(), TestContext.Current.CancellationToken);
        Assert.SkipWhen(
            walls.GetProperty("walls").GetArrayLength() == 0,
            "Requires a model with walls (Levels, Offset or Building); the active model, e.g. the MEP model, has none.");
    }
}
