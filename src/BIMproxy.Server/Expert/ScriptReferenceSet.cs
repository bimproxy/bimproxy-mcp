// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Microsoft.CodeAnalysis;

namespace BIMproxy.Server.Expert;

/// <summary>The assemblies a script is compiled against: the Revit API of the user's installation and the framework Revit runs on.</summary>
internal sealed class ScriptReferenceSet
{
    /// <summary>Assemblies that are never given to a script (dynamic binding would hide what it calls from the static checks).</summary>
    private static readonly string[] Excluded = ["Microsoft.CSharp"];

    private ScriptReferenceSet(IReadOnlyList<MetadataReference> references, IReadOnlyList<string> files)
    {
        References = references;
        Files = files;
    }

    /// <summary>Gets the metadata references.</summary>
    public IReadOnlyList<MetadataReference> References { get; }

    /// <summary>Gets the files the references come from (for diagnostics and tests).</summary>
    public IReadOnlyList<string> Files { get; }

    /// <summary>Creates a set from assembly files; files that are not managed assemblies are skipped and names are unique.</summary>
    /// <param name="files">Paths of assemblies.</param>
    /// <returns>The set.</returns>
    public static ScriptReferenceSet FromFiles(IEnumerable<string> files)
    {
        if (files is null)
        {
            throw new ArgumentNullException(nameof(files));
        }

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var references = new List<MetadataReference>();
        var kept = new List<string>();
        foreach (string file in files)
        {
            string? name = TryReadAssemblyName(file);
            if (name is null || Excluded.Contains(name, StringComparer.OrdinalIgnoreCase) || !names.Add(name))
            {
                continue;
            }

            references.Add(MetadataReference.CreateFromFile(file));
            kept.Add(file);
        }

        return new ScriptReferenceSet(references, kept);
    }

    /// <summary>Returns the simple name of a managed assembly file, or null when the file is not a managed assembly.</summary>
    /// <param name="file">Path of the file.</param>
    /// <returns>The name, or null.</returns>
    internal static string? TryReadAssemblyName(string file)
    {
        try
        {
            using FileStream stream = File.OpenRead(file);
            using var pe = new PEReader(stream);
            if (!pe.HasMetadata)
            {
                return null;
            }

            MetadataReader metadata = pe.GetMetadataReader();
            return metadata.IsAssembly ? metadata.GetString(metadata.GetAssemblyDefinition().Name) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BadImageFormatException or InvalidOperationException)
        {
            return null;
        }
    }
}

/// <summary>Finds the assemblies of the running Revit: its API, and the framework it really runs on (read from its loaded modules).</summary>
internal sealed class RevitRuntimeLocator
{
    private readonly ConcurrentDictionary<int, ScriptReferenceSet> _cache = new();

    /// <summary>Gets the references of the Revit process, or null with a reason when its installation cannot be found.</summary>
    /// <param name="processId">Process id of Revit.</param>
    /// <param name="revitYear">Revit year, for example 2027.</param>
    /// <param name="problem">Technical reason when null is returned.</param>
    /// <returns>The references.</returns>
    public ScriptReferenceSet? Locate(int processId, int revitYear, out string? problem)
    {
        problem = null;
        if (_cache.TryGetValue(processId, out ScriptReferenceSet? cached))
        {
            return cached;
        }

        List<string> modules;
        try
        {
            using Process process = Process.GetProcessById(processId);
            modules = process.Modules.Cast<ProcessModule>().Select(m => m.FileName).Where(f => !string.IsNullOrEmpty(f)).ToList();
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or ArgumentException or NotSupportedException)
        {
            problem = "The modules of the Revit process cannot be listed (" + ex.GetType().Name + ").";
            return null;
        }

        ScriptReferenceSet? set = FromModules(modules, revitYear, out problem);
        if (set is not null)
        {
            _cache[processId] = set;
        }

        return set;
    }

    /// <summary>Builds the references from the loaded modules of Revit (testable without a Revit process).</summary>
    /// <param name="modules">Full paths of the loaded modules.</param>
    /// <param name="revitYear">Revit year.</param>
    /// <param name="problem">Technical reason when null is returned.</param>
    /// <returns>The references, or null.</returns>
    internal static ScriptReferenceSet? FromModules(IReadOnlyList<string> modules, int revitYear, out string? problem)
    {
        problem = null;
        string? revitApi = Find(modules, "RevitAPI.dll");
        string? revitApiUi = Find(modules, "RevitAPIUI.dll");
        if (revitApi is null || revitApiUi is null)
        {
            problem = "RevitAPI.dll and RevitAPIUI.dll are not loaded in the Revit process.";
            return null;
        }

        var files = new List<string> { revitApi, revitApiUi };

        // Revit 2024 runs on .NET Framework 4.8 (mscorlib), 2025 and later on .NET 8 or newer (System.Private.CoreLib).
        string? coreLib = Find(modules, "System.Private.CoreLib.dll");
        if (coreLib is not null)
        {
            AddDirectory(files, Path.GetDirectoryName(coreLib)!);
            string? presentation = Find(modules, "PresentationFramework.dll");
            if (presentation is not null)
            {
                AddDirectory(files, Path.GetDirectoryName(presentation)!);
            }
        }
        else
        {
            string? mscorlib = Find(modules, "mscorlib.dll");
            if (mscorlib is null)
            {
                problem = "The framework of the Revit process (Revit " + revitYear + ") was not found among its modules.";
                return null;
            }

            AddDirectory(files, Path.GetDirectoryName(mscorlib)!);
            string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            files.AddRange(modules.Where(m => m.StartsWith(Path.Combine(windows, "Microsoft.NET"), StringComparison.OrdinalIgnoreCase)));
        }

        ScriptReferenceSet set = ScriptReferenceSet.FromFiles(files);
        if (set.Files.Count < 10)
        {
            problem = "Too few framework assemblies were found for Revit " + revitYear + ".";
            return null;
        }

        return set;
    }

    private static string? Find(IReadOnlyList<string> modules, string fileName) =>
        modules.FirstOrDefault(m => string.Equals(Path.GetFileName(m), fileName, StringComparison.OrdinalIgnoreCase));

    private static void AddDirectory(List<string> files, string directory)
    {
        if (Directory.Exists(directory))
        {
            files.AddRange(Directory.EnumerateFiles(directory, "*.dll", SearchOption.TopDirectoryOnly));
        }
    }
}
