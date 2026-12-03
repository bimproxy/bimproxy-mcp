// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Core.Privacy;

namespace BIMproxy.Core.Tests.Privacy;

/// <summary>
/// Leak-rate harness. A red-team corpus of invented French and English texts, of the kind found in Revit
/// models, goes through the egress filter at Protected with an empty alias table (nothing is known in advance: only the
/// detectors work). Recall is measured per category (sensitive spans no longer readable in the output) and the
/// false-positive rate on the clean strings (changed by the filter). The table is printed and gated.
/// </summary>
public sealed class LeakRateTests
{
    // Capitalized words that are not identifying: legal forms and generic company words.
    private static readonly HashSet<string> NonIdentifying = new(StringComparer.OrdinalIgnoreCase)
    {
        "SARL", "SAS", "SASU", "SA", "SCI", "EURL", "SNC", "SCOP", "GIE", "GmbH", "AG", "Ltd", "Limited", "LLC", "LLP", "Inc",
        "Corp", "BV", "NV", "SPRL", "SRL", "SpA", "Construction", "Bâtiment", "Group", "Steel", "Roofing", "Plumbing",
        "Builders", "Engineering", "Interiors", "Structures", "Menuiseries", "Frères", "Promotion", "Fluides", "Terrassement",
        "Électricité", "Studio", "Atelier", "Cabinet", "Maison", "Groupe", "Entreprise", "Établissements", "Bureau", "études",
        "Verte", "Lumière", "Clair", "Obscur", "Nord", "Bau", "Instalace", "Dr", "Mr", "Mrs", "Ms", "Mme", "Mlle", "Me", "Pr",
        "des", "d'études",
    };

    private static readonly string[] Gated = ["email", "phone", "iban", "address"];
    private static readonly string[] GatedNames = ["person", "company"];

    private readonly ITestOutputHelper _output;

    public LeakRateTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Fact]
    public void Corpus_is_large_enough()
    {
        List<CorpusEntry> corpus = LoadCorpus();
        corpus.Count(e => e.Spans.Count > 0).Should().BeGreaterThanOrEqualTo(300);
        corpus.Count(e => e.Spans.Count == 0).Should().BeGreaterThanOrEqualTo(150);
    }

    [Fact]
    public void Leak_rate_meets_the_gates_at_protected()
    {
        List<CorpusEntry> corpus = LoadCorpus();
        var total = new Dictionary<string, int>(StringComparer.Ordinal);
        var caught = new Dictionary<string, int>(StringComparer.Ordinal);
        var misses = new List<string>();
        var falsePositives = new List<string>();
        int clean = 0;

        foreach (CorpusEntry entry in corpus)
        {
            string output = Filter(entry.Text);
            if (entry.Spans.Count == 0)
            {
                clean++;
                if (!string.Equals(output, entry.Text, StringComparison.Ordinal))
                {
                    falsePositives.Add(entry.Text + "  =>  " + output);
                }

                continue;
            }

            foreach (CorpusSpan span in entry.Spans)
            {
                total[span.Category] = total.GetValueOrDefault(span.Category) + 1;
                if (IsHidden(span, output))
                {
                    caught[span.Category] = caught.GetValueOrDefault(span.Category) + 1;
                }
                else
                {
                    misses.Add("[" + span.Category + "] " + span.Value + "  in  " + entry.Text + "  =>  " + output);
                }
            }
        }

        var table = new StringBuilder();
        table.AppendLine("Category  spans  hidden  recall");
        foreach (string category in total.Keys.OrderBy(k => k, StringComparer.Ordinal))
        {
            int n = total[category];
            int c = caught.GetValueOrDefault(category);
            table.AppendLine(string.Format(CultureInfo.InvariantCulture, "{0,-9} {1,5}  {2,6}  {3,5:P1}", category, n, c, (double)c / n));
        }

        double fpRate = (double)falsePositives.Count / clean;
        table.AppendLine(string.Format(CultureInfo.InvariantCulture, "clean strings: {0}, changed: {1}, false-positive rate {2:P1}", clean, falsePositives.Count, fpRate));
        _output.WriteLine(table.ToString());
        _output.WriteLine("MISSES (" + misses.Count + "):");
        foreach (string m in misses)
        {
            _output.WriteLine(m);
        }

        _output.WriteLine("FALSE POSITIVES (" + falsePositives.Count + "):");
        foreach (string f in falsePositives)
        {
            _output.WriteLine(f);
        }

        string report = table + "MISSES:\n" + string.Join("\n", misses) + "\nFALSE POSITIVES:\n" + string.Join("\n", falsePositives);
        string reportPath = Path.Combine(AppContext.BaseDirectory, "leak-rate-report.txt");
        File.WriteAllText(reportPath, report, new UTF8Encoding(false));

        foreach (string category in Gated)
        {
            Recall(total, caught, category).Should().BeGreaterThanOrEqualTo(0.95, "recall of '{0}' (see {1})", category, reportPath);
        }

        foreach (string category in GatedNames)
        {
            Recall(total, caught, category).Should().BeGreaterThanOrEqualTo(0.85, "recall of '{0}' (see {1})", category, reportPath);
        }

        fpRate.Should().BeLessThanOrEqualTo(0.03, "false positives (see {0})", reportPath);
    }

    private static double Recall(Dictionary<string, int> total, Dictionary<string, int> caught, string category) =>
        total.TryGetValue(category, out int n) && n > 0 ? (double)caught.GetValueOrDefault(category) / n : 1.0;

    private static string Filter(string text)
    {
        var filter = new EgressFilter(PrivacyLevel.Protected, new AliasTable());
        var modelText = new ModelText(text, false, DataClass.FreeText);
        filter.Collect(modelText);
        return filter.Render(modelText);
    }

    // A span is hidden when its identifying words are no longer readable in the output.
    private static bool IsHidden(CorpusSpan span, string output)
    {
        string normalizedOutput = TextNormalizer.Normalize(output);
        if (span.Category is "person" or "company" or "project")
        {
            string[] words = Regex.Split(span.Value, @"[\s,.:;()&]+")
                .Where(w => w.Length >= 3 && !NonIdentifying.Contains(w))
                .ToArray();
            if (words.Length == 0)
            {
                words = [span.Value];
            }

            return words.All(w => !ContainsWord(normalizedOutput, TextNormalizer.Normalize(w)));
        }

        string value = TextNormalizer.Normalize(span.Value).Replace(" ", string.Empty, StringComparison.Ordinal);
        return !normalizedOutput.Replace(" ", string.Empty, StringComparison.Ordinal).Contains(value, StringComparison.Ordinal);
    }

    private static bool ContainsWord(string haystack, string word)
    {
        int index = 0;
        while ((index = haystack.IndexOf(word, index, StringComparison.Ordinal)) >= 0)
        {
            bool before = index == 0 || !char.IsLetterOrDigit(haystack[index - 1]);
            int end = index + word.Length;
            bool after = end >= haystack.Length || !char.IsLetterOrDigit(haystack[end]);
            if (before && after)
            {
                return true;
            }

            index++;
        }

        return false;
    }

    private static List<CorpusEntry> LoadCorpus()
    {
        string path = Path.Combine(AppContext.BaseDirectory, "Privacy", "Corpus", "redteam-corpus.json");
        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8));
        var entries = new List<CorpusEntry>();
        foreach (JsonElement e in document.RootElement.GetProperty("entries").EnumerateArray())
        {
            var spans = new List<CorpusSpan>();
            foreach (JsonElement s in e.GetProperty("spans").EnumerateArray())
            {
                spans.Add(new CorpusSpan(s.GetProperty("value").GetString()!, s.GetProperty("category").GetString()!));
            }

            entries.Add(new CorpusEntry(e.GetProperty("text").GetString()!, spans));
        }

        return entries;
    }

    private sealed record CorpusSpan(string Value, string Category);

    private sealed record CorpusEntry(string Text, List<CorpusSpan> Spans);
}
