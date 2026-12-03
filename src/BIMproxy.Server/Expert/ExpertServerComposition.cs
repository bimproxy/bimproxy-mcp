// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using BIMproxy.Core.Expert;
using BIMproxy.Core.Privacy;
using BIMproxy.Core.Settings;
using BIMproxy.Server.Revit;

namespace BIMproxy.Server.Expert;

/// <summary>Wires the expert mode services of the server to the real settings file and the real Revit process.</summary>
internal static class ExpertServerComposition
{
    /// <summary>
    /// Reads the expert settings the user chose. The file is read at every call, so a change in the BIMproxy panel counts at once; a missing or
    /// damaged file means everything off. The add-in checks the same settings again against its live copy.
    /// </summary>
    /// <returns>The expert settings.</returns>
    public static ExpertSettings ReadSettings() =>
        BimproxySettings.Load(BimproxySettings.DefaultPath, out _).EffectiveExpert;

    /// <summary>Creates the script service.</summary>
    /// <param name="gateway">Connection to Revit.</param>
    /// <param name="egress">Egress filter of the server.</param>
    /// <returns>The service.</returns>
    public static ExpertScriptService Create(RevitGateway gateway, EgressFilter egress)
    {
        var locator = new RevitRuntimeLocator();
        return new ExpertScriptService(
            ReadSettings,
            gateway.GetTargetSessionAsync,
            (session, year) => locator.Locate(session.ProcessId, year, out _) is { } references ? new ScriptCompiler(references) : null,
            egress);
    }
}
