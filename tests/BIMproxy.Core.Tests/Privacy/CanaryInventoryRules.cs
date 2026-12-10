// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Core.Privacy;

namespace BIMproxy.Core.Tests.Privacy;

// This file is compiled into BIMproxy.Core.Tests (unit tests) and into BIMproxy.Revit.IntegrationTests (the inventory run), so
// that the verdict rules have one implementation and no product assembly changes. It uses no test library and no Revit API.

/// <summary>What ADR 0016 says of the source a canary was planted in.</summary>
public enum CanaryKind
{
    /// <summary>Project identity (client, project name and number, building, organization): always aliased at Protected and Strict.</summary>
    ProjectIdentity,

    /// <summary>A person (author, drawn by, issued by, workset owner): aliased.</summary>
    Person,

    /// <summary>A postal address: aliased.</summary>
    Address,

    /// <summary>A file name or path: aliased.</summary>
    FilePath,

    /// <summary>A free text of the model (comment, description, mark, note): clear at Protected, masked at Strict.</summary>
    FreeText,

    /// <summary>The name of an element, view, sheet, level, material, parameter...: technical text, declared by the tool.</summary>
    Name,
}

/// <summary>The privacy levels the inventory runs.</summary>
public enum InventoryLevel
{
    /// <summary>Nothing is replaced: the control of the instrument.</summary>
    Open,

    /// <summary>The default level.</summary>
    Protected,

    /// <summary>Free text is masked.</summary>
    Strict,
}

/// <summary>One canary planted in the test model.</summary>
/// <param name="Token">The unique token written in the model.</param>
/// <param name="ElementId">Element that holds it.</param>
/// <param name="Source">Built-in parameter name, shared GUID, or "name".</param>
/// <param name="Kind">What ADR 0016 says of that source.</param>
public sealed record PlantedCanary(string Token, long ElementId, string Source, CanaryKind Kind);

/// <summary>A canary found in a raw response.</summary>
/// <param name="Level">Privacy level of the run.</param>
/// <param name="Tool">Tool called.</param>
/// <param name="Path">JSON path of the field, as found (indices kept).</param>
/// <param name="Canary">The token found.</param>
/// <param name="Kind">Kind of the source of that token.</param>
public sealed record CanaryFinding(InventoryLevel Level, string Tool, string Path, string Canary, CanaryKind Kind);

/// <summary>Outcome of the classification of one finding.</summary>
public enum FindingVerdict
{
    /// <summary>Open level: everything is expected.</summary>
    Expected,

    /// <summary>The field is declared in the model fields of the tool and the level allows its kind.</summary>
    Allowed,

    /// <summary>ADR 0016 forbids this at this level.</summary>
    Leak,

    /// <summary>The field is not declared as a model field of the tool.</summary>
    Unclassified,
}

/// <summary>A finding and its verdict.</summary>
/// <param name="Finding">The finding.</param>
/// <param name="Verdict">The verdict.</param>
/// <param name="DeclaredClass">Data class declared for the normalized path, or null.</param>
/// <param name="Reason">One-line reason of a leak or unclassified verdict.</param>
public sealed record ClassifiedFinding(CanaryFinding Finding, FindingVerdict Verdict, string? DeclaredClass, string Reason);

/// <summary>The pure rules of the leak inventory: finding canaries, classifying findings, the Open coverage floor, the reference table.</summary>
public static class CanaryInventoryRules
{
    /// <summary>Share of the planted canaries that must be seen at the Open level for the instrument to count.</summary>
    // A ratchet, not a target: many planted parameters are not exposed by any tool, so the share of planted text the read tools show at Open
    // is a measure of the probe. Last measured at 67.6 %; raise this floor whenever the measure goes up, never lower it.
    public const double MinimumOpenCoverage = 0.65;

    private const string TokenPrefix = "ZQ";
    private const string TokenSuffix = "QZ";
    private const int TokenDigits = 5;

    private static readonly Regex TokenPattern = new("ZQ[0-9A-Z]{5}QZ", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));
    // An id used as the key of a map (data.levels.5877.name) is declared with a star (data.levels.*.name).
    private static readonly Regex KeyPattern = new(@"(?<=\.)\d+(?=\.|$)", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));
    private static readonly Regex IndexPattern = new(@"\[\d+\]", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));

    private static readonly HashSet<string> AliasedClasses = new(StringComparer.Ordinal) { "ProjectIdentity", "Person", "Location", "FilePath" };

    /// <summary>Builds the canary token of a counter: <c>ZQ</c>, five base-36 digits, <c>QZ</c> (one word for the matcher, in no real text).</summary>
    /// <param name="counter">Counter, from 0.</param>
    /// <returns>The token.</returns>
    public static string Token(int counter)
    {
        const string digits = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ";
        var chars = new char[TokenDigits];
        int value = counter;
        for (int i = TokenDigits - 1; i >= 0; i--)
        {
            chars[i] = digits[value % 36];
            value /= 36;
        }

        return TokenPrefix + new string(chars) + TokenSuffix;
    }

    /// <summary>Finds every canary of the dictionary in a raw response, after JSON decoding (strings and property names).</summary>
    /// <param name="level">Level of the run.</param>
    /// <param name="tool">Tool called.</param>
    /// <param name="responseText">Raw text of the response.</param>
    /// <param name="kinds">The dictionary: token (upper case) to kind.</param>
    /// <returns>One finding per field and canary.</returns>
    public static IReadOnlyList<CanaryFinding> Find(InventoryLevel level, string tool, string responseText, IReadOnlyDictionary<string, CanaryKind> kinds)
    {
        var findings = new List<CanaryFinding>();
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(responseText);
        }
        catch (JsonException)
        {
            // Not JSON (a transport error): the raw text is scanned as one string, so nothing can hide there.
            Scan(level, tool, "$raw", responseText, kinds, findings);
            return findings;
        }

        using (document)
        {
            Walk(level, tool, document.RootElement, string.Empty, kinds, findings);
        }

        return findings;
    }

    /// <summary>Replaces the array indices of a JSON path by <c>[]</c>, the form used by the model fields of a tool.</summary>
    /// <param name="path">A concrete path such as <c>data.items[3].name</c>.</param>
    /// <returns>The declared form, <c>data.items[].name</c>.</returns>
    public static string NormalizePath(string path) => KeyPattern.Replace(IndexPattern.Replace(path, "[]"), "*");

    /// <summary>Decides one finding.</summary>
    /// <param name="finding">The finding.</param>
    /// <param name="declared">The model fields of the tool: normalized path to data class name.</param>
    /// <returns>The verdict.</returns>
    public static ClassifiedFinding Classify(CanaryFinding finding, IReadOnlyDictionary<string, string> declared)
    {
        ArgumentNullException.ThrowIfNull(finding);
        ArgumentNullException.ThrowIfNull(declared);

        string? declaredClass = DeclaredClassOf(finding.Path, declared);
        if (finding.Level == InventoryLevel.Open)
        {
            return new ClassifiedFinding(finding, FindingVerdict.Expected, declaredClass, string.Empty);
        }

        if (finding.Kind is CanaryKind.ProjectIdentity or CanaryKind.Person or CanaryKind.Address or CanaryKind.FilePath)
        {
            return new ClassifiedFinding(finding, FindingVerdict.Leak, declaredClass, "a " + finding.Kind + " value left in clear (it must be an alias)");
        }

        if (finding.Level == InventoryLevel.Strict && finding.Kind == CanaryKind.FreeText)
        {
            return new ClassifiedFinding(finding, FindingVerdict.Leak, declaredClass, "a free text left in clear at Strict (it must be masked)");
        }

        if (finding.Level == InventoryLevel.Strict && declaredClass == "FreeText")
        {
            return new ClassifiedFinding(finding, FindingVerdict.Leak, declaredClass, "a field declared FreeText left in clear at Strict");
        }

        return declaredClass is null
            ? new ClassifiedFinding(finding, FindingVerdict.Unclassified, null, "the field is not declared in the model fields of the tool")
            : new ClassifiedFinding(finding, FindingVerdict.Allowed, declaredClass, string.Empty);
    }

    /// <summary>The built-in category the planting reports for an element that has none.</summary>
    public const string NoBuiltInCategory = "none";

    /// <summary>
    /// Fields that carry the name of an element and whose class depends on that element (ADR 0016): FreeText for a
    /// room, area or space, Technical for anything else (<see cref="ElementNameClass"/>). Their declaration is FreeText, the upper bound.
    /// Key: <c>tool|normalized path</c>.
    /// </summary>
    public static IReadOnlySet<string> ElementNamePaths { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "get_element|data.elements[].name",
        "get_parameters|data.items[].displayValue",
    };

    /// <summary>
    /// Applies the class of the element to a finding in one of <see cref="ElementNamePaths"/>: a name of an element whose name is Technical
    /// (a level, type, view, sheet...) left in clear is allowed, as is an element without a built-in category; a room, area or space name, or an element not found, stays a leak.
    /// </summary>
    /// <param name="classified">The verdict of <see cref="Classify"/>.</param>
    /// <param name="builtInCategory">Built-in category of the element that holds the canary, <see cref="NoBuiltInCategory"/> when the element has
    /// none (a Technical name, as <see cref="ElementNameClass.For"/> decides), or null when the element is unknown.</param>
    /// <returns>The verdict, unchanged unless the rule applies.</returns>
    public static ClassifiedFinding ApplyElementNameClass(ClassifiedFinding classified, string? builtInCategory)
    {
        if (classified is null)
        {
            throw new ArgumentNullException(nameof(classified));
        }

        CanaryFinding finding = classified.Finding;
        bool nameLike = finding.Kind is CanaryKind.Name or CanaryKind.FreeText;
        if (classified.Verdict != FindingVerdict.Leak || !nameLike || string.IsNullOrEmpty(builtInCategory)
            || !ElementNamePaths.Contains(finding.Tool + "|" + NormalizePath(finding.Path))
            || ElementNameClass.For(builtInCategory == NoBuiltInCategory ? null : builtInCategory) != DataClass.Technical)
        {
            return classified;
        }

        return classified with { Verdict = FindingVerdict.Allowed, Reason = string.Empty };
    }

    /// <summary>The Open control: tokens planted and never found, and whether the instrument sees enough.</summary>
    /// <param name="planted">The dictionary.</param>
    /// <param name="foundAtOpen">Tokens found at the Open level, in any response.</param>
    /// <param name="seenShare">Share of the planted tokens that were found.</param>
    /// <returns>The planted canaries never seen.</returns>
    public static IReadOnlyList<PlantedCanary> NeverSeen(IReadOnlyCollection<PlantedCanary> planted, IEnumerable<string> foundAtOpen, out double seenShare)
    {
        ArgumentNullException.ThrowIfNull(planted);
        ArgumentNullException.ThrowIfNull(foundAtOpen);
        var found = new HashSet<string>(foundAtOpen.Select(t => t.ToUpperInvariant()), StringComparer.Ordinal);
        PlantedCanary[] missing = [.. planted.Where(p => !found.Contains(p.Token.ToUpperInvariant()))];
        seenShare = planted.Count == 0 ? 0 : (planted.Count - missing.Length) / (double)planted.Count;
        return missing;
    }

    /// <summary>Gets a value indicating whether the instrument saw enough at Open.</summary>
    /// <param name="seenShare">Share seen.</param>
    /// <returns>True when at least <see cref="MinimumOpenCoverage"/>.</returns>
    public static bool InstrumentSeesEnough(double seenShare) => seenShare >= MinimumOpenCoverage;

    /// <summary>Renders the reference table "what each tool can send, measured" from the findings of the three levels.</summary>
    /// <param name="findings">Every finding of the run.</param>
    /// <param name="declaredByTool">Model fields of each tool: normalized path to data class name.</param>
    /// <returns>The markdown lines of the table (header included), sorted.</returns>
    public static IReadOnlyList<string> RenderTable(IEnumerable<CanaryFinding> findings, IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> declaredByTool)
    {
        ArgumentNullException.ThrowIfNull(findings);
        ArgumentNullException.ThrowIfNull(declaredByTool);

        // Fields observed at Open (the field exists and holds text), and the fields where a canary was found at each level.
        var observed = new SortedSet<(string Tool, string Path)>();
        var clear = new HashSet<(InventoryLevel, string, string)>();
        foreach (CanaryFinding f in findings)
        {
            string path = NormalizePath(f.Path);
            if (f.Level == InventoryLevel.Open)
            {
                _ = observed.Add((f.Tool, path));
            }

            _ = clear.Add((f.Level, f.Tool, path));
        }

        var lines = new List<string>
        {
            "| Tool | Field | Class | Protected | Strict |",
            "|---|---|---|---|---|",
        };
        foreach ((string tool, string path) in observed)
        {
            string? cls = declaredByTool.TryGetValue(tool, out IReadOnlyDictionary<string, string>? fields) ? DeclaredClassOf(path, fields) : null;
            lines.Add(string.Create(CultureInfo.InvariantCulture, $"| `{tool}` | `{path}` | {cls ?? "undeclared"} | {Cell(InventoryLevel.Protected, tool, path, cls, clear)} | {Cell(InventoryLevel.Strict, tool, path, cls, clear)} |"));
        }

        return lines;
    }

    /// <summary>Compares the committed section with a measured one.</summary>
    /// <param name="committed">Lines of the committed section.</param>
    /// <param name="measured">Lines measured now.</param>
    /// <returns>Null when equal, else a message naming the first line that differs (added, removed or changed).</returns>
    public static string? CompareTables(IReadOnlyList<string> committed, IReadOnlyList<string> measured)
    {
        ArgumentNullException.ThrowIfNull(committed);
        ArgumentNullException.ThrowIfNull(measured);
        string[] a = [.. committed.Select(l => l.TrimEnd()).Where(l => l.Length > 0)];
        string[] b = [.. measured.Select(l => l.TrimEnd()).Where(l => l.Length > 0)];
        var inCommitted = new HashSet<string>(a, StringComparer.Ordinal);
        var inMeasured = new HashSet<string>(b, StringComparer.Ordinal);
        foreach (string line in b)
        {
            if (!inCommitted.Contains(line))
            {
                return "line measured but not committed: " + line;
            }
        }

        foreach (string line in a)
        {
            if (!inMeasured.Contains(line))
            {
                return "line committed but not measured: " + line;
            }
        }

        return null;
    }

    /// <summary>Extracts the lines between two marker comments of a markdown document.</summary>
    /// <param name="markdown">The document.</param>
    /// <param name="begin">Begin marker.</param>
    /// <param name="end">End marker.</param>
    /// <returns>The table lines between the markers (table rows only), or null when a marker is missing.</returns>
    public static IReadOnlyList<string>? ExtractSection(string markdown, string begin, string end)
    {
        ArgumentNullException.ThrowIfNull(markdown);
        int start = markdown.IndexOf(begin, StringComparison.Ordinal);
        int stop = markdown.IndexOf(end, StringComparison.Ordinal);
        if (start < 0 || stop < start)
        {
            return null;
        }

        string body = markdown[(start + begin.Length)..stop];
        return [.. body.Split('\n').Select(l => l.TrimEnd('\r', ' ')).Where(l => l.StartsWith('|'))];
    }

    /// <summary>Replaces what is between two marker comments (markers kept).</summary>
    /// <param name="markdown">The document.</param>
    /// <param name="begin">Begin marker.</param>
    /// <param name="end">End marker.</param>
    /// <param name="lines">The new table lines.</param>
    /// <returns>The new document.</returns>
    public static string ReplaceSection(string markdown, string begin, string end, IReadOnlyList<string> lines)
    {
        ArgumentNullException.ThrowIfNull(markdown);
        ArgumentNullException.ThrowIfNull(lines);
        int start = markdown.IndexOf(begin, StringComparison.Ordinal);
        int stop = markdown.IndexOf(end, StringComparison.Ordinal);
        if (start < 0 || stop < start)
        {
            throw new InvalidOperationException("The section markers are missing.");
        }

        var builder = new StringBuilder();
        _ = builder.Append(markdown, 0, start + begin.Length).Append('\n').Append('\n');
        foreach (string line in lines)
        {
            _ = builder.Append(line).Append('\n');
        }

        _ = builder.Append('\n').Append(markdown, stop, markdown.Length - stop);
        return builder.ToString();
    }

    private static string Cell(InventoryLevel level, string tool, string path, string? cls, HashSet<(InventoryLevel, string, string)> clear)
    {
        if (clear.Contains((level, tool, path)))
        {
            return "in clear";
        }

        if (cls is not null && AliasedClasses.Contains(cls))
        {
            return "alias";
        }

        if (level == InventoryLevel.Strict && cls == "FreeText")
        {
            return "masked";
        }

        return "alias (known values)";
    }

    private static string? DeclaredClassOf(string path, IReadOnlyDictionary<string, string> declared)
    {
        string normalized = NormalizePath(path);
        if (declared.TryGetValue(normalized, out string? exact))
        {
            return exact;
        }

        // A value inside a declared object or array (a text carried by a field the descriptor declares as a whole).
        foreach (KeyValuePair<string, string> field in declared)
        {
            if (normalized.StartsWith(field.Key + ".", StringComparison.Ordinal) || normalized.StartsWith(field.Key + "[]", StringComparison.Ordinal))
            {
                return field.Value;
            }
        }

        return null;
    }

    private static void Walk(InventoryLevel level, string tool, JsonElement element, string path, IReadOnlyDictionary<string, CanaryKind> kinds, List<CanaryFinding> findings)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (JsonProperty property in element.EnumerateObject())
                {
                    string child = path.Length == 0 ? property.Name : path + "." + property.Name;
                    if (TokenPattern.IsMatch(property.Name))
                    {
                        // A dictionary key that carries a model value: the path names the parent and the marker <key>.
                        Scan(level, tool, (path.Length == 0 ? string.Empty : path + ".") + "<key>", property.Name, kinds, findings);
                        child = (path.Length == 0 ? string.Empty : path + ".") + "<key>";
                    }

                    Walk(level, tool, property.Value, child, kinds, findings);
                }

                break;
            case JsonValueKind.Array:
                int index = 0;
                foreach (JsonElement item in element.EnumerateArray())
                {
                    Walk(level, tool, item, path + "[" + index.ToString(CultureInfo.InvariantCulture) + "]", kinds, findings);
                    index++;
                }

                break;
            case JsonValueKind.String:
                Scan(level, tool, path, element.GetString() ?? string.Empty, kinds, findings);
                break;
            default:
                break;
        }
    }

    private static void Scan(InventoryLevel level, string tool, string path, string value, IReadOnlyDictionary<string, CanaryKind> kinds, List<CanaryFinding> findings)
    {
        foreach (Match match in TokenPattern.Matches(value))
        {
            string token = match.Value.ToUpperInvariant();
            if (kinds.TryGetValue(token, out CanaryKind kind) && !findings.Any(f => f.Path == path && f.Canary == token))
            {
                findings.Add(new CanaryFinding(level, tool, path, token, kind));
            }
        }
    }
}
