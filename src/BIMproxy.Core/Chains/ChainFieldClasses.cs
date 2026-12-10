// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Text;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Tools;

namespace BIMproxy.Core.Chains;

/// <summary>Data classes of the fields of one tool response, from the <c>ModelFields</c> of its descriptor.</summary>
internal sealed class ChainFieldClasses
{
    private const string ArrayToken = "[]";
    private const string AnyPropertyToken = "*";

    private readonly List<(string[] Tokens, DataClass Class)> _patterns = [];

    /// <summary>Initializes the classes of one response.</summary>
    public ChainFieldClasses(IReadOnlyList<ModelField> modelFields)
    {
        foreach (ModelField field in modelFields)
        {
            _patterns.Add((Tokenize(field.Path), field.Class));
        }
    }

    /// <summary>A model field below a path: its path relative to that path (pattern syntax) and its class.</summary>
    public readonly record struct NestedField(string Suffix, DataClass Class);

    /// <summary>Splits a path into tokens.</summary>
    public static string[] Tokenize(string path)
    {
        var tokens = new List<string>();
        var current = new StringBuilder();
        for (int i = 0; i < path.Length; i++)
        {
            char c = path[i];
            if (c == '.')
            {
                Flush(current, tokens);
            }
            else if (c == '[' && i + 1 < path.Length && path[i + 1] == ']')
            {
                Flush(current, tokens);
                tokens.Add(ArrayToken);
                i++;
            }
            else
            {
                current.Append(c);
            }
        }

        Flush(current, tokens);
        return tokens.ToArray();
    }

    /// <summary>Writes tokens back as a path.</summary>
    public static string Join(IEnumerable<string> tokens)
    {
        var builder = new StringBuilder();
        foreach (string token in tokens)
        {
            if (!string.Equals(token, ArrayToken, StringComparison.Ordinal) && builder.Length > 0)
            {
                builder.Append('.');
            }

            builder.Append(token);
        }

        return builder.ToString();
    }

    /// <summary>Data class of the value at a concrete path, or null when the path is not model text.</summary>
    /// <param name="tokens">Concrete path tokens (property names and <c>[]</c>)</param>
    /// <returns>The class, or null</returns>
    public DataClass? ClassOf(IReadOnlyList<string> tokens)
    {
        DataClass? found = null;
        foreach ((string[] pattern, DataClass dataClass) in _patterns)
        {
            if (pattern.Length <= tokens.Count && PrefixMatches(pattern, tokens, pattern.Length))
            {
                found = MoreProtective(found, dataClass);
            }
        }

        return found;
    }

    /// <summary>Model fields at or below a concrete path, for a value copied whole into the output.</summary>
    public IReadOnlyList<NestedField> FieldsUnder(IReadOnlyList<string> tokens)
    {
        var fields = new List<NestedField>();
        foreach ((string[] pattern, DataClass dataClass) in _patterns)
        {
            if (pattern.Length <= tokens.Count)
            {
                if (PrefixMatches(pattern, tokens, pattern.Length))
                {
                    fields.Add(new NestedField(string.Empty, dataClass));
                }
            }
            else if (PrefixMatches(pattern, tokens, tokens.Count))
            {
                fields.Add(new NestedField(Join(Slice(pattern, tokens.Count)), dataClass));
            }
        }

        return fields;
    }

    private static IEnumerable<string> Slice(string[] tokens, int start)
    {
        for (int i = start; i < tokens.Length; i++)
        {
            yield return tokens[i];
        }
    }

    private static bool PrefixMatches(string[] pattern, IReadOnlyList<string> tokens, int count)
    {
        for (int i = 0; i < count; i++)
        {
            string expected = pattern[i];
            string actual = tokens[i];
            bool matches = string.Equals(expected, actual, StringComparison.Ordinal)
                || (string.Equals(expected, AnyPropertyToken, StringComparison.Ordinal)
                    && !string.Equals(actual, ArrayToken, StringComparison.Ordinal));
            if (!matches)
            {
                return false;
            }
        }

        return true;
    }

    private static DataClass MoreProtective(DataClass? current, DataClass candidate)
    {
        if (current is null)
        {
            return candidate;
        }

        return current == DataClass.FreeText || candidate == DataClass.FreeText ? DataClass.FreeText : current.Value;
    }

    private static void Flush(StringBuilder current, List<string> tokens)
    {
        if (current.Length > 0)
        {
            tokens.Add(current.ToString());
            current.Clear();
        }
    }
}
