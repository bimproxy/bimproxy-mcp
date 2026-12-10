// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using Autodesk.Revit.DB;
using BIMproxy.Core.Rules;

namespace BIMproxy.Revit.Rules;

/// <summary>
/// Finds and reads the optional <c>bimproxy.rules.json</c> next to the model file (ADR 0023) and, when a locator gives one, the
/// firm rules file (ADR 0034), cached by path and last write time. The two are merged, firm first. Local file read only; a model
/// never saved has no project file.
/// </summary>
public sealed class ProjectRulesProvider
{
    private readonly ConcurrentDictionary<string, (DateTime WrittenUtc, ProjectRulesParseResult Result)> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly IFirmRulesLocator _firm;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="firm">Locator of the firm rules file; none by default.</param>
    public ProjectRulesProvider(IFirmRulesLocator? firm = null) => _firm = firm ?? new NoFirmRulesLocator();

    /// <summary>Returns the merged rules state of a document: null when no rules file exists.</summary>
    /// <param name="document">The document.</param>
    /// <returns>The parse result, or null.</returns>
    public ProjectRulesParseResult? Get(Document document)
    {
        (ProjectRulesParseResult? result, _) = GetMerged(document);
        return result;
    }

    /// <summary>Returns the merged rules state of a document with the source of each list.</summary>
    /// <param name="document">The document.</param>
    /// <returns>The parse result (null when no rules file exists) and the merge details (null unless the rules are valid).</returns>
    public (ProjectRulesParseResult? Result, MergedProjectRules? Merged) GetMerged(Document document)
    {
        ProjectRulesParseResult? project = Read(PathFor(document), "");
        ProjectRulesParseResult? firm = Read(_firm.FindFirmRulesFile(), "Firm file: ");
        if (project is null && firm is null)
        {
            return (null, null);
        }

        if (project is { IsValid: false } || firm is { IsValid: false })
        {
            // An invalid file is reported and its rules are ignored; the other file is not applied alone.
            return (new ProjectRulesParseResult(null, new[] { firm, project }.Where(r => r is { IsValid: false }).SelectMany(r => r!.Errors).ToList()), null);
        }

        MergedProjectRules? merged = ProjectRulesMerger.Merge(firm?.Rules, project?.Rules);
        return (new ProjectRulesParseResult(merged!.Rules, []), merged);
    }

    private ProjectRulesParseResult? Read(string? path, string errorPrefix)
    {
        if (path is null || !File.Exists(path))
        {
            return null;
        }

        var info = new FileInfo(path);
        if (_cache.TryGetValue(path, out (DateTime WrittenUtc, ProjectRulesParseResult Result) cached) && cached.WrittenUtc == info.LastWriteTimeUtc)
        {
            return Prefixed(cached.Result, errorPrefix);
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
        return Prefixed(result, errorPrefix);
    }

    private static ProjectRulesParseResult Prefixed(ProjectRulesParseResult result, string prefix) =>
        prefix.Length == 0 || result.IsValid ? result : new ProjectRulesParseResult(null, result.Errors.Select(e => prefix + e).ToList());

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
