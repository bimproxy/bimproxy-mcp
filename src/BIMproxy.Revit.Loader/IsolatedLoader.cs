// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Reflection;
#if !NETFRAMEWORK
using System;
using System.Runtime.Loader;
#endif

namespace BIMproxy.Revit.Loader;

/// <summary>
/// Loads the add-in assembly. On .NET (Revit 2025+), in a dedicated <c>AssemblyLoadContext</c> that resolves
/// BIMproxy's own dependencies from the add-in folder and leaves the Revit API to the default context.
/// On .NET Framework (Revit 2024) isolation is not available: the assembly is loaded normally.
/// </summary>
internal static class IsolatedLoader
{
    public static Assembly Load(string addinPath)
    {
#if NETFRAMEWORK
        return Assembly.LoadFrom(addinPath);
#else
        var context = new AddinLoadContext(addinPath);
        return context.LoadFromAssemblyPath(addinPath);
#endif
    }

#if !NETFRAMEWORK
    private sealed class AddinLoadContext : AssemblyLoadContext
    {
        private readonly AssemblyDependencyResolver _resolver;

        public AddinLoadContext(string addinPath)
            : base("BIMproxy", isCollectible: false)
        {
            _resolver = new AssemblyDependencyResolver(addinPath);
        }

        protected override Assembly? Load(AssemblyName assemblyName)
        {
            // Revit API assemblies are compile-time references only: they are not in the deps file,
            // so the resolver returns null and the default context (Revit's copy) is used.
            string? path = _resolver.ResolveAssemblyToPath(assemblyName);
            return path is null ? null : LoadFromAssemblyPath(path);
        }

        protected override IntPtr LoadUnmanagedDll(string unmanagedDllName)
        {
            string? path = _resolver.ResolveUnmanagedDllToPath(unmanagedDllName);
            return path is null ? IntPtr.Zero : LoadUnmanagedDllFromPath(path);
        }
    }
#endif
}
