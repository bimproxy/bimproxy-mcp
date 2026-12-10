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
    /// <summary>Reads the expert settings the user chose.</summary>
    public static ExpertSettings ReadSettings() =>
        BimproxySettings.Load(BimproxySettings.DefaultPath, out _).EffectiveExpert;

    /// <summary>Creates the script service.</summary>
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
