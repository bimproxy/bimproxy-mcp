// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Naming;

namespace BIMproxy.Core.Tests;

public sealed class NameResolverTests
{
    private static NameResolver<string> CreateSampleResolver() => new(
    [
        new NameEntry<string>("walls", "OST_Walls", new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["current"] = "Walls",
            ["en"] = "Walls",
            ["fr"] = "Murs",
        }),
        new NameEntry<string>("windows", "OST_Windows", new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["en"] = "Windows",
            ["fr"] = "Fenêtres",
        }),
        new NameEntry<string>("lighting", "OST_LightingFixtures", new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["en"] = "Lighting Fixtures",
            ["fr"] = "Luminaires et éclairage",
        }),
        new NameEntry<string>("structural", "OST_StructuralFraming", new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["en"] = "Structural Framing",
            ["fr"] = "Ossature",
        }),
        new NameEntry<string>("doors", "OST_Doors", new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["en"] = "Doors",
            ["fr"] = "Portes",
        }),
        new NameEntry<string>("floors", "OST_Floors", new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["en"] = "Floors",
            ["fr"] = "Sols",
        }),
        new NameEntry<string>("comments_a", "ALL_MODEL_INSTANCE_COMMENTS", new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["en"] = "Comments",
            ["fr"] = "Commentaires",
        }),
        new NameEntry<string>("comments_b", "ALL_MODEL_TYPE_COMMENTS", new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["en"] = "Comments",
            ["fr"] = "Commentaires",
        }),
    ]);

    [Fact]
    public void Resolves_by_exact_id_and_case_insensitive_id()
    {
        NameResolver<string> resolver = CreateSampleResolver();

        resolver.Resolve("OST_Walls").Should().BeOfType<ResolvedName<string>>()
            .Which.Entry.Id.Should().Be("OST_Walls");

        resolver.Resolve("  ost_walls  ").Should().BeOfType<ResolvedName<string>>()
            .Which.Entry.Id.Should().Be("OST_Walls");
    }

    [Fact]
    public void Exact_id_wins_over_matching_label_of_another_entry()
    {
        var resolver = new NameResolver<string>(
        [
            new NameEntry<string>("a", "Walls", new Dictionary<string, string>(StringComparer.Ordinal) { ["en"] = "Other" }),
            new NameEntry<string>("b", "OST_Walls", new Dictionary<string, string>(StringComparer.Ordinal) { ["en"] = "Walls" }),
        ]);

        resolver.Resolve("Walls").Should().BeOfType<ResolvedName<string>>()
            .Which.Entry.Key.Should().Be("a");
    }

    [Theory]
    [InlineData("Walls", "OST_Walls")]
    [InlineData("WALLS", "OST_Walls")]
    [InlineData("  walls ", "OST_Walls")]
    [InlineData("Murs", "OST_Walls")]
    [InlineData("murs", "OST_Walls")]
    [InlineData("MURS", "OST_Walls")]
    public void Resolves_by_english_and_french_labels_case_insensitively(string input, string expectedId)
    {
        NameResolver<string> resolver = CreateSampleResolver();

        resolver.Resolve(input).Should().BeOfType<ResolvedName<string>>()
            .Which.Entry.Id.Should().Be(expectedId);
    }

    [Theory]
    [InlineData("Fenêtres", "OST_Windows")]
    [InlineData("Fenetres", "OST_Windows")]
    [InlineData("FENETRES", "OST_Windows")]
    [InlineData("Luminaires et éclairage", "OST_LightingFixtures")]
    [InlineData("luminaires   et   eclairage", "OST_LightingFixtures")]
    public void Resolves_french_labels_with_and_without_accents(string input, string expectedId)
    {
        NameResolver<string> resolver = CreateSampleResolver();

        resolver.Resolve(input).Should().BeOfType<ResolvedName<string>>()
            .Which.Entry.Id.Should().Be(expectedId);
    }

    [Fact]
    public void Same_label_across_languages_on_single_entry_is_not_ambiguous()
    {
        var resolver = new NameResolver<string>(
        [
            new NameEntry<string>("walls", "OST_Walls", new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["current"] = "Walls",
                ["en"] = "Walls",
                ["fr"] = "Murs",
            }),
        ]);

        resolver.Resolve("Walls").Should().BeOfType<ResolvedName<string>>()
            .Which.Entry.Id.Should().Be("OST_Walls");
    }

    [Theory]
    [InlineData("Comments")]
    [InlineData("commentaires")]
    public void Reports_ambiguity_with_sorted_candidates(string input)
    {
        NameResolver<string> resolver = CreateSampleResolver();

        AmbiguousName<string> ambiguous = resolver.Resolve(input).Should().BeOfType<AmbiguousName<string>>().Subject;
        ambiguous.Candidates.Select(c => c.Id).Should().Equal("ALL_MODEL_INSTANCE_COMMENTS", "ALL_MODEL_TYPE_COMMENTS");
    }

    [Fact]
    public void Reports_not_found_with_five_closest_suggestions_by_edit_distance()
    {
        NameResolver<string> resolver = CreateSampleResolver();

        NameNotFound<string> notFound = resolver.Resolve("Walz").Should().BeOfType<NameNotFound<string>>().Subject;

        notFound.Suggestions.Should().HaveCount(5);
        notFound.Suggestions[0].Id.Should().Be("OST_Walls");
    }

    [Fact]
    public void Reports_not_found_with_french_typo_ranked_first()
    {
        NameResolver<string> resolver = CreateSampleResolver();

        NameNotFound<string> notFound = resolver.Resolve("fenetre").Should().BeOfType<NameNotFound<string>>().Subject;

        notFound.Suggestions.Should().HaveCount(5);
        notFound.Suggestions[0].Id.Should().Be("OST_Windows");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Empty_or_whitespace_input_returns_not_found_with_no_suggestions(string? input)
    {
        NameResolver<string> resolver = CreateSampleResolver();

        NameNotFound<string> notFound = resolver.Resolve(input).Should().BeOfType<NameNotFound<string>>().Subject;
        notFound.Suggestions.Should().BeEmpty();
    }

    [Fact]
    public void UnwrapOrThrow_maps_ambiguous_to_ambiguous_name_error_with_technical_candidates()
    {
        NameResolver<string> resolver = CreateSampleResolver();
        NameResolution<string> resolution = resolver.Resolve("Comments");

        Action act = () => NameResolutionErrors.UnwrapOrThrow(resolution, "Comments", "parameter", "en");

        BimproxyException ex = act.Should().Throw<BimproxyException>().Which;
        ex.Code.Should().Be(ErrorCodes.AmbiguousName);
        ex.Details.Should().NotBeNull();
        ex.Details!["input"].Class.Should().Be(DataClass.Technical);
        ex.Details["candidates"].Class.Should().Be(DataClass.Technical);
        ex.Details["candidates"].Value.Should().Contain("ALL_MODEL_INSTANCE_COMMENTS").And.Contain("ALL_MODEL_TYPE_COMMENTS");
    }

    [Fact]
    public void UnwrapOrThrow_maps_not_found_to_invalid_arguments_with_technical_suggestions()
    {
        NameResolver<string> resolver = CreateSampleResolver();
        NameResolution<string> resolution = resolver.Resolve("Wals");

        Action act = () => NameResolutionErrors.UnwrapOrThrow(resolution, "Wals", "category", "en");

        BimproxyException ex = act.Should().Throw<BimproxyException>().Which;
        ex.Code.Should().Be(ErrorCodes.InvalidArguments);
        ex.Details.Should().NotBeNull();
        ex.Details!["input"].Class.Should().Be(DataClass.Technical);
        ex.Details["suggestions"].Class.Should().Be(DataClass.Technical);
        ex.Details["suggestions"].Value.Should().Contain("OST_Walls (Walls)");
    }

    [Fact]
    public void Normalizer_strips_accents_folds_ligatures_and_collapses_spaces()
    {
        NameNormalizer.Normalize("  Gros   œuvre  d'étage ").Should().Be("GROS OEUVRE D'ETAGE");
        NameNormalizer.EditDistance("WALLS", "WALS").Should().Be(1);
        NameNormalizer.EditDistance("MURS", "MURS").Should().Be(0);
    }

    [Fact]
    public void Duplicate_ids_in_constructor_are_rejected()
    {
        Action act = () => _ = new NameResolver<string>(
        [
            new NameEntry<string>("a", "OST_Walls", new Dictionary<string, string>()),
            new NameEntry<string>("b", "OST_Walls", new Dictionary<string, string>()),
        ]);

        act.Should().Throw<ArgumentException>();
    }
}
