// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Query;

namespace BIMproxy.Core.Privacy;

/// <summary>How a filter compares a text with a value written by the AI.</summary>
public enum TextComparison
{
    /// <summary>Whole-value equality, inequality or presence: confirms a guess, reveals nothing new.</summary>
    Equality = 0,

    /// <summary>Part of the text (contains, begins with, ends with, and their negations).</summary>
    Substring = 1,

    /// <summary>Text order (less, greater, or equal variants).</summary>
    Ordering = 2,
}

/// <summary>
/// The one rule against text oracles (ADR 0016): a filter, a search or a rename that compares part of a hidden text,
/// or its order, would let the AI recover the hidden value one character at a time.
/// </summary>
public static class TextOracleGuard
{
    /// <summary>Classifies an operator name of any tool (query, schedule or view filter, any casing, with or without underscores).</summary>
    /// <param name="op">Operator name</param>
    /// <returns>The kind of comparison; <see cref="TextComparison.Equality"/> for unknown names</returns>
    public static TextComparison Classify(string? op)
    {
        string key = new((op ?? string.Empty).Where(c => c != '_' && c != ' ').Select(char.ToLowerInvariant).ToArray());
        return key switch
        {
            "contains" or "notcontains" or "startswith" or "beginswith" or "notbeginswith" or "endswith" or "notendswith" => TextComparison.Substring,
            "lt" or "le" or "gt" or "ge" or "less" or "lessthan" or "lessorequal" or "lessthanorequal"
                or "greater" or "greaterthan" or "greaterorequal" or "greaterthanorequal" => TextComparison.Ordering,
            _ => TextComparison.Equality,
        };
    }

    /// <summary>Classifies a typed query operator.</summary>
    /// <param name="op">Operator</param>
    /// <returns>The kind of comparison</returns>
    public static TextComparison Classify(QueryOperator op) => op switch
    {
        QueryOperator.Contains or QueryOperator.StartsWith => TextComparison.Substring,
        QueryOperator.Lt or QueryOperator.Le or QueryOperator.Gt or QueryOperator.Ge => TextComparison.Ordering,
        _ => TextComparison.Equality,
    };

    /// <summary>
    /// The rule: equality always passes; part or order comparisons are refused at Strict (free text is masked) and at
    /// Protected when the compared values are aliased (they carry a known sensitive value). Open allows everything.
    /// </summary>
    /// <param name="comparison">Kind of comparison on a text</param>
    /// <param name="level">Privacy level</param>
    /// <param name="valuesAliased">Whether the compared values are aliased (harvested parameter, or a known value inside)</param>
    /// <returns>True when the comparison must be refused</returns>
    public static bool Refuses(TextComparison comparison, PrivacyLevel level, bool valuesAliased) =>
        comparison != TextComparison.Equality
        && (level == PrivacyLevel.Strict || (level == PrivacyLevel.Protected && valuesAliased));

    /// <summary>Throws the refusal when <see cref="Refuses"/> is true.</summary>
    /// <param name="comparison">Kind of comparison on a text</param>
    /// <param name="level">Privacy level</param>
    /// <param name="valuesAliased">Whether the compared values are aliased</param>
    public static void Ensure(TextComparison comparison, PrivacyLevel level, bool valuesAliased)
    {
        if (Refuses(comparison, level, valuesAliased))
        {
            throw Refusal();
        }
    }

    /// <summary>Builds the refusal error; it never names the hidden value.</summary>
    /// <returns>The exception</returns>
    public static BimproxyException Refusal() => new(
        ErrorCodes.InvalidArguments,
        "Comparing part of a hidden text, or its order, is refused at this privacy level.",
        "Compare the whole value (equals), filter on other criteria, or ask the user to lower the privacy level in the BIMproxy settings.");

    /// <summary>Returns whether a data class is replaced by an alias at Protected.</summary>
    /// <param name="dataClass">Data class</param>
    /// <returns>True for project identity, person, location and file path</returns>
    public static bool IsAliasedClass(DataClass dataClass) =>
        dataClass is DataClass.ProjectIdentity or DataClass.Person or DataClass.Location or DataClass.FilePath;

    /// <summary>Returns whether the filter hides anything: a level other than Open and at least one known value.</summary>
    /// <param name="egress">Egress filter of the call</param>
    /// <returns>True when known values exist</returns>
    public static bool HasKnownValues(EgressFilter egress)
    {
        if (egress is null)
        {
            throw new ArgumentNullException(nameof(egress));
        }

        return egress.Level != PrivacyLevel.Open && egress.AliasTable.Count > 0;
    }

    /// <summary>Returns whether a text contains a known sensitive value of the filter's project (always false at Open).</summary>
    /// <param name="egress">Egress filter of the call</param>
    /// <param name="text">Text read from the model</param>
    /// <returns>True when a known value appears in the text</returns>
    public static bool ContainsKnownValue(EgressFilter egress, string? text)
    {
        if (egress is null)
        {
            throw new ArgumentNullException(nameof(egress));
        }

        if (egress.Level == PrivacyLevel.Open || string.IsNullOrWhiteSpace(text) || egress.AliasTable.Count == 0)
        {
            return false;
        }

        return SensitiveTermReplacer.MatcherFor(egress.AliasTable).FindMatches(text!).Count > 0;
    }

    /// <summary>
    /// Returns a text as the AI sees it at Protected: every known value replaced by its alias (the text itself at Open).
    /// Comparing these forms instead of the real texts reveals nothing the AI cannot already read.
    /// </summary>
    /// <param name="egress">Egress filter of the call</param>
    /// <param name="text">Real text</param>
    /// <returns>The visible form</returns>
    public static string VisibleText(EgressFilter egress, string text)
    {
        if (egress is null)
        {
            throw new ArgumentNullException(nameof(egress));
        }

        if (egress.Level == PrivacyLevel.Open || string.IsNullOrEmpty(text) || egress.AliasTable.Count == 0)
        {
            return text ?? string.Empty;
        }

        return SensitiveTermReplacer.Replace(text, egress.AliasTable);
    }

    /// <summary>
    /// Name filter of a read tool (<c>nameContains</c>): true when the name as the AI sees it contains the filter as the
    /// AI wrote it, ignoring case. A piece of a hidden value matches nothing.
    /// </summary>
    /// <param name="egress">Egress filter of the call</param>
    /// <param name="name">Real name</param>
    /// <param name="filter">Filter text (aliases allowed), or null or empty for no filter</param>
    /// <returns>True when the name passes the filter</returns>
    public static bool VisibleContains(EgressFilter egress, string? name, string? filter)
    {
        if (string.IsNullOrEmpty(filter))
        {
            return true;
        }

        return name is not null
            && CultureInfo.InvariantCulture.CompareInfo.IndexOf(VisibleText(egress, name), VisibleText(egress, filter!), CompareOptions.OrdinalIgnoreCase) >= 0;
    }

    /// <summary>Prefix filter of a read tool, on the visible forms (see <see cref="VisibleContains"/>).</summary>
    /// <param name="egress">Egress filter of the call</param>
    /// <param name="text">Real text</param>
    /// <param name="prefix">Prefix (aliases allowed), or null or empty for no filter</param>
    /// <returns>True when the text passes the filter</returns>
    public static bool VisibleStartsWith(EgressFilter egress, string? text, string? prefix)
    {
        if (string.IsNullOrEmpty(prefix))
        {
            return true;
        }

        return text is not null
            && VisibleText(egress, text).StartsWith(VisibleText(egress, prefix!), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Replaces <paramref name="find"/> in a name the way the AI sees the name: known values are whole aliases, so a find
    /// that covers part of one is refused and the real text behind an alias is never cut. At Strict a masked name
    /// (free text) cannot be edited by find at all.
    /// </summary>
    /// <param name="egress">Egress filter of the call</param>
    /// <param name="name">Current real name</param>
    /// <param name="find">Real text to find (aliases already restored)</param>
    /// <param name="replace">Real replacement text</param>
    /// <param name="nameClass">Data class of the name</param>
    /// <returns>The new real name</returns>
    public static string ReplaceInName(EgressFilter egress, string name, string find, string replace, DataClass nameClass)
    {
        if (egress is null)
        {
            throw new ArgumentNullException(nameof(egress));
        }

        if (name is null)
        {
            throw new ArgumentNullException(nameof(name));
        }

        if (string.IsNullOrEmpty(find))
        {
            throw new ArgumentException("'find' cannot be empty.", nameof(find));
        }

        replace ??= string.Empty;
        if (egress.Level == PrivacyLevel.Open)
        {
            return ReplaceOrdinal(name, find, replace);
        }

        if (egress.Level == PrivacyLevel.Strict && nameClass == DataClass.FreeText)
        {
            throw Refusal();
        }

        // Registers what the AI would see (detected personal data, alias-shaped tokens) before matching.
        _ = egress.FilterTechnicalText(name);
        MultiTermMatcher matcher = SensitiveTermReplacer.MatcherFor(egress.AliasTable);
        List<MultiTermMatcher.Match> known = matcher.FindMatches(name);
        if (known.Count == 0)
        {
            return ReplaceOrdinal(name, find, replace);
        }

        // Segments of the visible name: plain text, or a known value shown as its alias.
        var segments = new List<(int VisibleStart, string Visible, string Real, bool IsKnown)>();
        var visible = new StringBuilder(name.Length);
        int cursor = 0;
        foreach (MultiTermMatcher.Match match in known)
        {
            if (match.Start > cursor)
            {
                string plain = name.Substring(cursor, match.Start - cursor);
                segments.Add((visible.Length, plain, plain, false));
                _ = visible.Append(plain);
            }

            string real = name.Substring(match.Start, match.End - match.Start);
            string alias = SensitiveTermReplacer.Replace(real, egress.AliasTable);
            segments.Add((visible.Length, alias, real, true));
            _ = visible.Append(alias);
            cursor = match.End;
        }

        if (cursor < name.Length)
        {
            string plain = name.Substring(cursor);
            segments.Add((visible.Length, plain, plain, false));
            _ = visible.Append(plain);
        }

        string visibleName = visible.ToString();
        string visibleFind = SensitiveTermReplacer.Replace(find, egress.AliasTable);
        var output = new StringBuilder(name.Length);
        int position = 0;
        int index;
        while ((index = visibleName.IndexOf(visibleFind, position, StringComparison.Ordinal)) >= 0)
        {
            int end = index + visibleFind.Length;
            foreach ((int start, string text, _, bool isKnown) in segments)
            {
                // A find must take an alias whole or leave it alone.
                if (isKnown && start < end && start + text.Length > index && (index > start || end < start + text.Length))
                {
                    throw new BimproxyException(
                        ErrorCodes.InvalidArguments,
                        "'find' covers only part of an alias in a name.",
                        "Write the whole alias in 'find', or use 'items' with the full new names.");
                }
            }

            AppendReal(output, segments, position, index);
            _ = output.Append(replace);
            position = end;
        }

        AppendReal(output, segments, position, visibleName.Length);
        return output.ToString();
    }

    /// <summary>Replaces every ordinal occurrence of a text.</summary>
    /// <param name="text">Text</param>
    /// <param name="find">Text to find, not empty</param>
    /// <param name="replace">Replacement</param>
    /// <returns>The replaced text</returns>
    public static string ReplaceOrdinal(string text, string find, string replace)
    {
        if (text is null)
        {
            throw new ArgumentNullException(nameof(text));
        }

        if (string.IsNullOrEmpty(find))
        {
            throw new ArgumentException("'find' cannot be empty.", nameof(find));
        }

        var builder = new StringBuilder(text.Length);
        int position = 0;
        int index;
        while ((index = text.IndexOf(find, position, StringComparison.Ordinal)) >= 0)
        {
            _ = builder.Append(text, position, index - position).Append(replace);
            position = index + find.Length;
        }

        return builder.Append(text, position, text.Length - position).ToString();
    }

    // Copies the real text behind the visible range [from, to); the range never cuts an alias.
    private static void AppendReal(StringBuilder output, List<(int VisibleStart, string Visible, string Real, bool IsKnown)> segments, int from, int to)
    {
        foreach ((int start, string text, string real, bool isKnown) in segments)
        {
            int segmentEnd = start + text.Length;
            if (segmentEnd <= from || start >= to)
            {
                continue;
            }

            if (isKnown)
            {
                _ = output.Append(real);
                continue;
            }

            int a = Math.Max(from, start) - start;
            int b = Math.Min(to, segmentEnd) - start;
            _ = output.Append(real, a, b - a);
        }
    }
}
