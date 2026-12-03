// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;
using BIMproxy.Contracts.Privacy;

namespace BIMproxy.Core.Privacy;

/// <summary>
/// Detects personal and identifying data in free texts by patterns (French and English): e-mail addresses, phone numbers,
/// URLs, IBANs, SIREN/SIRET numbers, French social security numbers (NIR), street addresses and postal codes with city.
/// Checksums are validated where they exist. Patterns have bounded quantifiers and a match timeout (no catastrophic
/// backtracking); a timeout makes the result incomplete, and the caller must then treat the whole text as sensitive.
/// </summary>
internal static class PiiDetector
{
    /// <summary>Maximum time spent by one detector on one text.</summary>
    public static readonly TimeSpan MatchTimeout = TimeSpan.FromMilliseconds(500);

    private const RegexOptions Common = RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture;

    private static readonly Detector[] Detectors =
    [
        new(Aliases.Email, Rx(@"(?<![\w.%+-])[A-Za-z0-9._%+-]{1,64}@[A-Za-z0-9](?:[A-Za-z0-9-]{0,62}[A-Za-z0-9])?(?:\.[A-Za-z0-9](?:[A-Za-z0-9-]{0,62}[A-Za-z0-9])?){0,8}\.[A-Za-z]{2,24}(?![\w-])"), null),
        new(Aliases.Text, Rx(@"(?<![\w/])(?:https?://|www\.)[^\s<>""'`]{2,2048}", RegexOptions.IgnoreCase), null),
        new(Aliases.Text, Rx(@"(?<![A-Za-z0-9])[A-Z]{2}[0-9]{2}(?:[ ]?[A-Z0-9]{4}){2,7}(?:[ ]?[A-Z0-9]{1,3})?(?![A-Za-z0-9])", RegexOptions.IgnoreCase), IsValidIban),
        new(Aliases.Person, Rx(@"(?<![0-9A-Za-z])[12][ ]?[0-9]{2}[ ]?(?:0[1-9]|1[0-2]|[2-9][0-9])[ ]?(?:[0-9]{2}|2[ABab])[ ]?[0-9]{3}[ ]?[0-9]{3}[ ]?[0-9]{2}(?![0-9])"), IsValidNir),
        new(Aliases.Company, Rx(@"(?<![0-9])[0-9]{3}[ .]?[0-9]{3}[ .]?[0-9]{3}(?:[ .]?[0-9]{5})?(?![0-9])"), IsValidSirenOrSiret),
        new(Aliases.Phone, Rx(@"(?<![0-9+])(?:(?:\+|00)33[ .-]?(?:\(0\)[ .-]?)?|0)[1-9](?:[ .-]?[0-9]{2}){4}(?![0-9])"), null),
        new(Aliases.Phone, Rx(@"(?<![0-9+])(?:\+|00)(?:[1-9][0-9]{0,2})[ .-]?(?:\([0-9]{1,4}\)[ .-]?)?[0-9]{1,4}(?:[ .-]?[0-9]{2,4}){2,5}(?![0-9])"), null),
        new(Aliases.Phone, Rx(@"(?<![0-9])\(?[2-9][0-9]{2}\)?[ .-][2-9][0-9]{2}[ .-][0-9]{4}(?![0-9])"), null),
        new(Aliases.Phone, Rx(@"(?<![0-9])0[1-9][0-9]{1,3}[ ][0-9]{3,4}[ ]?[0-9]{3,4}(?![0-9])"), null),
        new(Aliases.Address, Rx(@"(?<![\p{L}0-9])[0-9]{1,4}(?:[ ]?(?:bis|ter|quater|[A-D]))?,?[ ]+(?:rue|avenue|av\.|boulevard|bd|place|pl\.|impasse|all[ée]e|chemin|route|rte|quai|cours|square|passage|faubourg|fbg|esplanade|parvis|r[ée]sidence|lotissement|lieu-dit)[ ]+[\p{L}0-9'’.-]{1,40}(?:[ ](?!https?:|www\.)[\p{L}0-9'’.-]{1,40}){0,6}", RegexOptions.IgnoreCase), null),
        new(Aliases.Address, Rx(@"(?<![\p{L}0-9])[0-9]{1,6}[A-Za-z]?[ ]+(?:[\p{L}0-9'.-]{1,30}[ ]+){0,4}(?:street|st\.|avenue|ave\.?|road|rd\.?|boulevard|blvd\.?|lane|ln\.?|drive|dr\.?|court|ct\.?|way|place|terrace|close|crescent|highway|hwy\.?)(?![\p{L}])", RegexOptions.IgnoreCase), null),
        new(Aliases.Address, Rx(@"(?<![0-9])(?:0[1-9]|[1-8][0-9]|9[0-8])[ ]?[0-9]{3}[ ]+\p{Lu}[\p{L}'’-]{1,40}(?:[ -](?!CEDEX)(?:\p{Lu}[\p{L}'’-]{0,40}|sur|sous|en|le|la|les|de|du|des|lès|l[eè]s))?(?:[ -](?!CEDEX)\p{Lu}[\p{L}'’-]{0,40}){0,3}(?:[ ]CEDEX(?:[ ][0-9]{1,2})?)?"), null),
        new(Aliases.Address, Rx(@"(?<![A-Za-z0-9])(?:GIR[ ]?0AA|[A-PR-UWYZ][A-HK-Y]?[0-9][A-Z0-9]?[ ]?[0-9][ABD-HJLNP-UW-Z]{2})(?![A-Za-z0-9])"), null),
        new(Aliases.Address, Rx(@"(?<![\p{L}])\p{Lu}[\p{L}.'-]{1,30}(?:[ ]\p{Lu}[\p{L}.'-]{1,30}){0,3},[ ]?[A-Z]{2}[ ][0-9]{5}(?:-[0-9]{4})?(?![0-9])"), null),
    ];

    /// <summary>Finds personal data spans, ordered by position, non-overlapping (leftmost, then longest).</summary>
    /// <param name="text">The text.</param>
    /// <returns>The spans and whether the scan completed.</returns>
    public static PiiScanResult Find(string text)
    {
        if (text is null)
        {
            throw new ArgumentNullException(nameof(text));
        }

        var candidates = new List<PiiSpan>();
        bool complete = true;
        if (text.Length == 0)
        {
            return new PiiScanResult(candidates, complete);
        }

        foreach (Detector detector in Detectors)
        {
            try
            {
                for (System.Text.RegularExpressions.Match m = detector.Pattern.Match(text); m.Success; m = m.NextMatch())
                {
                    string value = m.Value.TrimEnd('.', ',', ';', ':', ')', ' ');
                    if (value.Length == 0 || (detector.Validate is not null && !detector.Validate(value)))
                    {
                        continue;
                    }

                    candidates.Add(new PiiSpan(m.Index, value.Length, detector.Category));
                }
            }
            catch (RegexMatchTimeoutException)
            {
                complete = false;
            }
        }

        candidates.AddRange(NameDetector.Find(text));
        candidates.Sort(static (a, b) =>
            a.Start != b.Start ? a.Start.CompareTo(b.Start)
            : a.Length != b.Length ? b.Length.CompareTo(a.Length)
            : string.CompareOrdinal(a.Category, b.Category));
        var spans = new List<PiiSpan>(candidates.Count);
        int end = 0;
        foreach (PiiSpan span in candidates)
        {
            if (span.Start >= end)
            {
                spans.Add(span);
                end = span.Start + span.Length;
            }
        }

        return new PiiScanResult(spans, complete);
    }

    /// <summary>IBAN check: length 15..34 and ISO 13616 mod 97 = 1.</summary>
    /// <param name="candidate">Candidate, spaces allowed.</param>
    /// <returns>Whether it is a valid IBAN.</returns>
    public static bool IsValidIban(string candidate)
    {
        string iban = Compact(candidate).ToUpperInvariant();
        if (iban.Length < 15 || iban.Length > 34)
        {
            return false;
        }

        string rearranged = iban.Substring(4) + iban.Substring(0, 4);
        int remainder = 0;
        foreach (char c in rearranged)
        {
            if (c is >= '0' and <= '9')
            {
                remainder = ((remainder * 10) + (c - '0')) % 97;
            }
            else if (c is >= 'A' and <= 'Z')
            {
                int value = c - 'A' + 10;
                remainder = ((remainder * 100) + value) % 97;
            }
            else
            {
                return false;
            }
        }

        return remainder == 1;
    }

    /// <summary>SIREN (9 digits) or SIRET (14 digits) Luhn check, including the La Poste SIRET exception.</summary>
    /// <param name="candidate">Candidate, spaces or dots allowed.</param>
    /// <returns>Whether it is valid.</returns>
    public static bool IsValidSirenOrSiret(string candidate)
    {
        string digits = Compact(candidate).Replace(".", string.Empty);
        if (digits.Length is not (9 or 14) || AllSame(digits))
        {
            return false;
        }

        if (digits.Length == 14 && digits.StartsWith("356000000", StringComparison.Ordinal))
        {
            int sum = 0;
            foreach (char c in digits)
            {
                sum += c - '0';
            }

            return sum % 5 == 0;
        }

        return Luhn(digits);
    }

    /// <summary>French NIR check: key = 97 - (number mod 97), Corsica 2A → 19, 2B → 18.</summary>
    /// <param name="candidate">Candidate (13 characters + 2-digit key), spaces allowed.</param>
    /// <returns>Whether it is valid.</returns>
    public static bool IsValidNir(string candidate)
    {
        string nir = Compact(candidate).ToUpperInvariant();
        if (nir.Length != 15)
        {
            return false;
        }

        string body = nir.Substring(0, 13).Replace("2A", "19").Replace("2B", "18");
        if (!ulong.TryParse(body, out ulong number) || !int.TryParse(nir.Substring(13), out int key))
        {
            return false;
        }

        return key == 97 - (int)(number % 97);
    }

    /// <summary>Luhn checksum over decimal digits.</summary>
    /// <param name="digits">Digits only.</param>
    /// <returns>Whether the checksum is valid.</returns>
    public static bool Luhn(string digits)
    {
        int sum = 0;
        bool doubleIt = false;
        for (int i = digits.Length - 1; i >= 0; i--)
        {
            int d = digits[i] - '0';
            if (d is < 0 or > 9)
            {
                return false;
            }

            if (doubleIt)
            {
                d *= 2;
                if (d > 9)
                {
                    d -= 9;
                }
            }

            sum += d;
            doubleIt = !doubleIt;
        }

        return sum % 10 == 0;
    }

    private static string Compact(string value)
    {
        var builder = new StringBuilder(value.Length);
        foreach (char c in value)
        {
            if (c != ' ')
            {
                builder.Append(c);
            }
        }

        return builder.ToString();
    }

    private static bool AllSame(string digits)
    {
        for (int i = 1; i < digits.Length; i++)
        {
            if (digits[i] != digits[0])
            {
                return false;
            }
        }

        return true;
    }

    private static Regex Rx(string pattern, RegexOptions extra = RegexOptions.None) =>
        new(pattern, Common | extra, MatchTimeout);

    private sealed record Detector(string Category, Regex Pattern, Func<string, bool>? Validate);
}

/// <summary>A personal data span in a text.</summary>
/// <param name="Start">Start index.</param>
/// <param name="Length">Length.</param>
/// <param name="Category">Alias category (see <c>Aliases</c>).</param>
internal readonly record struct PiiSpan(int Start, int Length, string Category);

/// <summary>Result of a personal data scan.</summary>
/// <param name="Spans">Spans found, ordered and non-overlapping.</param>
/// <param name="IsComplete">False when a detector timed out: treat the whole text as sensitive.</param>
internal sealed record PiiScanResult(IReadOnlyList<PiiSpan> Spans, bool IsComplete);
