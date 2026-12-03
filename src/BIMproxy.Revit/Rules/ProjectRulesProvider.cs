// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Concurrent;
using System.IO;
using Autodesk.Revit.DB;
using BIMproxy.Core.Rules;

namespace BIMproxy.Revit.Rules;

/// <summary>
/// Finds and reads the optional <c>bimproxy.rules.json</c> next to the model file (ADR 0023), cached by path and last
/// write time. Local file read only; a model never saved has no rules.
/// </summary>
public sealed class ProjectRulesProvider
{
    private readonly ConcurrentDictionary<string, (DateTime WrittenUtc, ProjectRulesParseResult Result)> _cache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Returns the rules state of a document: null when no rules file exists.</summary>
    /// <param name="document">The document.</param>
    /// <returns>The parse result, or null.</returns>
    public ProjectRulesParseResult? Get(Document document)
    {
        string? path = PathFor(document);
        if (path is null || !File.Exists(path))
        {
            return null;
        }

        var info = new FileInfo(path);
        if (_cache.TryGetValue(path, out (DateTime WrittenUtc, ProjectRulesParseResult Result) cached) && cached.WrittenUtc == info.LastWriteTimeUtc)
        {
            return cached.Result;
        }

        ProjectRulesParseResult result;
        if (info.Length > ProjectRulesParser.MaxBytes)
        {
            result = new ProjectRulesParseResult(null, ["$: the file is larger than 256 KB."]);
        }
        else
        {
            try
            {
                result = ProjectRulesParser.Parse(File.ReadAllText(path));
            }
            catch (IOException ex)
            {
                result = new ProjectRulesParseResult(null, ["The file could not be read: " + ex.GetType().Name + "."]);
            }
            catch (UnauthorizedAccessException)
            {
                result = new ProjectRulesParseResult(null, ["The file could not be read: access denied."]);
            }
        }

        _cache[path] = (info.LastWriteTimeUtc, result);
        return result;
    }

    private static string? PathFor(Document document)
    {
        string? modelPath = document.IsFamilyDocument ? null : document.PathName;
        if (string.IsNullOrEmpty(modelPath) || !Path.IsPathRooted(modelPath))
        {
            return null;
        }

        string? folder = Path.GetDirectoryName(modelPath);
        return folder is null ? null : Path.Combine(folder, ProjectRulesParser.FileName);
    }
}
