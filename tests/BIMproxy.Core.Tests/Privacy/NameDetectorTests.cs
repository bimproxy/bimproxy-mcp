// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Linq;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Core.Privacy;

namespace BIMproxy.Core.Tests.Privacy;

public sealed class NameDetectorTests
{
    private static string[] Found(string text, string category) =>
        PiiDetector.Find(text).Spans.Where(s => s.Category == category).Select(s => text.Substring(s.Start, s.Length)).ToArray();

    [Theory]
    [InlineData("Voir avec SARL Durand Bâtiment demain", "SARL Durand Bâtiment")]
    [InlineData("Fourni par Atlas Structures GmbH", "Atlas Structures GmbH")]
    [InlineData("Contractor Pemberton Group Ltd", "Pemberton Group Ltd")]
    [InlineData("Façade Moreau BV", "Moreau BV")]
    [InlineData("Dupuis & Fils SAS, 12 rue des Lilas", "Dupuis & Fils SAS")]
    [InlineData("Entreprise S.A.R.L Delmas Construction", "S.A.R.L Delmas Construction")]
    [InlineData("Supplier: Harper Interiors LLP", "Harper Interiors LLP")]
    public void Finds_companies_by_legal_form(string text, string expected) =>
        Found(text, Aliases.Company).Should().Equal(expected);

    [Theory]
    [InlineData("Bureau M. Dupont", "Dupont")]
    [InlineData("Appartement Mme Martin Durand", "Martin Durand")]
    [InlineData("Dr Jean Martin", "Jean Martin")]
    [InlineData("RDV avec Mr Whitaker", "Whitaker")]
    [InlineData("Mrs Perrin - 12/03", "Perrin")]
    public void Finds_people_after_an_honorific(string text, string expected) =>
        Found(text, Aliases.Person).Should().Equal(expected);

    [Theory]
    [InlineData("Plan validé par Jean Martin", "Jean Martin")]
    [InlineData("Approved by MARTIN Jean", "MARTIN Jean")]
    [InlineData("Salle Anne-Sophie Girard", "Anne-Sophie Girard")]
    [InlineData("Dessiné par Pierre Hughes", "Pierre Hughes")]
    [InlineData("Checked by Karen Vidal.", "Karen Vidal")]
    public void Finds_first_name_and_surname(string text, string expected) =>
        Found(text, Aliases.Person).Should().Equal(expected);

    [Theory]
    [InlineData("responsable : Walker", "Walker")]
    [InlineData("architecte: Lindqvist", "Lindqvist")]
    [InlineData("chef de projet Emma Brunet", "Emma Brunet")]
    [InlineData("Note de la part de: Ilyana Rousseau", "Ilyana Rousseau")]
    [InlineData("maître d'ouvrage Laurent Faure (MOA)", "Laurent Faure")]
    [InlineData("MOE : Girard", "Girard")]
    public void Finds_people_after_a_context_word(string text, string expected) =>
        Found(text, Aliases.Person).Should().Equal(expected);

    [Theory]
    [InlineData("Plan par Jean Pierre Martin", "Jean Pierre Martin")]
    [InlineData("Bureau Marie Claire Dubois", "Marie Claire Dubois")]
    [InlineData("Checked by John Paul Smith", "John Paul Smith")]
    [InlineData("Bureau MR SMITH", "SMITH")]
    [InlineData("Bureau MME DUPONT", "DUPONT")]
    [InlineData("Bureau Monsieur Girard", "Girard")]
    [InlineData("Bureau Maître Garnier", "Garnier")]
    [InlineData("Bureau Frau Lindqvist", "Lindqvist")]
    [InlineData("Contact Dr., Walker", "Walker")]
    public void Finds_chained_first_names_and_any_case_honorifics(string text, string expected) =>
        Found(text, Aliases.Person).Should().Equal(expected);

    [Theory]
    [InlineData("Pierre Bleue")]
    [InlineData("Olive Green")]
    [InlineData("Rose Gold")]
    [InlineData("Pearl White")]
    [InlineData("by Others")]
    [InlineData("Limited Access")]
    [InlineData("Provided by Owner")]
    [InlineData("Niveau 1")]
    [InlineData("Basic Wall: Generic - 200mm")]
    [InlineData("Hall Nord")]
    [InlineData("Salle de réunion Est")]
    [InlineData("Plan par Niveau")]
    [InlineData("Vue par Défaut")]
    [InlineData("Created by Autodesk Revit")]
    [InlineData("Client Name")]
    [InlineData("Pierre de taille")]
    [InlineData("Marine grade steel")]
    [InlineData("Rose window")]
    [InlineData("Will be confirmed")]
    [InlineData("Escalier Type 1")]
    [InlineData("Level 2 - Floor Plan")]
    [InlineData("Façade Sud - Coupe AA")]
    [InlineData("Structural Columns")]
    [InlineData("Door Schedule")]
    [InlineData("Plan de Calepinage Sol")]
    [InlineData("Dean Street Level")]
    public void Leaves_architecture_vocabulary_alone(string text)
    {
        PiiScanResult result = PiiDetector.Find(text);
        result.IsComplete.Should().BeTrue();
        result.Spans.Should().BeEmpty();
    }

    [Fact]
    public void A_first_name_that_is_a_common_word_never_matches_alone()
    {
        Found("Rose", Aliases.Person).Should().BeEmpty();
        Found("Pierre", Aliases.Person).Should().BeEmpty();
        Found("Marine", Aliases.Person).Should().BeEmpty();
        Found("Grant", Aliases.Person).Should().BeEmpty();
    }

    [Fact]
    public void Alias_tokens_are_not_names()
    {
        PiiDetector.Find("Plan par PERSON_1 et COMPANY_2").Spans.Should().BeEmpty();
    }

    [Theory]
    [InlineData("Dupont SARL", Aliases.Company)]
    [InlineData("Jean Martin", Aliases.Person)]
    [InlineData("Atelier", Aliases.Person)]
    public void Party_names_are_classified(string name, string category) =>
        PartyNameClassifier.CategoryOf(name).Should().Be(category);

    [Fact]
    public void The_filter_replaces_a_detected_name_everywhere_in_the_response()
    {
        var filter = new EgressFilter(PrivacyLevel.Protected, new AliasTable());
        var first = new BIMproxy.Contracts.Model.ModelText("Plan validé par Jean Martin", false, DataClass.FreeText);
        var second = new BIMproxy.Contracts.Model.ModelText("Note de Jean Martin", false, DataClass.FreeText);
        filter.Collect(first);
        filter.Collect(second);

        filter.Render(first).Should().NotContain("Martin");
        filter.Render(second).Should().NotContain("Martin");
    }

    [Fact]
    public void Long_texts_are_scanned_in_linear_time()
    {
        string text = string.Join(" ", Enumerable.Repeat("Jean Martin SARL Durand par M.", 3000));
        var watch = System.Diagnostics.Stopwatch.StartNew();
        PiiDetector.Find(text).IsComplete.Should().BeTrue();
        watch.Elapsed.Should().BeLessThan(System.TimeSpan.FromSeconds(5));
    }
}
