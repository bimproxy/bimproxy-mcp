// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Reflection;
#if REVIT2025_OR_GREATER
using System.IO;
using System.Runtime.Loader;
#endif

namespace BIMproxy.Revit.Expert.Compatibility;

/// <summary>
/// A script assembly loaded in Revit. On Revit 2025 and later it lives in a collectible load context that is unloaded when this object is
/// disposed; on Revit 2024 (.NET Framework 4.8) no assembly can be unloaded, so it stays in the process until Revit closes (ADR 0027).
/// </summary>
internal sealed class LoadedScript : IDisposable
{
#if REVIT2025_OR_GREATER
    private readonly ScriptLoadContext _context;

    private LoadedScript(ScriptLoadContext context, Assembly assembly)
    {
        _context = context;
        Assembly = assembly;
    }
#else
    private LoadedScript(Assembly assembly)
    {
        Assembly = assembly;
    }
#endif

    /// <summary>Gets the script assembly.</summary>
    public Assembly Assembly { get; }

    /// <summary>Gets a value indicating whether disposing this object unloads the assembly.</summary>
    public static bool IsUnloadable =>
#if REVIT2025_OR_GREATER
        true;
#else
        false;
#endif

    /// <summary>Loads a script assembly from its bytes.</summary>
    /// <param name="bytes">The compiled assembly.</param>
    /// <returns>The loaded script.</returns>
    public static LoadedScript Load(byte[] bytes)
    {
        if (bytes is null)
        {
            throw new ArgumentNullException(nameof(bytes));
        }

#if REVIT2025_OR_GREATER
        // AssemblyLoadContext(string, bool), LoadFromStream and Unload: .NET Core 3.0 and later (Revit 2025 runs on .NET 8).
        var context = new ScriptLoadContext();
        try
        {
            using var stream = new MemoryStream(bytes, writable: false);
            return new LoadedScript(context, context.LoadFromStream(stream));
        }
        catch
        {
            context.Unload();
            throw;
        }
#else
        // Assembly.Load(byte[]): .NET Framework 4.8. The assembly name is unique per script, so loading twice never clashes.
        return new LoadedScript(Assembly.Load(bytes));
#endif
    }

    /// <inheritdoc />
    public void Dispose()
    {
#if REVIT2025_OR_GREATER
        _context.Unload();
#endif
    }

#if REVIT2025_OR_GREATER
    private sealed class ScriptLoadContext : AssemblyLoadContext
    {
        public ScriptLoadContext()
            : base("BIMproxy script", isCollectible: true)
        {
        }

        // Nothing is resolved here: the Revit API and the framework come from Revit's own (default) context, and BIMproxy
        // assemblies, which live in another context, can never be reached by name from a script.
        protected override Assembly? Load(AssemblyName assemblyName) => null;
    }
#endif
}
