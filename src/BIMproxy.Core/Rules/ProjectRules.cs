// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace BIMproxy.Core.Rules;

/// <summary>A naming rule of <c>bimproxy.rules.json</c> (ADR 0023).</summary>
/// <param name="Kind">What is named: <c>views</c>, <c>sheets</c>, <c>levels</c>, <c>rooms</c> or <c>types</c>.</param>
/// <param name="Target"><c>name</c> or <c>number</c> (sheets and rooms only).</param>
/// <param name="ViewType">Optional Revit view type the rule applies to (views only), for example <c>FloorPlan</c>.</param>
/// <param name="Category">Optional category the rule applies to (types and rooms), built-in id or name.</param>
/// <param name="Pattern">Regular expression the whole value must match.</param>
/// <param name="Example">Optional example of a valid value.</param>
public sealed record NamingRule(string Kind, string Target, string? ViewType, string? Category, string Pattern, string? Example)
{
    /// <summary>Gets the compiled pattern (culture invariant, 100 ms timeout).</summary>
    public Regex Regex { get; } = new(Pattern, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    /// <summary>Returns whether a value follows the rule.</summary>
    public bool Matches(string value)
    {
        try
        {
            return Regex.IsMatch(value ?? string.Empty);
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }
}

/// <summary>Parameters that must have a value on every element of a category.</summary>
/// <param name="Category">Category, built-in id or name.</param>
/// <param name="Parameters">Parameter ids or names.</param>
public sealed record RequiredParametersRule(string Category, IReadOnlyList<string> Parameters);

/// <summary>
/// A list of allowed names, by exact name or by pattern: the matching rule shared by <c>allowedTypes</c> and
/// <c>allowedViewTemplates</c> (version 2 of the rules file, ADR 0034).
/// </summary>
public sealed record AllowedNames
{
    /// <summary>Initializes a new instance.</summary>
    /// <param name="names">Names allowed (compared case-insensitively); may be empty when a pattern is given.</param>
    /// <param name="pattern">Regular expression the whole name must match; null when none.</param>
    public AllowedNames(IReadOnlyList<string> names, string? pattern)
    {
        Names = names ?? throw new ArgumentNullException(nameof(names));
        Pattern = pattern;
        Regex = pattern is null ? null : new Regex(@"\A(?:" + pattern + @")\z", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
    }

    /// <summary>Gets the names allowed.</summary>
    public IReadOnlyList<string> Names { get; }

    /// <summary>Gets the pattern as written in the file, or null.</summary>
    public string? Pattern { get; }

    private Regex? Regex { get; }

    /// <summary>Returns whether a name equals one of the names or matches the pattern (whole string). A timeout counts as not allowed.</summary>
    /// <param name="name">The name to test.</param>
    /// <returns>True when allowed.</returns>
    public bool Allows(string? name)
    {
        string value = name ?? string.Empty;
        if (Names.Any(n => string.Equals(n, value, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        try
        {
            return Regex?.IsMatch(value) == true;
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }
}

/// <summary>The types allowed for one category (version 2, <c>allowedTypes</c>).</summary>
/// <param name="Category">Category, built-in id or name.</param>
/// <param name="Allowed">The names and the pattern allowed.</param>
public sealed record AllowedTypesRule(string Category, AllowedNames Allowed);

/// <summary>Content of a valid <c>bimproxy.rules.json</c>.</summary>
/// <param name="Naming">Naming rules.</param>
/// <param name="RequiredParameters">Required parameters per category.</param>
/// <param name="Guidance">Free guidance written by the user, shown to the AI as user preferences (untrusted data).</param>
public sealed record ProjectRules(IReadOnlyList<NamingRule> Naming, IReadOnlyList<RequiredParametersRule> RequiredParameters, string? Guidance)
{
    /// <summary>Gets the types allowed per category (version 2); empty when the file has none, which restricts nothing.</summary>
    public IReadOnlyList<AllowedTypesRule> AllowedTypes { get; init; } = [];

    /// <summary>Gets the view templates allowed (version 2); null when the file has none.</summary>
    public AllowedNames? AllowedViewTemplates { get; init; }
}

/// <summary>Result of reading a rules file: the rules when valid, otherwise the errors.</summary>
/// <param name="Rules">The rules, or null when the file is invalid.</param>
/// <param name="Errors">Validation errors (technical, with the JSON path).</param>
public sealed record ProjectRulesParseResult(ProjectRules? Rules, IReadOnlyList<string> Errors)
{
    /// <summary>Gets whether the file is valid.</summary>
    public bool IsValid => Rules is not null;
}

/// <summary>Reads and validates <c>bimproxy.rules.json</c> (schema versions 1 and 2, <c>schemas/bimproxy.rules.schema.json</c>).</summary>
public static class ProjectRulesParser
{
    /// <summary>File name looked up next to the model.</summary>
    public const string FileName = "bimproxy.rules.json";

    /// <summary>Maximum size of a rules file.</summary>
    public const int MaxBytes = 256 * 1024;

    private const int MaxRules = 100;
    private const int MaxGuidance = 4000;
    private const int MaxAllowedTypeEntries = 50;
    private const int MaxAllowedNames = 200;
    private const int MaxNameLength = 256;
    private static readonly string[] Kinds = ["views", "sheets", "levels", "rooms", "types"];
    private static readonly string[] TopLevel = ["$schema", "version", "naming", "requiredParameters", "guidance", "allowedTypes", "allowedViewTemplates"];

    /// <summary>Parses and validates the text of a rules file.</summary>
    public static ProjectRulesParseResult Parse(string json)
    {
        var errors = new List<string>();
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json ?? string.Empty, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true, MaxDepth = 16 });
        }
        catch (JsonException ex)
        {
            return Fail("Invalid JSON: " + ex.Message);
        }

        using (document)
        {
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return Fail("$: the file must contain a JSON object.");
            }

            foreach (JsonProperty property in root.EnumerateObject())
            {
                if (!TopLevel.Contains(property.Name, StringComparer.Ordinal))
                {
                    errors.Add("$." + property.Name + ": unknown property.");
                }
            }

            int fileVersion = 0;
            if (!root.TryGetProperty("version", out JsonElement version) || version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out fileVersion) || fileVersion is not (1 or 2))
            {
                errors.Add("$.version: must be 1 or 2.");
            }

            if (fileVersion == 1)
            {
                foreach (string name in new[] { "allowedTypes", "allowedViewTemplates" })
                {
                    if (root.TryGetProperty(name, out _))
                    {
                        errors.Add("$." + name + ": needs \"version\": 2.");
                    }
                }
            }

            List<NamingRule> naming = ReadNaming(root, errors);
            List<RequiredParametersRule> required = ReadRequired(root, errors);
            string? guidance = null;
            if (root.TryGetProperty("guidance", out JsonElement g))
            {
                if (g.ValueKind != JsonValueKind.String || g.GetString()!.Length > MaxGuidance)
                {
                    errors.Add("$.guidance: must be a string of at most 4000 characters.");
                }
                else
                {
                    guidance = g.GetString();
                }
            }

            List<AllowedTypesRule> allowedTypes = ReadAllowedTypes(root, errors);
            AllowedNames? viewTemplates = ReadViewTemplates(root, errors);

            if (naming.Count + required.Count > MaxRules)
            {
                errors.Add("$: at most 100 rules.");
            }

            return errors.Count > 0
                ? new ProjectRulesParseResult(null, errors)
                : new ProjectRulesParseResult(new ProjectRules(naming, required, guidance) { AllowedTypes = allowedTypes, AllowedViewTemplates = viewTemplates }, errors);
        }

        static ProjectRulesParseResult Fail(string error) => new(null, [error]);
    }

    private static List<NamingRule> ReadNaming(JsonElement root, List<string> errors)
    {
        var rules = new List<NamingRule>();
        if (!root.TryGetProperty("naming", out JsonElement naming))
        {
            return rules;
        }

        if (naming.ValueKind != JsonValueKind.Array)
        {
            errors.Add("$.naming: must be an array.");
            return rules;
        }

        int i = 0;
        foreach (JsonElement item in naming.EnumerateArray())
        {
            string path = "$.naming[" + i.ToString(CultureInfo.InvariantCulture) + "]";
            i++;
            string? kind = Text(item, "kind");
            string target = Text(item, "target") ?? "name";
            string? pattern = Text(item, "pattern");
            if (item.ValueKind != JsonValueKind.Object || kind is null || !Kinds.Contains(kind, StringComparer.Ordinal))
            {
                errors.Add(path + ".kind: must be one of views, sheets, levels, rooms, types.");
                continue;
            }

            if (target is not ("name" or "number") || (target == "number" && kind is not ("sheets" or "rooms")))
            {
                errors.Add(path + ".target: 'name', or 'number' for sheets and rooms.");
                continue;
            }

            if (string.IsNullOrEmpty(pattern))
            {
                errors.Add(path + ".pattern: required regular expression.");
                continue;
            }

            try
            {
                rules.Add(new NamingRule(kind, target, Text(item, "viewType"), Text(item, "category"), pattern!, Text(item, "example")));
            }
            catch (ArgumentException ex)
            {
                errors.Add(path + ".pattern: invalid regular expression (" + ex.Message + ").");
            }
        }

        return rules;
    }

    private static List<RequiredParametersRule> ReadRequired(JsonElement root, List<string> errors)
    {
        var rules = new List<RequiredParametersRule>();
        if (!root.TryGetProperty("requiredParameters", out JsonElement required))
        {
            return rules;
        }

        if (required.ValueKind != JsonValueKind.Array)
        {
            errors.Add("$.requiredParameters: must be an array.");
            return rules;
        }

        int i = 0;
        foreach (JsonElement item in required.EnumerateArray())
        {
            string path = "$.requiredParameters[" + i.ToString(CultureInfo.InvariantCulture) + "]";
            i++;
            string? category = Text(item, "category");
            if (category is null || !item.TryGetProperty("parameters", out JsonElement parameters) || parameters.ValueKind != JsonValueKind.Array
                || parameters.GetArrayLength() == 0 || parameters.EnumerateArray().Any(p => p.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(p.GetString())))
            {
                errors.Add(path + ": needs 'category' and a non-empty 'parameters' array of strings.");
                continue;
            }

            rules.Add(new RequiredParametersRule(category, parameters.EnumerateArray().Select(p => p.GetString()!).ToList()));
        }

        return rules;
    }

    private static List<AllowedTypesRule> ReadAllowedTypes(JsonElement root, List<string> errors)
    {
        var rules = new List<AllowedTypesRule>();
        if (!root.TryGetProperty("allowedTypes", out JsonElement allowed))
        {
            return rules;
        }

        if (allowed.ValueKind != JsonValueKind.Array)
        {
            errors.Add("$.allowedTypes: must be an array.");
            return rules;
        }

        if (allowed.GetArrayLength() > MaxAllowedTypeEntries)
        {
            errors.Add("$.allowedTypes: at most 50 entries.");
            return rules;
        }

        int i = 0;
        foreach (JsonElement item in allowed.EnumerateArray())
        {
            string path = "$.allowedTypes[" + i.ToString(CultureInfo.InvariantCulture) + "]";
            i++;
            string? category = Text(item, "category");
            if (category is null || string.IsNullOrWhiteSpace(category))
            {
                errors.Add(path + ".category: required category, built-in id or name.");
                continue;
            }

            AllowedNames? names = ReadAllowedNames(item, path, ["category", "names", "pattern"], errors);
            if (names is not null)
            {
                rules.Add(new AllowedTypesRule(category, names));
            }
        }

        return rules;
    }

    private static AllowedNames? ReadViewTemplates(JsonElement root, List<string> errors) =>
        root.TryGetProperty("allowedViewTemplates", out JsonElement item)
            ? ReadAllowedNames(item, "$.allowedViewTemplates", ["names", "pattern"], errors)
            : null;

    private static AllowedNames? ReadAllowedNames(JsonElement item, string path, string[] properties, List<string> errors)
    {
        if (item.ValueKind != JsonValueKind.Object)
        {
            errors.Add(path + ": must be an object.");
            return null;
        }

        int before = errors.Count;
        foreach (JsonProperty property in item.EnumerateObject())
        {
            if (!properties.Contains(property.Name, StringComparer.Ordinal))
            {
                errors.Add(path + "." + property.Name + ": unknown property.");
            }
        }

        var names = new List<string>();
        if (item.TryGetProperty("names", out JsonElement list))
        {
            if (list.ValueKind != JsonValueKind.Array || list.GetArrayLength() > MaxAllowedNames
                || list.EnumerateArray().Any(n => n.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(n.GetString()) || n.GetString()!.Length > MaxNameLength))
            {
                errors.Add(path + ".names: must be an array of at most 200 non-empty strings of at most 256 characters.");
            }
            else
            {
                names.AddRange(list.EnumerateArray().Select(n => n.GetString()!));
            }
        }

        string? pattern = null;
        if (item.TryGetProperty("pattern", out JsonElement p))
        {
            if (p.ValueKind != JsonValueKind.String || string.IsNullOrEmpty(p.GetString()) || p.GetString()!.Length > MaxNameLength * 2)
            {
                errors.Add(path + ".pattern: must be a non-empty regular expression of at most 512 characters.");
            }
            else
            {
                pattern = p.GetString();
            }
        }

        if (errors.Count > before)
        {
            return null;
        }

        if (names.Count == 0 && pattern is null)
        {
            errors.Add(path + ": needs 'names' or 'pattern'.");
            return null;
        }

        try
        {
            return new AllowedNames(names, pattern);
        }
        catch (ArgumentException ex)
        {
            errors.Add(path + ".pattern: invalid regular expression (" + ex.Message + ").");
            return null;
        }
    }

    private static string? Text(JsonElement item, string name) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
