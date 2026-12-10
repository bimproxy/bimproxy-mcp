// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Text;

namespace BIMproxy.Core.Privacy;

/// <summary>
/// Compiled multi-term matcher (Aho-Corasick automaton) over normalized text (see <see cref="TextNormalizer"/>):
/// finds the leftmost-longest, non-overlapping occurrences of thousands of sensitive terms in one pass, case- and
/// accent-insensitively, on word boundaries (never inside a longer word), and maps them back to the original text. Immutable and thread-safe once built.
/// </summary>
internal sealed class MultiTermMatcher
{
    /// <summary>
    /// Terms shorter than this (normalized) are ignored. One character: short values are kept because every match
    /// requires whole-word boundaries (a term never matches inside a longer word).
    /// </summary>
    public const int MinimumTermLength = 1;

    private const int NoTerm = -1;

    // Transitions: dense table for the root; for other nodes a compact edge list sorted by character
    // (edges of node n are _edgeChar/_edgeTarget[_edgeStart[n] .. _edgeStart[n + 1])).
    private readonly int[] _rootChildren;
    private readonly int[] _edgeStart;
    private readonly char[] _edgeChar;
    private readonly int[] _edgeTarget;

    // Complete transition table (deterministic automaton) for the shallowest nodes, over the alphabet of the terms:
    // next = _delta[_deltaRow[node] * _alphabetSize + _alphabet[c]]; column 0 is "a character no term contains".
    // Rows exist for the first nodes in breadth-first order, within MaxDeltaCells (8 MB); deeper nodes use the sparse
    // edges and failure links until they fall back to a node with a row.
    private const int MaxDeltaCells = 2 * 1024 * 1024;
    private readonly ushort[] _alphabet;
    private readonly int _alphabetSize;
    private readonly int[] _delta;
    private readonly int[] _deltaRow;
    private readonly int[] _fail;
    private readonly int[] _termAtNode;      // term ending exactly at this node, or NoTerm
    private readonly int[] _dictionaryLink;  // nearest node on the failure chain that ends a term, or 0
    private readonly int[] _termLength;      // normalized length of each term
    private readonly string[] _replacements;

    // ASCII characters (both cases) that start at least one term: while the automaton is at the root, a text character that is
    // not in this set cannot begin a match and is skipped without a table lookup.
    private readonly bool[] _startsTermAscii;

    private MultiTermMatcher(
        int[] rootChildren,
        int[] edgeStart,
        char[] edgeChar,
        int[] edgeTarget,
        ushort[] alphabet,
        int alphabetSize,
        int[] delta,
        int[] deltaRow,
        int[] fail,
        int[] termAtNode,
        int[] dictionaryLink,
        int[] termLength,
        string[] replacements,
        bool[] startsTermAscii)
    {
        _rootChildren = rootChildren;
        _edgeStart = edgeStart;
        _edgeChar = edgeChar;
        _edgeTarget = edgeTarget;
        _alphabet = alphabet;
        _alphabetSize = alphabetSize;
        _delta = delta;
        _deltaRow = deltaRow;
        _fail = fail;
        _termAtNode = termAtNode;
        _dictionaryLink = dictionaryLink;
        _termLength = termLength;
        _replacements = replacements;
        _startsTermAscii = startsTermAscii;
    }

    /// <summary>Gets an empty matcher.</summary>
    public static MultiTermMatcher Empty { get; } = Build([]);

    /// <summary>Gets the number of distinct terms compiled.</summary>
    public int TermCount => _termLength.Length;

    /// <summary>
    /// Builds the automaton. When two terms normalize to the same text, the first one wins.
    /// </summary>
    /// <param name="terms">Pairs (sensitive term, replacement).</param>
    /// <returns>The matcher.</returns>
    public static MultiTermMatcher Build(IEnumerable<KeyValuePair<string, string>> terms)
    {
        if (terms is null)
        {
            throw new ArgumentNullException(nameof(terms));
        }

        var children = new Dictionary<long, int>();
        var rootChildren = new int[char.MaxValue + 1];

        // First characters of the terms: the later passes walk this short list instead of the whole 64k table.
        var rootChars = new List<char>();
        var termAtNode = new List<int> { NoTerm };
        var termLength = new List<int>();
        var replacements = new List<string>();
        int nodeCount = 1;

        foreach (KeyValuePair<string, string> pair in terms)
        {
            if (string.IsNullOrEmpty(pair.Key))
            {
                continue;
            }

            string term = TextNormalizer.Normalize(pair.Key);
            if (term.Length < MinimumTermLength)
            {
                continue;
            }

            int node = 0;
            foreach (char c in term)
            {
                int next = Child(children, rootChildren, node, c);
                if (next == 0)
                {
                    next = nodeCount++;
                    termAtNode.Add(NoTerm);
                    if (node == 0)
                    {
                        rootChildren[c] = next;
                        rootChars.Add(c);
                    }
                    else
                    {
                        children[Key(node, c)] = next;
                    }
                }

                node = next;
            }

            if (termAtNode[node] == NoTerm)
            {
                termAtNode[node] = termLength.Count;
                termLength.Add(term.Length);
                replacements.Add(pair.Value ?? string.Empty);
            }
        }

        int[] fail = new int[nodeCount];
        int[] dictionaryLink = new int[nodeCount];
        int[] termAt = termAtNode.ToArray();

        // Breadth-first construction of failure and dictionary links. The child index lists every node's children once.
        var childrenOf = new List<(char Char, int Node)>[nodeCount];
        rootChars.Sort();
        foreach (char c in rootChars)
        {
            AddChild(childrenOf, 0, c, rootChildren[c]);
        }

        foreach (KeyValuePair<long, int> edge in children)
        {
            AddChild(childrenOf, (int)(edge.Key >> 16), (char)(edge.Key & 0xFFFF), edge.Value);
        }

        var queue = new Queue<int>();
        var breadthFirstOrder = new List<int>(nodeCount) { 0 };
        if (childrenOf[0] is { } rootEdges)
        {
            foreach ((_, int child) in rootEdges)
            {
                fail[child] = 0;
                queue.Enqueue(child);
            }
        }

        while (queue.Count > 0)
        {
            int node = queue.Dequeue();
            breadthFirstOrder.Add(node);
            if (childrenOf[node] is not { } edges)
            {
                continue;
            }

            foreach ((char c, int child) in edges)
            {
                int f = fail[node];
                int target;
                while (true)
                {
                    target = Child(children, rootChildren, f, c);
                    if (target != 0 || f == 0)
                    {
                        break;
                    }

                    f = fail[f];
                }

                fail[child] = target == child ? 0 : target;
                dictionaryLink[child] = termAt[fail[child]] != NoTerm ? fail[child] : dictionaryLink[fail[child]];
                queue.Enqueue(child);
            }
        }

        int[] edgeStart = new int[nodeCount + 1];
        var edgeChar = new char[children.Count];
        var edgeTarget = new int[children.Count];
        int offset = 0;
        for (int n = 0; n < nodeCount; n++)
        {
            edgeStart[n] = offset;
            if (n != 0 && childrenOf[n] is { } list)
            {
                list.Sort(static (a, b) => a.Char.CompareTo(b.Char));
                foreach ((char c, int child) in list)
                {
                    edgeChar[offset] = c;
                    edgeTarget[offset] = child;
                    offset++;
                }
            }
        }

        edgeStart[nodeCount] = offset;

        // Complete transition table for the shallowest nodes (breadth-first prefix).
        var distinct = new SortedSet<char>(rootChars);

        foreach (char c in edgeChar)
        {
            _ = distinct.Add(c);
        }

        int alphabetSize = distinct.Count + 1;
        var alphabet = new ushort[char.MaxValue + 1];
        var columnChars = new char[alphabetSize];
        ushort column = 1;
        foreach (char c in distinct)
        {
            alphabet[c] = column;
            columnChars[column] = c;
            column++;
        }

        int rows = (int)Math.Min(breadthFirstOrder.Count, Math.Max(1, MaxDeltaCells / alphabetSize));
        int[] deltaRow = new int[nodeCount];
        for (int n = 0; n < nodeCount; n++)
        {
            deltaRow[n] = -1;
        }

        int[] delta = new int[rows * alphabetSize];
        for (int index = 0; index < rows; index++)
        {
            int n = breadthFirstOrder[index];
            deltaRow[n] = index;
            int row = index * alphabetSize;

            if (n == 0)
            {
                for (int a = 1; a < alphabetSize; a++)
                {
                    delta[row + a] = rootChildren[columnChars[a]];
                }

                continue;
            }

            // Start from the failure target's row (shallower, so earlier in breadth-first order), then own edges.
            Array.Copy(delta, deltaRow[fail[n]] * alphabetSize, delta, row, alphabetSize);
            for (int e = edgeStart[n]; e < edgeStart[n + 1]; e++)
            {
                delta[row + alphabet[edgeChar[e]]] = edgeTarget[e];
            }
        }

        var startsTermAscii = new bool[128];
        foreach (char c in rootChars)
        {
            // Terms are normalized to upper case; the text is matched case-insensitively.
            if (c < 128)
            {
                startsTermAscii[c] = true;
                startsTermAscii[char.ToLowerInvariant(c)] = true;
            }
        }

        return new MultiTermMatcher(
            rootChildren,
            edgeStart,
            edgeChar,
            edgeTarget,
            alphabet,
            alphabetSize,
            delta,
            deltaRow,
            fail,
            termAt,
            dictionaryLink,
            termLength.ToArray(),
            replacements.ToArray(),
            startsTermAscii);
    }

    /// <summary>Replaces every match with its replacement; returns the same instance when nothing matches.</summary>
    /// <param name="text">The original text.</param>
    /// <returns>The text with replacements.</returns>
    public string Replace(string text) => Replace(text, skipReplacements: null);

    /// <summary>
    /// Replaces every match with its replacement except matches whose replacement is in <paramref name="skipReplacements"/>
    /// (used for one-shot reveal of explicitly authorized aliases).
    /// </summary>
    /// <param name="text">The original text.</param>
    /// <param name="skipReplacements">Replacements to leave in clear text, or null.</param>
    /// <returns>The text with replacements.</returns>
    public string Replace(string text, ISet<string>? skipReplacements)
    {
        if (text is null)
        {
            throw new ArgumentNullException(nameof(text));
        }

        List<Match> matches = FindMatches(text);
        if (matches.Count == 0)
        {
            return text;
        }

        bool hasSkips = skipReplacements is not null && skipReplacements.Count > 0;
        var builder = new StringBuilder(text.Length);
        int cursor = 0;
        foreach (Match match in matches)
        {
            string replacement = _replacements[match.Term];
            if (hasSkips && skipReplacements!.Contains(replacement))
            {
                builder.Append(text, cursor, match.End - cursor);
            }
            else
            {
                builder.Append(text, cursor, match.Start - cursor).Append(replacement);
            }

            cursor = match.End;
        }

        builder.Append(text, cursor, text.Length - cursor);
        return builder.ToString();
    }

    /// <summary>Finds the leftmost-longest non-overlapping matches, as ranges of the original text.</summary>
    /// <param name="text">The original text.</param>
    /// <returns>Matches ordered by position.</returns>
    public List<Match> FindMatches(string text)
    {
        if (text is null)
        {
            throw new ArgumentNullException(nameof(text));
        }

        if (text.Length == 0 || _termLength.Length == 0)
        {
            return [];
        }

        // ASCII-only texts (the common case) are scanned in place: normalized index = original index.
        char[]? normalized = null;
        int[]? sourceIndex = null;
        int normalizedLength = text.Length;
        foreach (char ch in text)
        {
            if (ch >= 0x80)
            {
                normalized = TextNormalizer.Normalize(text, out sourceIndex, out normalizedLength);
                break;
            }
        }

        // Every occurrence (start, length, term) found; usually few, so no per-position arrays.
        var candidates = new List<Match>();
        int node = 0;
        for (int i = 0; i < normalizedLength; i++)
        {
            char c;
            if (normalized is null)
            {
                if (node == 0)
                {
                    // Prefilter: at the root, skip every character that cannot start a term (the text is ASCII here).
                    while (i < normalizedLength && !_startsTermAscii[text[i]])
                    {
                        i++;
                    }

                    if (i >= normalizedLength)
                    {
                        break;
                    }
                }

                c = text[i];
                if (c is >= 'a' and <= 'z')
                {
                    c = (char)(c - 32);
                }
            }
            else
            {
                c = normalized[i];
            }

            int deltaRow = _deltaRow[node];
            node = deltaRow >= 0 ? _delta[(deltaRow * _alphabetSize) + _alphabet[c]] : SparseNext(node, c);

            for (int hit = _termAtNode[node] != NoTerm ? node : _dictionaryLink[node]; hit != 0; hit = _dictionaryLink[hit])
            {
                int term = _termAtNode[hit];
                int length = _termLength[term];
                candidates.Add(new Match(i - length + 1, length, term));
            }
        }

        return Select(text, sourceIndex, candidates);
    }

    private int SparseNext(int node, char c)
    {
        while (true)
        {
            int next = Step(node, c);
            if (next != 0)
            {
                return next;
            }

            if (node == 0)
            {
                return 0;
            }

            node = _fail[node];
            int row = _deltaRow[node];
            if (row >= 0)
            {
                return _delta[(row * _alphabetSize) + _alphabet[c]];
            }
        }
    }

    // Candidates hold normalized (start, length); the result holds original [start, end).
    private static List<Match> Select(string text, int[]? sourceIndex, List<Match> candidates)
    {
        var result = new List<Match>();
        if (candidates.Count == 0)
        {
            return result;
        }

        // Leftmost first, then longest.
        candidates.Sort(static (x, y) => x.Start != y.Start ? x.Start.CompareTo(y.Start) : y.End.CompareTo(x.End));
        int nextFree = 0;
        foreach (Match candidate in candidates)
        {
            int start = candidate.Start;
            int length = candidate.End;
            if (start < nextFree)
            {
                continue;
            }

            int originalStart = sourceIndex is null ? start : sourceIndex[start];
            int originalEnd = (sourceIndex is null ? start + length - 1 : sourceIndex[start + length - 1]) + 1;

            // Combining marks that follow the last matched character belong to it (decomposed input such as "e" + U+0301).
            while (originalEnd < text.Length && TextNormalizer.IsCombiningMark(text[originalEnd]))
            {
                originalEnd++;
            }

            // A supplementary character is mapped on its high surrogate: take the low one too.
            if (originalEnd < text.Length && char.IsHighSurrogate(text[originalEnd - 1]) && char.IsLowSurrogate(text[originalEnd]))
            {
                originalEnd++;
            }

            // A match starting inside a character already consumed (decomposition into several letters) is skipped.
            if (result.Count > 0 && originalStart < result[result.Count - 1].End)
            {
                continue;
            }

            // Whole-word matching: a letter or digit right next to a term edge that is itself a letter or digit
            // means the candidate is part of a longer word ("Ann" in "Channel"): not a match.
            if (!OnWordBoundaries(text, originalStart, originalEnd))
            {
                continue;
            }

            result.Add(new Match(originalStart, originalEnd, candidate.Term));
            nextFree = start + length;
        }

        return result;
    }

    private static bool OnWordBoundaries(string text, int start, int end)
    {
        if (IsWordChar(text[start]) && start > 0 && IsWordChar(text[start - 1]))
        {
            return false;
        }

        return !(IsWordChar(text[end - 1]) && end < text.Length && IsWordChar(text[end]));
    }

    // Letters, digits and combining marks. Surrogates count as non-word: an unknown symbol never prevents masking.
    private static bool IsWordChar(char c) => char.IsLetterOrDigit(c) || TextNormalizer.IsCombiningMark(c);

    private int Step(int node, char c)
    {
        if (node == 0)
        {
            return _rootChildren[c];
        }

        int low = _edgeStart[node];
        int high = _edgeStart[node + 1] - 1;
        while (low <= high)
        {
            int mid = (low + high) >> 1;
            char found = _edgeChar[mid];
            if (found == c)
            {
                return _edgeTarget[mid];
            }

            if (found < c)
            {
                low = mid + 1;
            }
            else
            {
                high = mid - 1;
            }
        }

        return 0;
    }

    private static int Child(Dictionary<long, int> children, int[] rootChildren, int node, char c)
    {
        if (node == 0)
        {
            return rootChildren[c];
        }

        return children.TryGetValue(Key(node, c), out int child) ? child : 0;
    }

    private static long Key(int node, char c) => ((long)node << 16) | c;

    private static void AddChild(List<(char Char, int Node)>[] childrenOf, int parent, char c, int child)
    {
        (childrenOf[parent] ??= []).Add((c, child));
    }

    /// <summary>A match: range [Start, End) of the original text and the term id.</summary>
    /// <param name="Start">Start index in the original text.</param>
    /// <param name="End">End index (exclusive) in the original text.</param>
    /// <param name="Term">Term id.</param>
    internal readonly record struct Match(int Start, int End, int Term);
}
