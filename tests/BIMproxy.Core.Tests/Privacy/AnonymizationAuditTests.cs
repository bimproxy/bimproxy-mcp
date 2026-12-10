// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools.Elements;
using BIMproxy.Contracts.Tools.Families;
using BIMproxy.Contracts.Tools.Materials;
using BIMproxy.Contracts.Tools.Parameters;
using BIMproxy.Core.Content;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Privacy;
using BIMproxy.Core.Query;
using Microsoft.Extensions.Logging.Abstractions;

namespace BIMproxy.Core.Tests.Privacy;

/// <summary>Regression tests of the anonymization audit (docs/adr/0016-anonymization.md).</summary>
public sealed class AnonymizationAuditTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "bimproxy-audit-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_folder))
        {
            Directory.Delete(_folder, recursive: true);
        }
    }

    // The length limit is applied after anonymization.
    [Fact]
    public void An_email_split_by_the_length_limit_is_masked_before_the_cut()
    {
        var factory = new ModelTextFactory(new BimproxyLimits { MaxModelTextLength = 20 });
        var filter = new EgressFilter(PrivacyLevel.Protected, new AliasTable());
        ModelText text = factory.Create("Contact: jean.canari@example.fr thanks", DataClass.Technical);

        filter.Collect(text);
        string rendered = filter.Render(text);

        rendered.Should().NotContain("jean").And.NotContain("canari").And.NotContain("example");
        rendered.Should().StartWith("Contact: EMAIL_1").And.EndWith(ModelText.TruncationMarker);
    }

    // A value that already has an alias always gets that same alias, whichever path filters it.
    [Fact]
    public void A_known_project_name_found_in_free_text_gets_the_same_alias_as_the_project_identity()
    {
        var filter = new EgressFilter(PrivacyLevel.Protected, new AliasTable());
        string identity = filter.Render(new ModelText("Canary Tower", false, DataClass.ProjectIdentity));

        string filtered = filter.FilterFreeText("Project: Canary Tower, 3 levels");

        identity.Should().Be("PROJECT_1");
        filtered.Should().Be("Project: PROJECT_1, 3 levels");
    }

    [Fact]
    public void A_text_already_filtered_by_its_producer_is_written_as_it_is_and_its_aliases_are_not_aliased_again()
    {
        var filter = new EgressFilter(PrivacyLevel.Protected, new AliasTable());
        _ = filter.Render(new ModelText("Canary Tower", false, DataClass.ProjectIdentity));
        string once = filter.FilterFreeText("Canary Tower");
        var text = new ModelText(once, false, DataClass.Technical, null, 0, isFiltered: true);

        filter.Collect(text);
        string rendered = filter.Render(text);

        once.Should().Be("PROJECT_1");
        rendered.Should().Be("PROJECT_1");
        rendered.Should().NotContain("TEXT_");
    }

    [Fact]
    public void A_known_term_split_by_the_length_limit_is_replaced_before_the_cut()
    {
        var table = new AliasTable();
        _ = table.GetOrAdd("Canary Tower", Aliases.Project);
        var factory = new ModelTextFactory(new BimproxyLimits { MaxModelTextLength = 12 });
        var filter = new EgressFilter(PrivacyLevel.Protected, table);

        string rendered = filter.Render(factory.Create("Site Canary Tower, north", DataClass.Technical));

        rendered.Should().NotContain("Canary").And.NotContain("Tower");
        rendered.Should().StartWith("Site PROJECT");
    }

    [Fact]
    public void Texts_within_the_limit_are_not_marked_truncated()
    {
        var factory = new ModelTextFactory(new BimproxyLimits { MaxModelTextLength = 50 });
        var filter = new EgressFilter(PrivacyLevel.Protected, new AliasTable());

        filter.Render(factory.Create("short text", DataClass.Technical)).Should().Be("short text");
    }

    // Errors go through the same filter as technical text, and local paths are masked.
    [Fact]
    public void Error_messages_and_hints_are_filtered_for_personal_data_and_local_paths()
    {
        var filter = new EgressFilter(PrivacyLevel.Protected, new AliasTable());
        var error = new ToolError(
            ErrorCodes.InvalidArguments,
            @"Cannot open C:\Users\jean.canari\Projects\Tower.rvt (owner jean.canari@example.fr)",
            @"Check //server and \\fileserver\share\Tower.rvt or D:/x/y.rvt then retry",
            null,
            "c1");

        string json = filter.Error(error).Content[0].Text!;

        json.Should().NotContain("jean").And.NotContain("example.fr").And.NotContain("Tower.rvt")
            .And.NotContain("fileserver").And.NotContain("Projects");
        json.Should().Contain("[MASKED:FilePath:");
        json.Should().Contain("Cannot open").And.Contain("then retry");
    }

    [Fact]
    public void Error_text_is_untouched_in_open_level()
    {
        var filter = new EgressFilter(PrivacyLevel.Open, new AliasTable());
        string json = filter.Error(new ToolError(ErrorCodes.InvalidArguments, @"C:\x\y.rvt", null, null, "c1")).Content[0].Text!;

        json.Should().Contain(@"C:\\x\\y.rvt");
    }

    // Whitespace-only values never throw.
    [Theory]
    [InlineData(DataClass.ProjectIdentity)]
    [InlineData(DataClass.Person)]
    [InlineData(DataClass.Location)]
    [InlineData(DataClass.FilePath)]
    [InlineData(DataClass.FreeText)]
    [InlineData(DataClass.Technical)]
    public void Whitespace_only_values_never_throw_in_collect_or_render(DataClass dataClass)
    {
        foreach (PrivacyLevel level in new[] { PrivacyLevel.Protected, PrivacyLevel.Strict, PrivacyLevel.Open })
        {
            var filter = new EgressFilter(level, new AliasTable());
            var text = new ModelText("   \t ", false, dataClass);

            Action act = () =>
            {
                filter.Collect(text);
                _ = filter.Render(text);
            };

            act.Should().NotThrow();
        }

        string identity = new EgressFilter(PrivacyLevel.Protected, new AliasTable()).Render(new ModelText(" ", false, DataClass.ProjectIdentity));
        identity.Should().StartWith("[MASKED:");
    }

    // Normalization.
    [Theory]
    [InlineData("Acme\u00A0Corp", "ACME CORP")]
    [InlineData("Ac\u200Bme\u00ADCorp", "ACMECORP")]
    [InlineData("Acme\u2011Corp\u2013X\u2212Y", "ACME-CORP-X-Y")]
    [InlineData("O\u2019Brien \u2018x\u2019", "O'BRIEN 'X'")]
    [InlineData("\uFF21\uFF43\uFF4D\uFF45 \uFF11\uFF12", "ACME 12")]
    [InlineData("Łódź Øre Straße Æble Đà Œuvre", "LODZ ORE STRASSE AEBLE DA OEUVRE")]
    [InlineData("ŁØßÆĐ", "LOSSAED")]
    [InlineData("\uFB01x", "FIX")]
    public void Normalization_folds_presentation_variants(string input, string expected)
    {
        TextNormalizer.Normalize(input).Should().Be(expected);
    }

    [Fact]
    public void Folded_variants_match_a_sensitive_term_and_map_back_to_the_original_text()
    {
        MultiTermMatcher matcher = MultiTermMatcher.Build(
        [
            new("Łukasz O'Brien", "PERSON_1"),
            new("Acme Corp", "COMPANY_1"),
            new("Straße 5", "ADDRESS_1"),
        ]);

        matcher.Replace("by LUKASZ O\u2019BRIEN.").Should().Be("by PERSON_1.");
        matcher.Replace("Acme\u00A0Corp and Ａｃｍｅ Ｃｏｒｐ").Should().Be("COMPANY_1 and COMPANY_1");
        matcher.Replace("Strasse 5").Should().Be("ADDRESS_1");
        matcher.Replace("Acm\u200Be Corp").Should().Be("COMPANY_1");
    }

    [Fact]
    public void A_supplementary_character_is_kept_whole_when_mapped_back()
    {
        MultiTermMatcher matcher = MultiTermMatcher.Build([new("Acme", "COMPANY_1")]);

        // Mathematical bold capital letters (supplementary plane) fold to ASCII under compatibility normalization.
        matcher.Replace("\U0001D400\U0001D41C\U0001D426\U0001D41E!").Should().Be("COMPANY_1!");
        matcher.Replace("\U0001F600 Acme \U0001F600").Should().Be("\U0001F600 COMPANY_1 \U0001F600");
    }

    // Query oracle.
    [Theory]
    [InlineData(QueryOperators.Contains)]
    [InlineData(QueryOperators.StartsWith)]
    [InlineData("endsWith")]
    public void Substring_filters_are_refused_in_strict(string op)
    {
        QueryElementsRequest request = new()
        {
            ParameterFilters = [new ParameterFilterSpec { Parameter = "Comments", Op = op, Value = JsonSerializer.SerializeToElement("a") }],
        };

        Action act = () => QueryAliasRehydrator.Rehydrate(request, PrivacyLevel.Strict, new AliasTable());

        BimproxyException ex = act.Should().Throw<BimproxyException>().Which;
        ex.Code.Should().Be(ErrorCodes.InvalidArguments);
        ex.Hint.Should().NotBeNullOrEmpty();
    }

    [Theory]
    [InlineData(PrivacyLevel.Protected)]
    [InlineData(PrivacyLevel.Open)]
    public void Substring_filters_stay_available_outside_strict(PrivacyLevel level)
    {
        QueryElementsRequest request = new()
        {
            ParameterFilters = [new ParameterFilterSpec { Parameter = "Comments", Op = QueryOperators.Contains, Value = JsonSerializer.SerializeToElement("a") }],
        };

        QueryAliasRehydrator.Rehydrate(request, level, new AliasTable()).Should().BeSameAs(request);
    }

    [Fact]
    public void Strict_still_allows_equality_filters()
    {
        QueryElementsRequest request = new()
        {
            ParameterFilters = [new ParameterFilterSpec { Parameter = "Mark", Op = QueryOperators.Eq, Value = JsonSerializer.SerializeToElement("A1") }],
        };

        QueryAliasRehydrator.Rehydrate(request, PrivacyLevel.Strict, new AliasTable()).Should().BeSameAs(request);
    }

    // The query rehydrator behaves like the write one (escape, Open).
    [Fact]
    public void Query_rehydration_supports_the_escape_and_ignores_names_that_only_look_like_aliases()
    {
        var table = new AliasTable();
        _ = table.GetOrAdd("Canary Tower", Aliases.Project);
        var request = new QueryElementsRequest { FamilyName = @"\PROJECT_1", TypeName = "LEVEL_1 PROJECT_1" };

        QueryElementsRequest real = QueryAliasRehydrator.Rehydrate(request, PrivacyLevel.Protected, table);

        real.FamilyName.Should().Be("PROJECT_1");
        real.TypeName.Should().Be("LEVEL_1 Canary Tower");
    }

    [Fact]
    public void Query_rehydration_is_a_no_op_in_open()
    {
        var table = new AliasTable();
        _ = table.GetOrAdd("Canary Tower", Aliases.Project);
        var request = new QueryElementsRequest { FamilyName = "PROJECT_1" };

        QueryAliasRehydrator.Rehydrate(request, PrivacyLevel.Open, table).Should().BeSameAs(request);
    }

    // Read filters that carry names shown by BIMproxy are rehydrated.
    [Fact]
    public void Read_filters_with_names_are_marked_for_alias_rehydration()
    {
        var table = new AliasTable();
        string family = table.GetOrAdd("Canary Wall Family", Aliases.Text);
        var egress = new EgressFilter(PrivacyLevel.Protected, table);

        ListTypesRequest types = AliasRehydrator.Rehydrate(new ListTypesRequest { FamilyName = family }, ContractsJsonContext.Default.ListTypesRequest, egress);
        ListMaterialsRequest materials = AliasRehydrator.Rehydrate(new ListMaterialsRequest { NameContains = family }, ContractsJsonContext.Default.ListMaterialsRequest, egress);
        ListParameterDefinitionsRequest parameters = AliasRehydrator.Rehydrate(new ListParameterDefinitionsRequest { NameContains = family }, ContractsJsonContext.Default.ListParameterDefinitionsRequest, egress);

        types.FamilyName.Should().Be("Canary Wall Family");
        materials.NameContains.Should().Be("Canary Wall Family");
        parameters.NameContains.Should().Be("Canary Wall Family");
    }

    // Aliases are keyed by normalized value and restore the first spelling seen.
    [Fact]
    public void Aliases_are_keyed_by_normalized_value_and_restore_the_first_spelling()
    {
        var table = new AliasTable();
        string first = table.GetOrAdd("Café Société", Aliases.Company);
        string second = table.GetOrAdd("CAFE SOCIETE", Aliases.Company);

        second.Should().Be(first);
        table.TryResolve(first, out string real).Should().BeTrue();
        real.Should().Be("Café Société");
    }

    // Short identity values are matched on whole words.
    [Fact]
    public void Short_harvested_values_are_masked_as_whole_words_only()
    {
        var table = new AliasTable();
        string alias = table.GetOrAdd("JD", Aliases.Person);
        var filter = new EgressFilter(PrivacyLevel.Protected, table);
        var factory = new ModelTextFactory(new BimproxyLimits());

        filter.Render(factory.Create("Drawn by JD, checked", DataClass.Technical)).Should().Be("Drawn by " + alias + ", checked");
        filter.Render(factory.Create("JDBC adjoin", DataClass.Technical)).Should().Be("JDBC adjoin");
    }

    // A purged table is never written back.
    [Fact]
    public void A_pending_save_never_resurrects_a_purged_table()
    {
        const string key = "0f8fad5bd9cb469fa16570867728950e";
        using var provider = new DpapiAliasTableProvider(_folder, NullLogger<DpapiAliasTableProvider>.Instance, TimeSpan.FromMilliseconds(30));
        _ = provider.GetTable(key).GetOrAdd("Canary Tower", Aliases.Project);

        provider.Purge(key);
        Thread.Sleep(300); // several debounce periods (30 ms): a save that was going to resurrect the table has run by now
        provider.Flush();

        File.Exists(Path.Combine(_folder, key + ".bin")).Should().BeFalse();
        File.Exists(Path.Combine(_folder, key + ".bin.tmp")).Should().BeFalse();
    }
}
