// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using BIMproxy.Server.Expert;

namespace BIMproxy.Server.Tests.Expert;

/// <summary>The assemblies test scripts are compiled against: the .NET of the test host and the Revit 2027 API reference assemblies.</summary>
internal static class ScriptTestReferences
{
    private static readonly Lazy<ScriptReferenceSet?> Cached = new(Build);

    /// <summary>Gets a value indicating whether the WPF assemblies of the .NET desktop runtime are among the references (known after <see cref="Get"/>).</summary>
    public static bool HasDesktop { get; private set; }

    /// <summary>Gets the references, or skips the test when the Revit API reference assemblies are not available (other Revit years).</summary>
    /// <returns>The references.</returns>
    public static ScriptReferenceSet Get()
    {
        ScriptReferenceSet? set = Cached.Value;
        Assert.SkipUnless(set is not null, "The Revit 2027 API reference assemblies are not available in this build configuration.");
        return set!;
    }

    private static ScriptReferenceSet? Build()
    {
        string? api = Metadata("RevitApiReferenceDirectory");
        string? ui = Metadata("RevitApiUiReferenceDirectory");
        if (api is null || ui is null)
        {
            return null;
        }

        string apiFile = Path.Combine(api, "RevitAPI.dll");
        string uiFile = Path.Combine(ui, "RevitAPIUI.dll");
        if (!File.Exists(apiFile) || !File.Exists(uiFile))
        {
            return null;
        }

        string framework = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        var files = new List<string> { apiFile, uiFile };
        string desktop = Path.GetFullPath(Path.Combine(framework, "..", "..", "Microsoft.WindowsDesktop.App", Path.GetFileName(framework)));
        HasDesktop = Directory.Exists(desktop);
        if (HasDesktop)
        {
            files.AddRange(Directory.EnumerateFiles(desktop, "*.dll"));
        }

        files.AddRange(Directory.EnumerateFiles(framework, "*.dll"));

        return ScriptReferenceSet.FromFiles(files);
    }

    private static string? Metadata(string key) =>
        typeof(ScriptTestReferences).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => string.Equals(a.Key, key, StringComparison.Ordinal))?.Value;
}
