// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace BIMproxy.Core.Naming;

/// <summary>A name to analyse.</summary>
/// <param name="Id">Element id.</param>
/// <param name="Name">Current name.</param>
/// <param name="Scope">Uniqueness scope: a proposed name may not equal another name of the same scope (case-insensitive).</param>
public readonly record struct NameCandidate(long Id, string Name, string Scope);

/// <summary>A name that does not follow the dominant pattern of its group.</summary>
/// <param name="Id">Element id.</param>
/// <param name="Name">Current name.</param>
/// <param name="Reasons">Reason codes, see <see cref="NamingReasons"/>.</param>
/// <param name="Proposal">Proposed name, or null when none can be derived safely.</param>
public sealed record NameOutlier(long Id, string Name, IReadOnlyList<string> Reasons, string? Proposal);

/// <summary>Outcome of the analysis of one group of names.</summary>
/// <param name="Status">See <see cref="NamingStatuses"/>.</param>
/// <param name="Count">Number of names examined.</param>
/// <param name="ConformingCount">Number of names that follow the dominant pattern.</param>
/// <param name="Pattern">Readable dominant pattern, or null when none.</param>
/// <param name="Outliers">Names that do not follow it, sorted by id.</param>
public sealed record NamingAnalysis(string Status, int Count, int ConformingCount, string? Pattern, IReadOnlyList<NameOutlier> Outliers);

/// <summary>Status values of <see cref="NamingAnalysis"/>.</summary>
public static class NamingStatuses
{
    /// <summary>A dominant pattern was found.</summary>
    public const string Pattern = "pattern";

    /// <summary>No pattern is shared by at least half of the names.</summary>
    public const string NoDominantPattern = "no_dominant_pattern";

    /// <summary>Fewer than <see cref="NamingAnalyzer.MinNames"/> names: nothing to infer.</summary>
    public const string TooFewNames = "too_few_names";
}

/// <summary>Reason codes of <see cref="NameOutlier"/>.</summary>
public static class NamingReasons
{
    /// <summary>The name has another structure (different tokens). No proposal.</summary>
    public const string Structure = "structure";

    /// <summary>Leading, trailing or repeated white space.</summary>
    public const string Whitespace = "whitespace";

    /// <summary>Another separator than the dominant one.</summary>
    public const string Separator = "separator";

    /// <summary>Another letter case (UPPER, lower, Title, Sentence).</summary>
    public const string Case = "case";

    /// <summary>Another leading word than the dominant one.</summary>
    public const string Prefix = "prefix";

    /// <summary>A number padded differently (1 instead of 001, or the reverse).</summary>
    public const string Numbering = "numbering";

    /// <summary>The proposal would equal another name of the same scope: no proposal.</summary>
    public const string NameTaken = "name_taken";

    /// <summary>A type in use that the practice charter does not allow for its category (ADR 0034). No proposal.</summary>
    public const string OffCharter = "off_charter";
}

/// <summary>
/// Infers the dominant naming pattern of a group of names from tokens (words, numbers, separators), letter case and number padding,
/// and lists the names that deviate with a mechanical proposal. Pure, no Revit.
/// </summary>
public static class NamingAnalyzer
{
    /// <summary>Minimum number of names of a group for a pattern to be inferred.</summary>
    public const int MinNames = 4;

    /// <summary>Minimum number of names that must share the dominant shape.</summary>
    public const int MinDominant = 3;

    private const int MaxPrefixDistance = 2;

    private enum TokenKind
    {
        Phrase,
        Number,
        Separator,
    }

    /// <summary>Analyses one group of names.</summary>
    /// <param name="names">The names of the group.</param>
    /// <returns>The analysis; outliers sorted by id.</returns>
    public static NamingAnalysis Analyze(IReadOnlyList<NameCandidate> names)
    {
        if (names is null)
        {
            throw new ArgumentNullException(nameof(names));
        }

        if (names.Count < MinNames)
        {
            return new NamingAnalysis(NamingStatuses.TooFewNames, names.Count, 0, null, []);
        }

        List<Parsed> parsed = names.Select(Parse).ToList();
        IGrouping<string, Parsed> dominantGroup = parsed
            .GroupBy(p => p.ShapeKey, StringComparer.Ordinal)
            .OrderByDescending(g => g.Count())
            .ThenBy(g => g.Key, StringComparer.Ordinal)
            .First();
        int dominantCount = dominantGroup.Count();
        if (dominantCount < MinDominant || dominantCount * 2 < parsed.Count)
        {
            return new NamingAnalysis(NamingStatuses.NoDominantPattern, parsed.Count, 0, null, []);
        }

        var members = dominantGroup.ToList();
        Token[] shape = members[0].Tokens;
        Dictionary<int, int> padWidths = PadWidths(members, shape);
        string? literal = LeadingLiteral(members, shape);
        string pattern = Describe(shape, padWidths, literal);

        var outliers = new List<NameOutlier>();
        foreach (Parsed item in parsed)
        {
            NameOutlier? outlier = Evaluate(item, shape, padWidths, literal);
            if (outlier is not null)
            {
                outliers.Add(outlier);
            }
        }

        outliers = ResolveConflicts(outliers, names);
        outliers.Sort((a, b) => a.Id.CompareTo(b.Id));
        return new NamingAnalysis(NamingStatuses.Pattern, parsed.Count, parsed.Count - outliers.Count, pattern, outliers);
    }

    private static NameOutlier? Evaluate(Parsed item, Token[] shape, Dictionary<int, int> padWidths, string? literal)
    {
        var reasons = new List<string>();
        if (item.WhitespaceFixed)
        {
            reasons.Add(NamingReasons.Whitespace);
        }

        bool sameKinds = item.Tokens.Length == shape.Length && item.Tokens.Zip(shape, (a, b) => a.Kind == b.Kind).All(x => x);
        if (!sameKinds)
        {
            reasons.Add(NamingReasons.Structure);
            return new NameOutlier(item.Candidate.Id, item.Candidate.Name, reasons, null);
        }

        bool proposable = true;
        var rebuilt = new StringBuilder();
        bool separatorDiffers = false;
        bool caseDiffers = false;
        bool prefixDiffers = false;
        bool numberingDiffers = false;
        for (int i = 0; i < shape.Length; i++)
        {
            Token have = item.Tokens[i];
            Token want = shape[i];
            switch (want.Kind)
            {
                case TokenKind.Separator:
                    separatorDiffers |= !string.Equals(have.Text, want.Text, StringComparison.Ordinal);
                    _ = rebuilt.Append(want.Text);
                    break;
                case TokenKind.Number:
                    int width = padWidths.TryGetValue(i, out int w) ? w : 0;
                    numberingDiffers |= !NumberConforms(have.Text, width);
                    _ = rebuilt.Append(Repad(have.Text, width));
                    break;
                default:
                    string text = have.Text;
                    if (!string.Equals(have.Style, want.Style, StringComparison.Ordinal))
                    {
                        caseDiffers = true;
                        string? restyled = Restyle(text, want.Style);
                        if (restyled is null)
                        {
                            proposable = false;
                        }
                        else
                        {
                            text = restyled;
                        }
                    }

                    if (i == 0 && literal is not null && !string.Equals(text, literal, StringComparison.Ordinal))
                    {
                        prefixDiffers = true;
                        if (NameNormalizer.EditDistance(text.ToLowerInvariant(), literal.ToLowerInvariant()) <= MaxPrefixDistance)
                        {
                            text = literal;
                        }
                        else
                        {
                            proposable = false;
                        }
                    }

                    _ = rebuilt.Append(text);
                    break;
            }
        }

        if (separatorDiffers)
        {
            reasons.Add(NamingReasons.Separator);
        }

        if (caseDiffers)
        {
            reasons.Add(NamingReasons.Case);
        }

        if (prefixDiffers)
        {
            reasons.Add(NamingReasons.Prefix);
        }

        if (numberingDiffers)
        {
            reasons.Add(NamingReasons.Numbering);
        }

        if (reasons.Count == 0)
        {
            return null;
        }

        string proposal = rebuilt.ToString();
        return new NameOutlier(
            item.Candidate.Id,
            item.Candidate.Name,
            reasons,
            proposable && !string.Equals(proposal, item.Candidate.Name, StringComparison.Ordinal) ? proposal : null);
    }

    private static List<NameOutlier> ResolveConflicts(List<NameOutlier> outliers, IReadOnlyList<NameCandidate> names)
    {
        var scopeOf = names.ToDictionary(n => n.Id, n => n.Scope);
        var taken = new Dictionary<string, List<long>>(StringComparer.OrdinalIgnoreCase);
        foreach (NameCandidate candidate in names)
        {
            Add(taken, candidate.Scope, candidate.Name, candidate.Id);
        }

        var proposed = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (NameOutlier outlier in outliers.Where(o => o.Proposal is not null))
        {
            string key = Key(scopeOf[outlier.Id], outlier.Proposal!);
            proposed[key] = proposed.TryGetValue(key, out int count) ? count + 1 : 1;
        }

        var result = new List<NameOutlier>(outliers.Count);
        foreach (NameOutlier outlier in outliers)
        {
            if (outlier.Proposal is null)
            {
                result.Add(outlier);
                continue;
            }

            string scope = scopeOf[outlier.Id];
            bool otherHasName = taken.TryGetValue(Key(scope, outlier.Proposal), out List<long>? owners) && owners.Any(id => id != outlier.Id);
            bool twoProposals = proposed[Key(scope, outlier.Proposal)] > 1;
            result.Add(otherHasName || twoProposals
                ? outlier with { Proposal = null, Reasons = outlier.Reasons.Concat(new[] { NamingReasons.NameTaken }).ToList() }
                : outlier);
        }

        return result;
    }

    private static void Add(Dictionary<string, List<long>> taken, string scope, string name, long id)
    {
        string key = Key(scope, name);
        if (!taken.TryGetValue(key, out List<long>? list))
        {
            list = [];
            taken[key] = list;
        }

        list.Add(id);
    }

    private static string Key(string scope, string name) => scope + "\u0001" + name;

    private static Dictionary<int, int> PadWidths(List<Parsed> members, Token[] shape)
    {
        var widths = new Dictionary<int, int>();
        for (int i = 0; i < shape.Length; i++)
        {
            if (shape[i].Kind != TokenKind.Number)
            {
                continue;
            }

            List<string> digits = members.Select(m => m.Tokens[i].Text).ToList();
            List<int> padded = digits.Where(d => d.Length > 1 && d[0] == '0').Select(d => d.Length).ToList();
            if (padded.Count * 2 >= digits.Count && padded.Count > 0)
            {
                widths[i] = padded.GroupBy(x => x).OrderByDescending(g => g.Count()).ThenBy(g => g.Key).First().Key;
            }
        }

        return widths;
    }

    private static string? LeadingLiteral(List<Parsed> members, Token[] shape)
    {
        if (shape.Length == 0 || shape[0].Kind != TokenKind.Phrase)
        {
            return null;
        }

        IGrouping<string, Parsed> top = members.GroupBy(m => m.Tokens[0].Text, StringComparer.Ordinal).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal).First();
        return top.Count() * 5 >= members.Count * 4 ? top.Key : null;
    }

    private static string Describe(Token[] shape, Dictionary<int, int> padWidths, string? literal)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < shape.Length; i++)
        {
            Token token = shape[i];
            switch (token.Kind)
            {
                case TokenKind.Separator:
                    _ = sb.Append(token.Text);
                    break;
                case TokenKind.Number:
                    _ = sb.Append('{').Append(padWidths.TryGetValue(i, out int width) ? new string('0', width) : "0").Append('}');
                    break;
                default:
                    _ = sb.Append(i == 0 && literal is not null ? literal : "{" + StyleLabel(token.Style) + "}");
                    break;
            }
        }

        return sb.ToString();
    }

    private static string StyleLabel(string style) => style switch
    {
        "U" => "UPPER",
        "l" => "lower",
        "T" => "Title",
        "S" => "Sentence",
        "X" => "Text",
        _ => "Mixed",
    };

    private static bool NumberConforms(string digits, int width)
    {
        bool leadingZero = digits.Length > 1 && digits[0] == '0';
        return width == 0 ? !leadingZero : digits.Length >= width && (digits.Length == width || !leadingZero);
    }

    private static string Repad(string digits, int width)
    {
        if (NumberConforms(digits, width))
        {
            return digits;
        }

        string trimmed = digits.TrimStart('0');
        if (trimmed.Length == 0)
        {
            trimmed = "0";
        }

        return width == 0 ? trimmed : trimmed.PadLeft(width, '0');
    }

    private static string? Restyle(string text, string style)
    {
        string[] words = text.Split(' ');
        switch (style)
        {
            case "U":
                return text.ToUpperInvariant();
            case "l":
                return text.ToLowerInvariant();
            case "T":
                return string.Join(" ", words.Select(Capitalise));
            case "S":
                return string.Join(" ", words.Select((w, i) => i == 0 ? Capitalise(w) : w.ToLowerInvariant()));
            default:
                return null;
        }
    }

    private static string Capitalise(string word) =>
        word.Length == 0 ? word : word.Substring(0, 1).ToUpperInvariant() + word.Substring(1).ToLowerInvariant();

    private static Parsed Parse(NameCandidate candidate)
    {
        string cleaned = CollapseWhitespace(candidate.Name);
        List<Token> raw = [];
        int i = 0;
        while (i < cleaned.Length)
        {
            int start = i;
            if (char.IsLetter(cleaned[i]))
            {
                while (i < cleaned.Length && char.IsLetter(cleaned[i]))
                {
                    i++;
                }

                raw.Add(new Token(TokenKind.Phrase, cleaned.Substring(start, i - start), string.Empty));
            }
            else if (char.IsDigit(cleaned[i]))
            {
                while (i < cleaned.Length && char.IsDigit(cleaned[i]))
                {
                    i++;
                }

                raw.Add(new Token(TokenKind.Number, cleaned.Substring(start, i - start), string.Empty));
            }
            else
            {
                while (i < cleaned.Length && !char.IsLetterOrDigit(cleaned[i]))
                {
                    i++;
                }

                raw.Add(new Token(TokenKind.Separator, cleaned.Substring(start, i - start), string.Empty));
            }
        }

        var tokens = new List<Token>();
        for (int k = 0; k < raw.Count; k++)
        {
            if (raw[k].Kind != TokenKind.Phrase)
            {
                tokens.Add(raw[k]);
                continue;
            }

            string phrase = raw[k].Text;
            while (k + 2 < raw.Count && raw[k + 1].Kind == TokenKind.Separator && raw[k + 1].Text == " " && raw[k + 2].Kind == TokenKind.Phrase)
            {
                phrase += " " + raw[k + 2].Text;
                k += 2;
            }

            tokens.Add(new Token(TokenKind.Phrase, phrase, StyleOf(phrase)));
        }

        string key = string.Join(
            "|",
            tokens.Select(t => t.Kind switch
            {
                TokenKind.Phrase => "P:" + t.Style,
                TokenKind.Number => "N",
                _ => "S:" + t.Text,
            }));
        return new Parsed(candidate, tokens.ToArray(), key, !string.Equals(cleaned, candidate.Name, StringComparison.Ordinal));
    }

    private static string CollapseWhitespace(string name)
    {
        var sb = new StringBuilder(name.Length);
        bool previousSpace = false;
        foreach (char c in name.Trim())
        {
            if (char.IsWhiteSpace(c))
            {
                if (!previousSpace)
                {
                    _ = sb.Append(' ');
                }

                previousSpace = true;
            }
            else
            {
                _ = sb.Append(c);
                previousSpace = false;
            }
        }

        return sb.ToString();
    }

    private static string StyleOf(string phrase)
    {
        string[] words = phrase.Split(' ');
        string[] styles = words.Select(WordStyle).ToArray();
        if (styles.All(s => s == styles[0]))
        {
            return styles[0];
        }

        return styles[0] == "T" && styles.Skip(1).All(s => s == "l") ? "S" : "M";
    }

    private static string WordStyle(string word)
    {
        bool anyUpper = word.Any(char.IsUpper);
        bool anyLower = word.Any(char.IsLower);
        if (!anyUpper && !anyLower)
        {
            return "X";
        }

        if (!anyLower)
        {
            return "U";
        }

        if (!anyUpper)
        {
            return "l";
        }

        return char.IsUpper(word[0]) && word.Skip(1).All(c => !char.IsUpper(c)) ? "T" : "M";
    }

    private sealed record Token(TokenKind Kind, string Text, string Style);

    private sealed record Parsed(NameCandidate Candidate, Token[] Tokens, string ShapeKey, bool WhitespaceFixed);
}
