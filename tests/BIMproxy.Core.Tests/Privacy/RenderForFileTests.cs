// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Threading;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Core.Privacy;

namespace BIMproxy.Core.Tests.Privacy;

public sealed class RenderForFileTests
{
    private const string Mail = "jean.canari@example.fr";

    private static IReadOnlyList<string> Render(EgressFilter egress, params ModelText[] texts) =>
        egress.RenderForFile(texts, TestContext.Current.CancellationToken);

    [Fact]
    public void Identity_texts_become_aliases_that_the_write_side_restores()
    {
        var egress = new EgressFilter(PrivacyLevel.Protected, new AliasTable());

        IReadOnlyList<string> rendered = Render(
            egress,
            new ModelText("Jean Canari", false, DataClass.Person),
            new ModelText("Jean Canari", false, DataClass.Person),
            new ModelText("Level 1", false, DataClass.FreeText));

        rendered[0].Should().NotContain("Canari").And.MatchRegex(Aliases.AliasPattern.ToString());
        rendered[1].Should().Be(rendered[0]);
        rendered[2].Should().Be("Level 1");
        AliasRehydrator.RehydrateText(rendered[0], egress).Should().Be("Jean Canari");
    }

    [Fact]
    public void Personal_data_found_in_free_text_is_replaced_everywhere_in_the_batch()
    {
        var egress = new EgressFilter(PrivacyLevel.Protected, new AliasTable());

        IReadOnlyList<string> rendered = Render(
            egress,
            new ModelText("Contact " + Mail + " for details", false, DataClass.FreeText),
            new ModelText(Mail, false, DataClass.Technical));

        rendered[0].Should().NotContain("example.fr");
        rendered[1].Should().NotContain("example.fr");
    }

    [Fact]
    public void Free_text_is_masked_in_strict_and_never_truncated_in_a_file()
    {
        var strict = new EgressFilter(PrivacyLevel.Strict, new AliasTable());
        Render(strict, new ModelText("secret note", false, DataClass.FreeText))[0]
            .Should().StartWith(Aliases.MaskPrefix).And.NotContain("secret");

        var protectedLevel = new EgressFilter(PrivacyLevel.Protected, new AliasTable());
        string longText = new('x', 5000);
        Render(protectedLevel, new ModelText(longText, isTruncated: true, DataClass.FreeText, null, 100))[0].Should().Be(longText);
    }

    [Fact]
    public void Open_level_keeps_the_text_and_empty_input_is_empty()
    {
        var egress = new EgressFilter(PrivacyLevel.Open, new AliasTable());

        Render(egress, new ModelText("Jean Canari", false, DataClass.Person))[0].Should().Be("Jean Canari");
        Render(egress).Should().BeEmpty();
    }

    [Fact]
    public void Cancellation_is_observed()
    {
        var egress = new EgressFilter(PrivacyLevel.Protected, new AliasTable());
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        Action act = () => egress.RenderForFile([new ModelText("a", false, DataClass.FreeText)], cancelled.Token);

        act.Should().Throw<OperationCanceledException>();
    }
}
