// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using System.Linq;
using System.Text;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Core.Privacy;

namespace BIMproxy.Core.Tests.Privacy;

public sealed class PiiDetectorTests
{
    private static string[] Found(string text, string category)
    {
        PiiScanResult result = PiiDetector.Find(text);
        result.IsComplete.Should().BeTrue();
        return result.Spans.Where(s => s.Category == category).Select(s => text.Substring(s.Start, s.Length)).ToArray();
    }

    [Theory]
    [InlineData("Contact : jean.canari@example.fr pour la visite", "jean.canari@example.fr")]
    [InlineData("Send it to j_doe+site@sub.example.co.uk.", "j_doe+site@sub.example.co.uk")]
    public void Finds_email_addresses(string text, string expected) =>
        Found(text, Aliases.Email).Should().Equal(expected);

    [Theory]
    [InlineData("Wall@level 2")]
    [InlineData("ratio 1@2.5")]
    [InlineData("user@localhost")]
    public void Ignores_non_email_at_signs(string text) =>
        Found(text, Aliases.Email).Should().BeEmpty();

    [Theory]
    [InlineData("Tél. 06 12 34 56 78 (portable)", "06 12 34 56 78")]
    [InlineData("Appeler le 01.23.45.67.89", "01.23.45.67.89")]
    [InlineData("Phone +33 6 12 34 56 78 now", "+33 6 12 34 56 78")]
    [InlineData("Office (415) 555-0132", "(415) 555-0132")]
    [InlineData("Call +44 20 7946 0958 today", "+44 20 7946 0958")]
    [InlineData("Ring 020 7946 0958", "020 7946 0958")]
    public void Finds_phone_numbers(string text, string expected) =>
        Found(text, Aliases.Phone).Should().Equal(expected);

    [Theory]
    [InlineData("Level 2 at 12.50 m, grid 1-A")]
    [InlineData("Dimensions 2400 x 1200 x 18 mm")]
    [InlineData("Element 1234567 and 7654321")]
    public void Ignores_technical_numbers_as_phones(string text) =>
        Found(text, Aliases.Phone).Should().BeEmpty();

    [Theory]
    [InlineData("See https://intranet.example.com/projects/42?x=1 for details", "https://intranet.example.com/projects/42?x=1")]
    [InlineData("Voir www.exemple.fr/plans.", "www.exemple.fr/plans")]
    public void Finds_urls(string text, string expected) =>
        Found(text, Aliases.Text).Should().Contain(expected);

    [Theory]
    [InlineData("IBAN FR76 3000 6000 0112 3456 7890 189 merci", "FR76 3000 6000 0112 3456 7890 189")]
    [InlineData("IBAN: GB82WEST12345698765432", "GB82WEST12345698765432")]
    public void Finds_valid_ibans(string text, string expected) =>
        Found(text, Aliases.Text).Should().Contain(expected);

    [Fact]
    public void Rejects_iban_with_wrong_checksum()
    {
        PiiDetector.IsValidIban("FR76 3000 6000 0112 3456 7890 188").Should().BeFalse();
        Found("IBAN FR76 3000 6000 0112 3456 7890 188", Aliases.Text).Should().BeEmpty();
    }

    [Theory]
    [InlineData("SIREN 732 829 320 (exemple)", "732 829 320")]
    [InlineData("SIRET 73282932000074", "73282932000074")]
    [InlineData("La Poste 35600000000001", "35600000000001")]
    public void Finds_valid_siren_and_siret(string text, string expected) =>
        Found(text, Aliases.Company).Should().Equal(expected);

    [Theory]
    [InlineData("SIREN 732 829 321")]
    [InlineData("000000000")]
    [InlineData("Id 123456789 wrong key")]
    public void Rejects_invalid_siren(string text) =>
        Found(text, Aliases.Company).Should().BeEmpty();

    [Theory]
    [InlineData("NIR 1 85 05 78 006 084 91", "1 85 05 78 006 084 91")]
    [InlineData("Numéro 285072A00100156", "285072A00100156")]
    public void Finds_valid_french_social_security_numbers(string text, string expected) =>
        Found(text, Aliases.Person).Should().Equal(expected);

    [Fact]
    public void Rejects_social_security_number_with_wrong_key() =>
        Found("NIR 1 85 05 78 006 084 92", Aliases.Person).Should().BeEmpty();

    [Theory]
    [InlineData("Chantier au 1 rue du Canari 75001 Paris", "1 rue du Canari 75001 Paris")]
    [InlineData("Livraison 12 bis avenue de la République, Lyon", "12 bis avenue de la République")]
    [InlineData("Site: 221B Baker Street, London", "221B Baker Street")]
    [InlineData("Office at 1600 Pennsylvania Avenue NW", "1600 Pennsylvania Avenue")]
    public void Finds_street_addresses(string text, string expected) =>
        Found(text, Aliases.Address).Should().Contain(s => s.StartsWith(expected, System.StringComparison.Ordinal));

    [Theory]
    [InlineData("Bureau 69003 Lyon", "69003 Lyon")]
    [InlineData("Ville : 13001 Marseille CEDEX 01", "13001 Marseille CEDEX 01")]
    [InlineData("Postcode SW1A 1AA", "SW1A 1AA")]
    [InlineData("Springfield, IL 62704", "Springfield, IL 62704")]
    public void Finds_postal_codes_with_city(string text, string expected) =>
        Found(text, Aliases.Address).Should().Contain(expected);

    [Theory]
    [InlineData("Level 3 rue")]
    [InlineData("Wall type 200 mm concrete")]
    [InlineData("Room 101 and room 102")]
    public void Ignores_non_addresses(string text) =>
        Found(text, Aliases.Address).Should().BeEmpty();

    [Fact]
    public void Spans_are_ordered_and_never_overlap()
    {
        const string text = "jean@example.fr 06 12 34 56 78 1 rue du Canari 75001 Paris https://x.example.com";
        PiiScanResult result = PiiDetector.Find(text);

        result.Spans.Should().HaveCountGreaterThanOrEqualTo(4);
        for (int i = 1; i < result.Spans.Count; i++)
        {
            result.Spans[i].Start.Should().BeGreaterThanOrEqualTo(result.Spans[i - 1].Start + result.Spans[i - 1].Length);
        }
    }

    [Theory]
    [InlineData('a')]
    [InlineData('1')]
    [InlineData('@')]
    [InlineData(' ')]
    [InlineData('.')]
    public void Hundred_kilobyte_hostile_inputs_finish_quickly(char filler)
    {
        var builder = new StringBuilder();
        while (builder.Length < 100_000)
        {
            builder.Append(filler, 50).Append(filler == ' ' ? "1 " : " 1 rue ").Append("a@b.");
        }

        var watch = Stopwatch.StartNew();
        PiiScanResult result = PiiDetector.Find(builder.ToString());
        watch.Stop();

        // Either complete, or a detector timed out (IsComplete false) and the caller treats the text as sensitive.
        _ = result.IsComplete;
        watch.Elapsed.TotalSeconds.Should().BeLessThan(15);
    }
}
