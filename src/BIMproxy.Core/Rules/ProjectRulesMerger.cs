// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;

namespace BIMproxy.Core.Rules;

/// <summary>Where the rules of a list come from (<c>get_project_rules</c> <c>source</c>).</summary>
public static class RuleSources
{
    /// <summary>The project file next to the model.</summary>
    public const string Project = "project";

    /// <summary>The firm file.</summary>
    public const string Firm = "firm";

    /// <summary>Both files.</summary>
    public const string Both = "both";
}

/// <summary>Finds the firm rules file (ADR 0034). The real implementation comes with the machine policy.</summary>
public interface IFirmRulesLocator
{
    /// <summary>Returns the path of the firm rules file.</summary>
    /// <returns>An absolute file path, or null when the firm has no rules file.</returns>
    string? FindFirmRulesFile();
}

/// <summary>The locator of this version: there is no firm file.</summary>
public sealed class NoFirmRulesLocator : IFirmRulesLocator
{
    /// <inheritdoc />
    public string? FindFirmRulesFile() => null;
}

/// <summary>Merged rules and where each list comes from.</summary>
/// <param name="Rules">The merged rules.</param>
/// <param name="NamingSource">Source of the naming rules; null when the list is empty.</param>
/// <param name="RequiredParametersSource">Source of the required parameters; null when the list is empty.</param>
/// <param name="AllowedTypesSource">Source of the allowed types; null when the list is empty.</param>
/// <param name="AllowedViewTemplatesSource">Source of the allowed view templates; null when there are none.</param>
public sealed record MergedProjectRules(
    ProjectRules Rules,
    string? NamingSource,
    string? RequiredParametersSource,
    string? AllowedTypesSource,
    string? AllowedViewTemplatesSource);

/// <summary>
/// Merges the firm rules and the project rules (ADR 0034). Pure. Naming and required parameters: concatenated, firm first.
/// Allowed types: for a category in both files the project entry replaces the firm entry. Allowed view templates: the project
/// object replaces the firm object. Guidance: both, firm first.
/// </summary>
public static class ProjectRulesMerger
{
    /// <summary>Merges two sets of rules; either may be null.</summary>
    /// <param name="firm">Firm rules, or null.</param>
    /// <param name="project">Project rules, or null.</param>
    /// <returns>The merged rules with their sources, or null when both are null.</returns>
    public static MergedProjectRules? Merge(ProjectRules? firm, ProjectRules? project)
    {
        if (firm is null && project is null)
        {
            return null;
        }

        IReadOnlyList<NamingRule> naming = (firm?.Naming ?? []).Concat(project?.Naming ?? []).ToList();
        IReadOnlyList<RequiredParametersRule> required = (firm?.RequiredParameters ?? []).Concat(project?.RequiredParameters ?? []).ToList();

        var projectCategories = new HashSet<string>(project?.AllowedTypes.Select(t => t.Category) ?? [], StringComparer.OrdinalIgnoreCase);
        List<AllowedTypesRule> firmKept = (firm?.AllowedTypes ?? []).Where(t => !projectCategories.Contains(t.Category)).ToList();
        IReadOnlyList<AllowedTypesRule> types = firmKept.Concat(project?.AllowedTypes ?? []).ToList();

        AllowedNames? templates = project?.AllowedViewTemplates ?? firm?.AllowedViewTemplates;
        string? guidance = string.Join("\n\n", new[] { firm?.Guidance, project?.Guidance }.Where(g => !string.IsNullOrWhiteSpace(g)));

        var merged = new ProjectRules(naming, required, guidance.Length == 0 ? null : guidance)
        {
            AllowedTypes = types,
            AllowedViewTemplates = templates,
        };

        return new MergedProjectRules(
            merged,
            Source(firm?.Naming.Count > 0, project?.Naming.Count > 0),
            Source(firm?.RequiredParameters.Count > 0, project?.RequiredParameters.Count > 0),
            Source(firmKept.Count > 0, project?.AllowedTypes.Count > 0),
            templates is null ? null : (project?.AllowedViewTemplates is not null ? RuleSources.Project : RuleSources.Firm));
    }

    private static string? Source(bool? fromFirm, bool? fromProject) => (fromFirm == true, fromProject == true) switch
    {
        (true, true) => RuleSources.Both,
        (true, false) => RuleSources.Firm,
        (false, true) => RuleSources.Project,
        _ => null,
    };
}
