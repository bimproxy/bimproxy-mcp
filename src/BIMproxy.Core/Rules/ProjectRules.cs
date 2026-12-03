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

/// <summary>Content of a valid <c>bimproxy.rules.json</c>.</summary>
/// <param name="Naming">Naming rules.</param>
/// <param name="RequiredParameters">Required parameters per category.</param>
/// <param name="Guidance">Free guidance written by the user, shown to the AI as user preferences (untrusted data).</param>
public sealed record ProjectRules(IReadOnlyList<NamingRule> Naming, IReadOnlyList<RequiredParametersRule> RequiredParameters, string? Guidance);

/// <summary>Result of reading a rules file: the rules when valid, otherwise the errors.</summary>
/// <param name="Rules">The rules, or null when the file is invalid.</param>
/// <param name="Errors">Validation errors (technical, with the JSON path).</param>
public sealed record ProjectRulesParseResult(ProjectRules? Rules, IReadOnlyList<string> Errors)
{
    /// <summary>Gets whether the file is valid.</summary>
    public bool IsValid => Rules is not null;
}

/// <summary>Reads and validates <c>bimproxy.rules.json</c> (schema version 1, <c>schemas/bimproxy.rules.schema.json</c>).</summary>
public static class ProjectRulesParser
{
    /// <summary>File name looked up next to the model.</summary>
    public const string FileName = "bimproxy.rules.json";

    /// <summary>Maximum size of a rules file.</summary>
    public const int MaxBytes = 256 * 1024;

    private const int MaxRules = 100;
    private const int MaxGuidance = 4000;
    private static readonly string[] Kinds = ["views", "sheets", "levels", "rooms", "types"];
    private static readonly string[] TopLevel = ["$schema", "version", "naming", "requiredParameters", "guidance"];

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

            if (!root.TryGetProperty("version", out JsonElement version) || version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out int v) || v != 1)
            {
                errors.Add("$.version: must be 1.");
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

            if (naming.Count + required.Count > MaxRules)
            {
                errors.Add("$: at most 100 rules.");
            }

            return errors.Count > 0
                ? new ProjectRulesParseResult(null, errors)
                : new ProjectRulesParseResult(new ProjectRules(naming, required, guidance), errors);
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

    private static string? Text(JsonElement item, string name) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
