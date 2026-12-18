// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Core.Privacy;

namespace BIMproxy.Core.Reports;

/// <summary>Restores the real names in a report for the screen. Nothing it returns is stored or sent.</summary>
public static class ReportDisplay
{
    private static readonly Regex AliasOrEscaped = new(
        @"(?<escape>\\)?(?<token>" + Aliases.AliasPattern + ")",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>Replaces each alias the table knows by its real value; an unknown alias stays as written, and <c>\ALIAS</c> shows the alias itself.</summary>
    public static string RestoreAliases(string text, AliasTable aliases)
    {
        if (text is null)
        {
            throw new ArgumentNullException(nameof(text));
        }

        if (aliases is null)
        {
            throw new ArgumentNullException(nameof(aliases));
        }

        return AliasOrEscaped.Replace(text, match =>
            match.Groups["escape"].Success ? match.Groups["token"].Value
            : aliases.TryResolve(match.Groups["token"].Value, out string real) ? real
            : match.Value);
    }

    /// <summary>Gets the text of a document without its formatting: one line per block, items and table rows on their own lines.</summary>
    public static string PlainText(ReportDocument document)
    {
        if (document is null)
        {
            throw new ArgumentNullException(nameof(document));
        }

        static string Text(IEnumerable<ReportInline> runs) => string.Concat(runs.Select(r => r.Text));

        var lines = new List<string>();
        void AddList(ReportList list, int depth)
        {
            int number = 1;
            foreach (ReportListItem item in list.Items)
            {
                lines.Add(new string(' ', depth * 2) + (list.Ordered ? number++ + ". " : "- ") + Text(item.Inlines));
                if (item.Children is not null)
                {
                    AddList(item.Children, depth + 1);
                }
            }
        }

        foreach (ReportBlock block in document.Blocks)
        {
            switch (block)
            {
                case ReportHeading heading:
                    lines.Add(Text(heading.Inlines));
                    break;
                case ReportParagraph paragraph:
                    lines.Add(Text(paragraph.Inlines));
                    break;
                case ReportList list:
                    AddList(list, 0);
                    break;
                case ReportTable table:
                    lines.Add(string.Join(" | ", table.Header.Select(Text)));
                    lines.AddRange(table.Rows.Select(row => string.Join(" | ", row.Select(Text))));
                    break;
            }
        }

        return string.Join("\n", lines);
    }

    /// <summary>Applies <paramref name="map"/> to the text of every run of the document.</summary>
    public static ReportDocument Map(ReportDocument document, Func<string, string> map)
    {
        if (document is null)
        {
            throw new ArgumentNullException(nameof(document));
        }

        IReadOnlyList<ReportInline> Inlines(IEnumerable<ReportInline> runs) => runs.Select(r => r with { Text = map(r.Text) }).ToList();

        ReportList MapList(ReportList list) => new(
            list.Ordered,
            list.Items.Select(item => new ReportListItem(Inlines(item.Inlines), item.Children is null ? null : MapList(item.Children))).ToList());

        return new ReportDocument(document.Blocks.Select(block => block switch
        {
            ReportHeading heading => (ReportBlock)new ReportHeading(heading.Level, Inlines(heading.Inlines)),
            ReportParagraph paragraph => new ReportParagraph(Inlines(paragraph.Inlines)),
            ReportList list => MapList(list),
            ReportTable table => new ReportTable(
                table.Header.Select(Inlines).ToList(),
                table.Rows.Select(row => (IReadOnlyList<IReadOnlyList<ReportInline>>)row.Select(Inlines).ToList()).ToList()),
            _ => block,
        }).ToList());
    }
}

/// <summary>What the model holds now about the elements a report names.</summary>
/// <param name="DocumentOpen">Whether the report's document is open in Revit</param>
/// <param name="Missing">Ids that are no longer elements of the document</param>
public sealed record ReportElementsState(bool DocumentOpen, IReadOnlyCollection<long> Missing);

/// <summary>Outcome of a click on a link.</summary>
public enum ReportLinkResult
{
    /// <summary>The elements are selected and in frame.</summary>
    Shown,

    /// <summary>The model of the report is not the active document of Revit.</summary>
    DocumentNotActive,

    /// <summary>None of the elements exists any more.</summary>
    NothingToShow,

    /// <summary>Revit cannot change the screen now, or cannot frame these elements in the current view.</summary>
    NotShown,
}

/// <summary>UI-to-Revit bridge of the Reports page: shows the elements of a link, and tells which ones still exist.</summary>
public interface IReportLinkRunner
{
    /// <summary>Selects the elements that still exist and zooms on them, through the Revit executor.</summary>
    Task<ReportLinkResult> ShowAsync(string projectKey, IReadOnlyList<long> elementIds, CancellationToken cancellationToken);

    /// <summary>Says which of the ids are no longer elements of the document.</summary>
    Task<ReportElementsState> CheckAsync(string projectKey, IReadOnlyList<long> elementIds, CancellationToken cancellationToken);
}
