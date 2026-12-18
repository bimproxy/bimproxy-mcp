// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using BIMproxy.Core.Expert;
using BIMproxy.Core.Privacy;
using BIMproxy.Core.Settings;
using BIMproxy.Server.Expert.Api;
using BIMproxy.Server.Revit;

namespace BIMproxy.Server.Expert;

/// <summary>Wires the expert mode services of the server to the real settings file and the real Revit process.</summary>
internal static class ExpertServerComposition
{
    /// <summary>Reads the expert settings the user chose.</summary>
    public static ExpertSettings ReadSettings() =>
        BimproxySettings.Load(BimproxySettings.DefaultPath, out _).EffectiveExpert;

    /// <summary>Creates the script service.</summary>
    public static ExpertScriptService Create(RevitGateway gateway, EgressFilter egress, RevitRuntimeLocator locator)
    {
        return new ExpertScriptService(
            ReadSettings,
            gateway.GetTargetSessionAsync,
            (session, year) => locator.Locate(session.ProcessId, year, out _) is { } references ? new ScriptCompiler(references) : null,
            egress,
            new ScriptModuleStore(BimproxySettings.DefaultPath));
    }

    /// <summary>Creates the Revit API look-up (one index per Revit year, kept for the session).</summary>
    public static RevitApiLookup CreateApiLookup(RevitGateway gateway, RevitRuntimeLocator locator) =>
        new(gateway.GetTargetSessionAsync, (session, year) => locator.Locate(session.ProcessId, year, out _));
}
