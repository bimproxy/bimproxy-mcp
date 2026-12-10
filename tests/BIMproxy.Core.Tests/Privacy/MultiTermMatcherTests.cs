// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Text;
using BIMproxy.Core.Privacy;
using CsCheck;

namespace BIMproxy.Core.Tests.Privacy;

public sealed class MultiTermMatcherTests
{
    private static KeyValuePair<string, string> P(string term, string alias) => new(term, alias);

    [Fact]
    public void Replaces_case_and_accent_insensitively_and_keeps_surrounding_text()
    {
        MultiTermMatcher matcher = MultiTermMatcher.Build([P("Société Générale", "COMPANY_1")]);

        matcher.Replace("Client: SOCIETE GENERALE, Paris").Should().Be("Client: COMPANY_1, Paris");
        matcher.Replace("société générale").Should().Be("COMPANY_1");
        matcher.Replace("nothing here").Should().Be("nothing here");
    }

    [Fact]
    public void The_first_character_prefilter_skips_only_what_cannot_start_a_term()
    {
        MultiTermMatcher matcher = MultiTermMatcher.Build([P("Acme", "A"), P("1 rue du Canari", "ADDR"), P("x", "X")]);

        // Skipped runs, terms at the very start, in the middle (any case) and at the very end of an ASCII text.
        matcher.Replace("Acme").Should().Be("A");
        matcher.Replace("zzz--- 99 ACME ,,, acme").Should().Be("zzz--- 99 A ,,, A");
        matcher.Replace("0123456789 1 RUE DU CANARI.").Should().Be("0123456789 ADDR.");
        matcher.Replace("-----------").Should().Be("-----------");
        matcher.Replace("abc x").Should().Be("abc X");
        matcher.Replace("Acm").Should().Be("Acm");
        matcher.FindMatches("no match, only letters and digits 42").Should().BeEmpty();
    }

    [Fact]
    public void Leftmost_longest_wins_and_matches_never_overlap()
    {
        MultiTermMatcher matcher = MultiTermMatcher.Build([P("Canary", "A"), P("Canary Tower", "B"), P("Tower Hill", "C")]);

        matcher.Replace("Canary Tower Hill").Should().Be("B Hill");
        matcher.Replace("Canary Towe").Should().Be("A Towe");
    }

    [Fact]
    public void A_term_hidden_behind_a_longer_one_ending_at_the_same_place_is_still_found()
    {
        // "xay" is taken first; "abcd" overlaps it; "bcd" must still be replaced.
        MultiTermMatcher matcher = MultiTermMatcher.Build([P("xay", "1"), P("abcd", "2"), P("bcd", "3")]);

        matcher.Replace("xay-bcd").Should().Be("1-3");
        matcher.Replace("xay abcd").Should().Be("1 2");
        matcher.Replace("xay-abcd bcd").Should().Be("1-2 3");
    }

    [Fact]
    public void Short_terms_match_only_as_whole_words()
    {
        MultiTermMatcher matcher = MultiTermMatcher.Build([P("AB", "X"), P("é", "Y")]);

        matcher.TermCount.Should().Be(2);
        matcher.Replace("AB é").Should().Be("X Y");
        matcher.Replace("Mr AB, ABC, tab, CAB; été").Should().Be("Mr X, ABC, tab, CAB; été");
    }

    [Fact]
    public void Terms_never_match_inside_a_longer_word()
    {
        MultiTermMatcher matcher = MultiTermMatcher.Build([P("Ann", "PERSON_1")]);

        matcher.Replace("Channel").Should().Be("Channel");
        matcher.Replace("Anne Annex Joann Ann2 2Ann").Should().Be("Anne Annex Joann Ann2 2Ann");
        matcher.Replace("Ann, Ann. (Ann) Ann-Marie ANN").Should().Be("PERSON_1, PERSON_1. (PERSON_1) PERSON_1-Marie PERSON_1");
        matcher.Replace("Zoë Åsa Ann").Should().Be("Zoë Åsa PERSON_1");
        MultiTermMatcher.Build([P("Zoé", "P")]).Replace("Zoéé Zoé!").Should().Be("Zoéé P!");
    }

    [Fact]
    public void Terms_ending_with_punctuation_do_not_need_a_boundary_after_it()
    {
        MultiTermMatcher matcher = MultiTermMatcher.Build([P("St.", "S"), P("ACME-", "A")]);

        matcher.Replace("St.Pierre").Should().Be("SPierre");
        matcher.Replace("ACME-Corp").Should().Be("ACorp");
    }

    [Fact]
    public void Duplicate_terms_after_normalization_keep_the_first_replacement()
    {
        MultiTermMatcher matcher = MultiTermMatcher.Build([P("Zürich", "LOCATION_1"), P("ZURICH", "LOCATION_2")]);

        matcher.TermCount.Should().Be(1);
        matcher.Replace("zurich").Should().Be("LOCATION_1");
    }

    [Fact]
    public void Decomposed_accents_are_mapped_back_to_whole_original_characters()
    {
        MultiTermMatcher matcher = MultiTermMatcher.Build([P("Chloé", "PERSON_1"), P("Zoë Café", "TEXT_1")]);

        // "e" + COMBINING ACUTE ACCENT, and "e" + COMBINING DIAERESIS.
        matcher.Replace("Mme Chloé Martin").Should().Be("Mme PERSON_1 Martin");
        matcher.Replace("Zoë Café!").Should().Be("TEXT_1!");
        matcher.Replace("CHLOÉ").Should().Be("PERSON_1");
    }

    [Fact]
    public void Matches_the_previous_implementation_semantics_on_random_inputs()
    {
        Gen<string> word = Gen.Char['a', 'c'].Array[3, 6].Select(chars => new string(chars));
        Gen<List<string>> terms = word.List[1, 8];
        Gen<string> text = Gen.OneOf(Gen.Char['a', 'c'], Gen.Const(' '), Gen.Const('B'), Gen.Const('á'))
            .Array[0, 60]
            .Select(chars => new string(chars));

        Gen.Select(terms, text).Sample(sample =>
        {
            (List<string> termList, string input) = sample;
            List<KeyValuePair<string, string>> pairs = termList
                .Select((t, i) => P(t, "<" + i.ToString(System.Globalization.CultureInfo.InvariantCulture) + ">"))
                .ToList();

            string actual = MultiTermMatcher.Build(pairs).Replace(input);
            string expected = NaiveLeftmostLongest(input, pairs);
            actual.Should().Be(expected, "terms: " + string.Join("|", termList) + " text: " + input);
        }, iter: 3000);
    }

    [Fact]
    public void Sensitive_term_replacer_rebuilds_only_when_the_alias_table_changes()
    {
        var table = new AliasTable();
        _ = table.GetOrAdd("Canary Tower", "PROJECT");
        MultiTermMatcher first = SensitiveTermReplacer.MatcherFor(table);
        SensitiveTermReplacer.MatcherFor(table).Should().BeSameAs(first);

        _ = table.GetOrAdd("Jean Canari", "PERSON");
        MultiTermMatcher second = SensitiveTermReplacer.MatcherFor(table);
        second.Should().NotBeSameAs(first);
        SensitiveTermReplacer.Replace("Jean Canari at Canary Tower", table).Should().Be("PERSON_1 at PROJECT_1");
    }

    [Fact]
    public void Ten_thousand_terms_over_one_megabyte_meet_the_performance_budget()
    {
        var random = new Random(42);
        var pairs = new List<KeyValuePair<string, string>>(10_000);
        for (int i = 0; i < 10_000; i++)
        {
            pairs.Add(P(RandomWord(random, 6 + random.Next(14)) + " " + RandomWord(random, 4 + random.Next(8)), "TEXT_" + (i + 1).ToString(System.Globalization.CultureInfo.InvariantCulture)));
        }

        var builder = new StringBuilder(1 << 20);
        while (builder.Length < 1 << 20)
        {
            builder.Append(RandomWord(random, 3 + random.Next(9))).Append(' ');
            if (random.Next(200) == 0)
            {
                builder.Append(pairs[random.Next(pairs.Count)].Key).Append(' ');
            }
        }

        string text = builder.ToString();

        // Warm up (JIT), then measure the best of three runs.
        _ = MultiTermMatcher.Build(pairs.Take(100)).Replace(text.Substring(0, 1000));
        long build = long.MaxValue;
        long replace = long.MaxValue;
        MultiTermMatcher matcher = MultiTermMatcher.Empty;
        for (int run = 0; run < 3; run++)
        {
            var watch = Stopwatch.StartNew();
            matcher = MultiTermMatcher.Build(pairs);
            build = Math.Min(build, watch.ElapsedMilliseconds);
            watch.Restart();
            _ = matcher.Replace(text);
            replace = Math.Min(replace, watch.ElapsedMilliseconds);
        }

        TestContext.Current.SendDiagnosticMessage($"build {build} ms, replace {replace} ms for 1 MiB and 10 000 terms");
        matcher.TermCount.Should().Be(10_000);

        // The budget (build < 200 ms, replace < 50 ms) is for an optimized build on an idle machine. The test runs next to
        // other test assemblies (a developer machine running them in parallel is as noisy as a shared CI runner), so the
        // check keeps a margin that still catches an algorithmic regression (10x and more) but not a busy CPU; Debug builds
        // get a larger one.
        bool optimized = typeof(MultiTermMatcher).Assembly.GetCustomAttribute<DebuggableAttribute>()?.IsJITOptimizerDisabled != true;
        int factor = optimized ? 4 : 8;
        build.Should().BeLessThan(200 * factor);
        replace.Should().BeLessThan(50 * factor);
    }

    private static string RandomWord(Random random, int length)
    {
        var chars = new char[length];
        for (int i = 0; i < length; i++)
        {
            chars[i] = (char)('a' + random.Next(26));
        }

        return new string(chars);
    }

    private static int EndOf(string text, int end)
    {
        while (end < text.Length && TextNormalizer.IsCombiningMark(text[end]))
        {
            end++;
        }

        return end;
    }

    private static bool Word(char c) => char.IsLetterOrDigit(c) || TextNormalizer.IsCombiningMark(c);

    private static bool OnWordBoundaries(string text, int start, int end) =>
        !(start > 0 && Word(text[start]) && Word(text[start - 1]))
        && !(end < text.Length && Word(text[end - 1]) && Word(text[end]));

    // Reference: at each position, the longest term (normalized comparison) starting there; then skip past it.
    private static string NaiveLeftmostLongest(string text, List<KeyValuePair<string, string>> pairs)
    {
        string normalized = TextNormalizer.Normalize(text, out List<int> map);
        var terms = new List<(string Term, string Alias)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (KeyValuePair<string, string> pair in pairs)
        {
            string n = TextNormalizer.Normalize(pair.Key);
            if (n.Length >= 1 && seen.Add(n))
            {
                terms.Add((n, pair.Value));
            }
        }

        var output = new StringBuilder();
        int cursor = 0;
        for (int i = 0; i < normalized.Length;)
        {
            (string Term, string Alias)? best = null;
            foreach ((string term, string alias) in terms)
            {
                if (i + term.Length <= normalized.Length
                    && string.CompareOrdinal(normalized, i, term, 0, term.Length) == 0
                    && (best is null || term.Length > best.Value.Term.Length)
                    && OnWordBoundaries(text, map[i], EndOf(text, map[i + term.Length - 1] + 1)))
                {
                    best = (term, alias);
                }
            }

            if (best is null)
            {
                i++;
                continue;
            }

            int start = map[i];
            int end = map[i + best.Value.Term.Length - 1] + 1;
            while (end < text.Length && TextNormalizer.IsCombiningMark(text[end]))
            {
                end++;
            }

            output.Append(text, cursor, start - cursor).Append(best.Value.Alias);
            cursor = end;
            i += best.Value.Term.Length;
        }

        output.Append(text, cursor, text.Length - cursor);
        return output.ToString();
    }
}
