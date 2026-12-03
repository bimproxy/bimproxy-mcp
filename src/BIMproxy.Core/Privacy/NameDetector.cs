// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using BIMproxy.Contracts.Privacy;

namespace BIMproxy.Core.Privacy;

/// <summary>
/// Detects person names and company names in free texts (French and English), without any list of surnames. Work is a
/// single linear pass over whitespace-delimited tokens: no regular expression, hence no backtracking and no timeout.
/// <list type="bullet">
/// <item>Company: a legal form (SARL, SAS, GmbH, Ltd, LLC...) next to 1 to 5 capitalized words, before or after it.</item>
/// <item>Person (a): an honorific (M., Mme, Dr, Mr...) followed by 1 to 3 capitalized words.</item>
/// <item>Person (b): a first name of an embedded list next to a capitalized surname (<c>Jean Martin</c>, <c>MARTIN Jean</c>).</item>
/// <item>Person (c): capitalized words after a context word (<c>par</c>, <c>by</c>, <c>contact</c>, <c>responsable</c>,
/// <c>chef de projet</c>, <c>architecte</c>, <c>client</c>, <c>maître d'ouvrage</c>, <c>MOA</c>, <c>MOE</c>...).</item>
/// </list>
/// A stop list of building vocabulary, Revit category and family words, and legal forms keeps architecture texts intact.
/// A first name that is also a common word (<c>Pierre</c>, <c>Marine</c>, <c>Rose</c>...) only matches next to a surname.
/// </summary>
internal static class NameDetector
{
    private const int MaxCompanyWords = 5;
    private const int MaxPersonWords = 3;

    private static readonly Lazy<WordLists> Lists = new(WordLists.Load);

    private static readonly string[] LegalForms =
    [
        "SARL", "SAS", "SASU", "SA", "SCI", "EURL", "SNC", "SCOP", "GIE", "GmbH", "AG", "Ltd", "Limited", "LLC", "LLP", "Inc",
        "Corp", "BV", "NV", "SPRL", "SRL", "SpA",
    ];

    private static readonly HashSet<string> LegalFormSet = BuildLegalFormSet();

    private static readonly HashSet<string> CompanyWords = new(StringComparer.Ordinal)
    {
        "construction", "constructions", "batiment", "batiments", "btp", "group", "groupe", "promotion", "immobilier", "engineering",
        "ingenierie", "services", "industries", "associes", "architectes", "architects", "partners", "consulting", "conseil",
        "structures", "structure", "fluides", "electricite", "plomberie", "menuiseries", "menuiserie", "travaux", "renovation",
        "habitat", "builders", "building", "buildings", "steel", "roofing", "plumbing", "terrassement", "bureau", "etudes",
    };

    // Short honorifics, any case, with or without a dot (except a lower case "me", a pronoun).
    private static readonly HashSet<string> ShortHonorifics = new(StringComparer.Ordinal)
    {
        "mme", "mmes", "mlle", "mlles", "me", "dr", "pr", "mr", "mrs", "ms", "miss", "sir", "sr", "sra",
    };

    // Long honorifics, in any case.
    private static readonly HashSet<string> LongHonorifics = new(StringComparer.Ordinal)
    {
        "monsieur", "madame", "mademoiselle", "maitre", "prof", "professeur", "herr", "frau", "messieurs", "mesdames",
    };

    // Context phrases, as normalized words (see TextNormalizer).
    private static readonly string[][] ContextPhrases =
    [
        ["par"], ["by"], ["de", "la", "part", "de"], ["contact"], ["responsable"], ["chef", "de", "projet"], ["architecte"],
        ["client"], ["maitre", "d'ouvrage"], ["moa"], ["moe"],
    ];

    /// <summary>Finds person and company spans in a text.</summary>
    /// <param name="text">The text.</param>
    /// <returns>Candidate spans (may overlap each other; the caller keeps leftmost-longest).</returns>
    public static List<PiiSpan> Find(string text)
    {
        var spans = new List<PiiSpan>();
        if (string.IsNullOrEmpty(text))
        {
            return spans;
        }

        List<Token> tokens = Tokenize(text);
        FindCompanies(tokens, spans);
        FindHonorificNames(tokens, spans);
        FindFirstNameNames(tokens, spans);
        FindContextNames(tokens, spans);
        return spans;
    }

    /// <summary>Tells whether a word is architecture vocabulary (stop list) that must never be taken for a name.</summary>
    /// <param name="word">The word, any case.</param>
    /// <returns>True when it is a stop word.</returns>
    public static bool IsStopWord(string word) => Lists.Value.IsStop(Fold(word));

    // Lower case, no accent, compatibility forms and dash variants unified (same normalization as the matcher).
    private static string Fold(string word) => TextNormalizer.Normalize(word).ToLowerInvariant();

    private static HashSet<string> BuildLegalFormSet()
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (string form in LegalForms)
        {
            _ = set.Add(form);
            _ = set.Add(form.ToUpperInvariant());
            _ = set.Add(InsertDots(form));
        }

        return set;
    }

    // "SARL" -> "S.A.R.L" (the trailing dot is trimmed by the tokenizer).
    private static string InsertDots(string form)
    {
        var builder = new StringBuilder();
        for (int i = 0; i < form.Length; i++)
        {
            if (i > 0)
            {
                _ = builder.Append('.');
            }

            _ = builder.Append(form[i]);
        }

        return builder.ToString();
    }

    private static void FindCompanies(List<Token> tokens, List<PiiSpan> spans)
    {
        for (int i = 0; i < tokens.Count; i++)
        {
            Token form = tokens[i];
            if (!IsLegalForm(form))
            {
                continue;
            }

            // After the form first ("SARL Durand Bâtiment"); "Limited" is a common word, so only after a name.
            var run = new List<int>();
            int j = i + 1;
            while (form.Core != "Limited" && run.Count < MaxCompanyWords && j < tokens.Count && !tokens[j - 1].BreakAfter && TakesCompanyWord(tokens[j], tokens, j))
            {
                run.Add(j);
                j++;
            }

            TrimStopWords(tokens, run, fromEnd: true);
            if (run.Count > 0)
            {
                Add(spans, form.Start, tokens[run[run.Count - 1]].End, Aliases.Company);
                continue;
            }

            // Before the form ("Durand Bâtiment SARL").
            run.Clear();
            j = i - 1;
            while (run.Count < MaxCompanyWords && j >= 0 && !tokens[j].BreakAfter && TakesCompanyWord(tokens[j], tokens, j))
            {
                run.Insert(0, j);
                j--;
            }

            TrimStopWords(tokens, run, fromEnd: false);
            if (run.Count > 0)
            {
                Add(spans, tokens[run[0]].Start, form.End, Aliases.Company);
            }
        }
    }

    // Building words that are also the usual tail of a company name ("Durand Bâtiment", "Atlas Structures"): kept in a run.
    private static bool IsCompanyWord(string folded) => CompanyWords.Contains(folded);

    private static bool TakesCompanyWord(Token token, List<Token> tokens, int index)
    {
        if (token.Core == "&")
        {
            // A connector only between two words.
            return index > 0 && index + 1 < tokens.Count && IsCapitalizedWord(tokens[index + 1].Core) && !IsLegalForm(tokens[index + 1]);
        }

        return IsCapitalizedWord(token.Core) && !IsLegalForm(token);
    }

    // Removes stop words (and connectors) at the far end of a run; the run is kept only when an identifying word remains.
    private static void TrimStopWords(List<Token> tokens, List<int> run, bool fromEnd)
    {
        while (run.Count > 0)
        {
            int edge = fromEnd ? run[run.Count - 1] : run[0];
            if (tokens[edge].Core != "&" && (!Lists.Value.IsStop(tokens[edge].Folded) || IsCompanyWord(tokens[edge].Folded)))
            {
                break;
            }

            run.RemoveAt(fromEnd ? run.Count - 1 : 0);
        }

        // A leading stop word is a lead-in ("Voir Garnier Menuiseries SA", "Façade Moreau BV"): drop it from the start too.
        while (run.Count > 1 && Lists.Value.IsStop(tokens[run[0]].Core))
        {
            run.RemoveAt(0);
        }

        bool identifying = false;
        foreach (int index in run)
        {
            if (tokens[index].Core != "&" && !Lists.Value.IsStop(tokens[index].Folded))
            {
                identifying = true;
            }
        }

        if (!identifying)
        {
            run.Clear();
        }
    }

    private static void FindHonorificNames(List<Token> tokens, List<PiiSpan> spans)
    {
        for (int i = 0; i + 1 < tokens.Count; i++)
        {
            if (!IsHonorific(tokens[i]))
            {
                continue;
            }

            AddNameRun(tokens, i + 1, spans, rejectAcronyms: false);
        }
    }

    // "M.", "Mme", "MME", "Dr.", "Mr,", "Monsieur", "FRAU"...; a name must follow (checked by the caller).
    private static bool IsHonorific(Token token)
    {
        if (token.Raw == "M." || token.Raw == "M.,")
        {
            return true;
        }

        if (LongHonorifics.Contains(token.Folded))
        {
            return true;
        }

        return ShortHonorifics.Contains(token.Folded)
            && (token.Folded != "me" || token.Raw.IndexOf('.') >= 0 || !char.IsLower(token.Core[0]));
    }

    private static void FindFirstNameNames(List<Token> tokens, List<PiiSpan> spans)
    {
        WordLists lists = Lists.Value;
        for (int i = 0; i + 1 < tokens.Count; i++)
        {
            Token a = tokens[i];
            Token b = tokens[i + 1];
            if (a.BreakAfter || !IsCapitalizedWord(a.Core) || !IsCapitalizedWord(b.Core) || lists.IsStop(a.Folded) || lists.IsStop(b.Folded))
            {
                continue;
            }

            bool aAllCaps = IsAllCaps(a.Core);
            bool bAllCaps = IsAllCaps(b.Core);

            // "Jean Martin", "John SMITH": the first name comes first.
            if (lists.IsFirstName(a.Folded, out bool aAmbiguous) && !(aAllCaps && aAmbiguous))
            {
                bool bIsFirstName = lists.IsFirstName(b.Folded, out _);
                if (!aAmbiguous || !bIsFirstName)
                {
                    int last = ExtendNameRun(tokens, i + 1, 2);
                    Add(spans, a.Start, tokens[last].End, Aliases.Person);
                    i = last;
                    continue;
                }
            }

            // "MARTIN Jean": surname in capitals first, then a first name.
            if (aAllCaps && !bAllCaps && lists.IsFirstName(b.Folded, out bool bAmbiguous) && !bAmbiguous)
            {
                Add(spans, a.Start, b.End, Aliases.Person);
                i++;
            }
        }
    }

    // After "First Second", takes the capitalized non-stop words that follow ("Jean Pierre Martin"), up to the word limit.
    private static int ExtendNameRun(List<Token> tokens, int last, int words)
    {
        while (words < MaxPersonWords && !tokens[last].BreakAfter && last + 1 < tokens.Count)
        {
            Token next = tokens[last + 1];
            if (!IsCapitalizedWord(next.Core) || Lists.Value.IsStop(next.Folded) || IsLegalForm(next))
            {
                break;
            }

            last++;
            words++;
        }

        return last;
    }

    private static void FindContextNames(List<Token> tokens, List<PiiSpan> spans)
    {
        for (int i = 0; i < tokens.Count; i++)
        {
            int next = MatchContext(tokens, i);
            if (next < 0)
            {
                continue;
            }

            AddNameRun(tokens, next, spans, rejectAcronyms: true);
        }
    }

    // Returns the index of the token after the context phrase starting at i (a lone ":" is skipped), or -1.
    private static int MatchContext(List<Token> tokens, int start)
    {
        foreach (string[] phrase in ContextPhrases)
        {
            int index = start;
            bool matched = true;
            for (int w = 0; w < phrase.Length; w++, index++)
            {
                if (index >= tokens.Count || !string.Equals(tokens[index].Folded, phrase[w], StringComparison.Ordinal))
                {
                    matched = false;
                    break;
                }

                // Only the last word of the phrase may be followed by a colon or other punctuation.
                if (w < phrase.Length - 1 && tokens[index].BreakAfter)
                {
                    matched = false;
                    break;
                }
            }

            if (!matched)
            {
                continue;
            }

            int last = index - 1;
            if (tokens[last].BreakAfter && !tokens[last].ColonAfter)
            {
                continue;
            }

            if (index < tokens.Count && tokens[index].Core.Length == 0 && tokens[index].Raw == ":")
            {
                index++;
            }

            return index < tokens.Count ? index : -1;
        }

        return -1;
    }

    // Adds the 1 to 3 capitalized, non-stop words starting at the index as one person span.
    private static void AddNameRun(List<Token> tokens, int first, List<PiiSpan> spans, bool rejectAcronyms)
    {
        int end = -1;
        int count = 0;
        for (int j = first; j < tokens.Count && count < MaxPersonWords; j++)
        {
            Token token = tokens[j];
            if (!IsCapitalizedWord(token.Core) || (rejectAcronyms && IsAcronym(token.Core)) || Lists.Value.IsStop(token.Folded) || IsLegalForm(token))
            {
                break;
            }

            end = token.End;
            count++;
            if (token.BreakAfter)
            {
                break;
            }
        }

        if (count > 0)
        {
            Add(spans, tokens[first].Start, end, Aliases.Person);
        }
    }

    private static void Add(List<PiiSpan> spans, int start, int end, string category) =>
        spans.Add(new PiiSpan(start, end - start, category));

    private static bool IsLegalForm(Token token) => LegalFormSet.Contains(token.Core);

    // A word starting with a capital letter followed by lowercase letters, or all capitals (3 letters or more);
    // apostrophes and hyphens join parts. No digit, no underscore.
    private static bool IsCapitalizedWord(string core)
    {
        if (core.Length < 2)
        {
            return false;
        }

        int letters = 0;
        int upper = 0;
        for (int i = 0; i < core.Length; i++)
        {
            char c = core[i];
            if (char.IsLetter(c))
            {
                letters++;
                if (char.IsUpper(c))
                {
                    upper++;
                }
            }
            else if (c is not ('-' or '\'' or '’'))
            {
                return false;
            }
        }

        if (letters < 2 || !char.IsUpper(core[0]))
        {
            return false;
        }

        if (upper == letters)
        {
            return letters >= 3;
        }

        // Capitalized: every part after a hyphen or apostrophe starts with a capital, and there is no other capital.
        for (int i = 1; i < core.Length; i++)
        {
            if (char.IsUpper(core[i]) && !(core[i - 1] is '-' or '\'' or '’'))
            {
                return false;
            }
        }

        return true;
    }

    // A short word in capitals after a context word is an acronym ("by IFC", "client MCP"), not a surname in capitals.
    private static bool IsAcronym(string core) => IsAllCaps(core) && core.Length <= 4;

    private static bool IsAllCaps(string core)
    {
        bool anyLetter = false;
        foreach (char c in core)
        {
            if (char.IsLetter(c))
            {
                anyLetter = true;
                if (!char.IsUpper(c))
                {
                    return false;
                }
            }
        }

        return anyLetter;
    }

    private static List<Token> Tokenize(string text)
    {
        var tokens = new List<Token>();
        int i = 0;
        while (i < text.Length)
        {
            if (char.IsWhiteSpace(text[i]))
            {
                i++;
                continue;
            }

            int start = i;
            while (i < text.Length && !char.IsWhiteSpace(text[i]))
            {
                i++;
            }

            string raw = text.Substring(start, i - start);
            int coreStart = 0;
            while (coreStart < raw.Length && raw[coreStart] is '(' or '[' or '"' or '«')
            {
                coreStart++;
            }

            int coreEnd = raw.Length;
            bool colon = false;
            bool broke = false;
            while (coreEnd > coreStart && raw[coreEnd - 1] is ',' or ';' or ':' or '.' or ')' or ']' or '"' or '»' or '!' or '?')
            {
                if (raw[coreEnd - 1] == ':')
                {
                    colon = true;
                }

                broke = true;
                coreEnd--;
            }

            // "M." and "Dr." keep their meaning through Raw; the dot is not a break for them.
            string core = raw.Substring(coreStart, coreEnd - coreStart);
            tokens.Add(new Token(start + coreStart, start + coreEnd, raw, core, broke, colon, Fold(core)));
        }

        return tokens;
    }

    private sealed record Token(int Start, int End, string Raw, string Core, bool BreakAfter, bool ColonAfter, string Folded);

    private sealed class WordLists
    {
        private readonly HashSet<string> _stop;
        private readonly HashSet<string> _firstNames;
        private readonly HashSet<string> _ambiguous;

        private WordLists(HashSet<string> stop, HashSet<string> firstNames, HashSet<string> ambiguous)
        {
            _stop = stop;
            _firstNames = firstNames;
            _ambiguous = ambiguous;
        }

        public static WordLists Load()
        {
            var stop = new HashSet<string>(StringComparer.Ordinal);
            foreach (string line in ReadLines("stop-words.txt"))
            {
                _ = stop.Add(line);
            }

            var first = new HashSet<string>(StringComparer.Ordinal);
            var ambiguous = new HashSet<string>(StringComparer.Ordinal);
            foreach (string line in ReadLines("first-names.txt"))
            {
                if (line[0] == '~')
                {
                    string name = line.Substring(1);
                    _ = first.Add(name);
                    _ = ambiguous.Add(name);
                }
                else
                {
                    _ = first.Add(line);
                }
            }

            return new WordLists(stop, first, ambiguous);
        }

        // A hyphenated word is a stop word when one of its parts is.
        public bool IsStop(string normalized)
        {
            if (normalized.EndsWith("'s", StringComparison.Ordinal))
            {
                normalized = normalized.Substring(0, normalized.Length - 2);
            }

            if (_stop.Contains(normalized))
            {
                return true;
            }

            foreach (string part in normalized.Split('-'))
            {
                if (_stop.Contains(part))
                {
                    return true;
                }
            }

            return false;
        }

        // A hyphenated first name ("Jean-Pierre") is one when every part is; it is ambiguous when one part is.
        public bool IsFirstName(string normalized, out bool ambiguous)
        {
            ambiguous = false;
            if (_firstNames.Contains(normalized))
            {
                ambiguous = _ambiguous.Contains(normalized);
                return true;
            }

            string[] parts = normalized.Split('-');
            if (parts.Length < 2)
            {
                return false;
            }

            foreach (string part in parts)
            {
                if (!_firstNames.Contains(part))
                {
                    return false;
                }

                ambiguous |= _ambiguous.Contains(part);
            }

            return true;
        }

        private static List<string> ReadLines(string file)
        {
            Assembly assembly = typeof(NameDetector).Assembly;
            string? resource = null;
            foreach (string name in assembly.GetManifestResourceNames())
            {
                if (name.EndsWith("Privacy.Data." + file, StringComparison.Ordinal))
                {
                    resource = name;
                }
            }

            if (resource is null)
            {
                throw new InvalidOperationException("Embedded resource not found: " + file);
            }

            using Stream stream = assembly.GetManifestResourceStream(resource)!;
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var lines = new List<string>();
            string? line;
            while ((line = reader.ReadLine()) is not null)
            {
                line = line.Trim();
                if (line.Length > 0 && line[0] != '#')
                {
                    lines.Add(line);
                }
            }

            return lines;
        }
    }
}
