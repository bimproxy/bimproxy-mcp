// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Security.AccessControl;
using System.Security.Principal;
using Autodesk.Revit.UI;

namespace BIMproxy.Revit.Loader;

/// <summary>
/// The class named in BIMproxy.addin. It loads BIMproxy.Revit.dll (Revit 2025+: in an isolated
/// AssemblyLoadContext) and forwards the Revit application events to it. It must stay tiny and dependency-free:
/// it runs in Revit's default context.
/// </summary>
public sealed class LoaderApplication : IExternalApplication
{
    private const string AddinAssemblyFile = "BIMproxy.Revit.dll";
    private const long MaxLogBytes = 1024 * 1024;
    private const string AddinApplicationType = "BIMproxy.Revit.BimproxyApplication";

    private IExternalApplication? _inner;

    /// <inheritdoc />
    public Result OnStartup(UIControlledApplication application)
    {
        try
        {
            string directory = Path.GetDirectoryName(typeof(LoaderApplication).Assembly.Location)
                ?? throw new InvalidOperationException("Cannot locate the BIMproxy add-in folder.");
            string addinPath = Path.Combine(directory, AddinAssemblyFile);
            Assembly assembly = IsolatedLoader.Load(addinPath);
            Type type = assembly.GetType(AddinApplicationType, throwOnError: true)!;
            _inner = (IExternalApplication)Activator.CreateInstance(type)!;
            return _inner.OnStartup(application);
        }
#pragma warning disable CA1031 // The loader must never crash Revit: any failure is logged and reported as a failed add-in.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            WriteFailure(ex);
            return Result.Failed;
        }
    }

    /// <inheritdoc />
    public Result OnShutdown(UIControlledApplication application) =>
        _inner?.OnShutdown(application) ?? Result.Succeeded;

    private static void RestrictToCurrentUser(FileInfo file)
    {
        // Exception text can contain paths and user names: the log is readable by the current user only.
        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
        var security = new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(identity.User!, FileSystemRights.FullControl, AccessControlType.Allow));
        file.SetAccessControl(security);
    }

    private static void WriteFailure(Exception exception)
    {
        try
        {
            // Same data folder as BimproxyPaths.DataRoot, which the dependency-free loader cannot reference.
            string? root = Environment.GetEnvironmentVariable("BIMPROXY_DATA_DIR");
            string folder = Path.Combine(
                string.IsNullOrWhiteSpace(root) ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BIMproxy") : root!.Trim(),
                "logs");
            Directory.CreateDirectory(folder);
            string logPath = Path.Combine(folder, "loader.log");
            if (File.Exists(logPath) && new FileInfo(logPath).Length > MaxLogBytes)
            {
                File.Delete(logPath + ".old");
                File.Move(logPath, logPath + ".old");
            }

            if (!File.Exists(logPath))
            {
                File.Create(logPath).Dispose();
                RestrictToCurrentUser(new FileInfo(logPath));
            }

            File.AppendAllText(
                logPath,
                string.Format(CultureInfo.InvariantCulture, "{0:O} BIMproxy failed to load: {1}{2}", DateTimeOffset.Now, exception, Environment.NewLine));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Nothing else can be done: Revit reports the failed add-in to the user.
        }
    }
}
