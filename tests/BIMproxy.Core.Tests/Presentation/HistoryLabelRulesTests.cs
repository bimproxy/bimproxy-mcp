// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using BIMproxy.Core.Presentation;
using BIMproxy.Revit.UI.ViewModels;

namespace BIMproxy.Core.Tests.Presentation;

/// <summary>A finished call in History never carries the in-progress label.</summary>
public sealed class HistoryLabelRulesTests
{
    private const string NotDone = "Not done: {0}";
    private const string Failed = "Failed: {0}";

    [Fact]
    public void A_completed_call_keeps_its_past_label()
    {
        HistoryLabelRules.PlainLabel(UiState.Completed, false, "Updated parameters", NotDone, Failed).Should().Be("Updated parameters");
    }

    [Fact]
    public void A_failed_call_says_it_failed_and_never_the_in_progress_label()
    {
        string label = HistoryLabelRules.PlainLabel(UiState.Error, true, "Updated parameters", NotDone, Failed);

        label.Should().Be("Failed: Updated parameters");
        label.Should().NotContain("Updating");
    }

    [Theory]
    [InlineData(UiState.Error)]
    [InlineData(UiState.Cancelled)]
    public void A_refused_or_cancelled_call_says_it_was_not_done(UiState state)
    {
        HistoryLabelRules.PlainLabel(state, false, "Updated parameters", NotDone, Failed).Should().Be("Not done: Updated parameters");
    }

    [Fact]
    public void The_history_item_never_asks_for_the_in_progress_label()
    {
        string source = File.ReadAllText(RepositoryFile("src/BIMproxy.Revit.UI/ViewModels/DisplayModels.cs"));
        string item = source.Substring(source.IndexOf("public static HistoryListItem FromRecord", StringComparison.Ordinal));

        item.Should().NotContain("ToolActiveLabel");
        item.Should().Contain("HistoryLabelRules.PlainLabel(");
    }

    [Theory]
    [InlineData("Strings.resx")]
    [InlineData("Strings.fr.resx")]
    public void The_history_formats_have_one_placeholder_in_both_languages(string file)
    {
        foreach (string key in new[] { HistoryLabelRules.NotDoneFormatKey, HistoryLabelRules.FailedFormatKey })
        {
            string value = Resx(file, key);
            value.Should().Contain("{0}");
            value.Should().NotContain("{1}");
        }
    }

    [Theory]
    [InlineData("Strings.resx")]
    [InlineData("Strings.fr.resx")]
    public void The_status_value_of_trust_mode_fits_the_row_value_budget(string file)
    {
        Resx(file, "Status_ExpertTrust").Length.Should().BeLessThanOrEqualTo(34);
    }

    [Fact]
    public void The_history_subtitle_wraps_to_two_lines_then_trims()
    {
        string xaml = File.ReadAllText(RepositoryFile("src/BIMproxy.Revit.UI/Views/ExpandedView.xaml"));
        int at = xaml.IndexOf("Text=\"{Binding MetaText}\"", StringComparison.Ordinal);
        string element = xaml.Substring(at, xaml.IndexOf("/>", at, StringComparison.Ordinal) - at);

        element.Should().Contain("TextWrapping=\"Wrap\"").And.Contain("TextTrimming=\"CharacterEllipsis\"").And.Contain("MaxHeight=\"32\"");
    }

    private static string Resx(string file, string key)
    {
        XDocument doc = XDocument.Load(RepositoryFile("src/BIMproxy.Revit.UI/Resources/" + file));
        return doc.Root!.Elements("data").Single(e => (string?)e.Attribute("name") == key).Element("value")!.Value;
    }

    private static string RepositoryFile(string relative)
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "BIMproxy.slnx")))
        {
            dir = dir.Parent;
        }

        return Path.Combine(dir!.FullName, relative.Replace('/', Path.DirectorySeparatorChar));
    }
}
