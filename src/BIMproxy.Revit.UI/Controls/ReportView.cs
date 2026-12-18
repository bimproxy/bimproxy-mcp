// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using BIMproxy.Core.Reports;

namespace BIMproxy.Revit.UI.Controls;

/// <summary>
/// Shows a parsed report as text: headings, paragraphs, lists, tables, bold, italic, code and links to elements. It
/// never renders HTML or an image and never makes a web address clickable; a link selects elements through
/// <see cref="LinkCommand"/>, and one whose elements are all gone is struck through.
/// </summary>
public sealed class ReportView : UserControl
{
    /// <summary>The report to show.</summary>
    public static readonly DependencyProperty DocumentProperty = DependencyProperty.Register(
        nameof(Document), typeof(ReportDocument), typeof(ReportView), new PropertyMetadata(null, OnContentChanged));

    /// <summary>The element ids that no longer exist.</summary>
    public static readonly DependencyProperty MissingIdsProperty = DependencyProperty.Register(
        nameof(MissingIds), typeof(IReadOnlyCollection<long>), typeof(ReportView), new PropertyMetadata(null, OnContentChanged));

    /// <summary>The command a link runs, with its element ids as parameter.</summary>
    public static readonly DependencyProperty LinkCommandProperty = DependencyProperty.Register(
        nameof(LinkCommand), typeof(ICommand), typeof(ReportView), new PropertyMetadata(null));

    private static readonly double[] HeadingSizes = [20, 17, 15, 14, 13, 13];

    private readonly FlowDocumentScrollViewer _viewer = new()
    {
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        IsToolBarVisible = false,
        IsSelectionEnabled = true,
        Focusable = true,
    };

    /// <summary>Initializes a new instance.</summary>
    public ReportView()
    {
        Content = _viewer;
        Focusable = false;
    }

    /// <summary>Gets or sets the report to show.</summary>
    public ReportDocument? Document
    {
        get => (ReportDocument?)GetValue(DocumentProperty);
        set => SetValue(DocumentProperty, value);
    }

    /// <summary>Gets or sets the ids of the elements that no longer exist.</summary>
    public IReadOnlyCollection<long>? MissingIds
    {
        get => (IReadOnlyCollection<long>?)GetValue(MissingIdsProperty);
        set => SetValue(MissingIdsProperty, value);
    }

    /// <summary>Gets or sets the command a link runs.</summary>
    public ICommand? LinkCommand
    {
        get => (ICommand?)GetValue(LinkCommandProperty);
        set => SetValue(LinkCommandProperty, value);
    }

    private static void OnContentChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) => ((ReportView)d).Rebuild();

    private void Rebuild()
    {
        var flow = new FlowDocument { PagePadding = new Thickness(0), FontSize = 13, TextAlignment = TextAlignment.Left };
        flow.SetResourceReference(TextElement.ForegroundProperty, "Bn.Text");
        flow.SetResourceReference(TextElement.FontFamilyProperty, "Bn.Font.Text");
        var missing = new HashSet<long>(MissingIds ?? Array.Empty<long>());
        foreach (ReportBlock block in Document?.Blocks ?? [])
        {
            switch (block)
            {
                case ReportHeading heading:
                    flow.Blocks.Add(BuildHeading(heading, missing));
                    break;
                case ReportParagraph paragraph:
                    flow.Blocks.Add(BuildParagraph(paragraph.Inlines, missing, new Thickness(0, 0, 0, 8)));
                    break;
                case ReportList list:
                    flow.Blocks.Add(BuildList(list, missing));
                    break;
                case ReportTable table:
                    flow.Blocks.Add(BuildTable(table, missing));
                    break;
            }
        }

        _viewer.Document = flow;
    }

    private Paragraph BuildHeading(ReportHeading heading, HashSet<long> missing)
    {
        Paragraph paragraph = BuildParagraph(heading.Inlines, missing, new Thickness(0, 10, 0, 4));
        paragraph.FontSize = HeadingSizes[Math.Min(Math.Max(heading.Level, 1), 6) - 1];
        paragraph.FontWeight = FontWeights.SemiBold;
        return paragraph;
    }

    private Paragraph BuildParagraph(IEnumerable<ReportInline> inlines, HashSet<long> missing, Thickness margin)
    {
        var paragraph = new Paragraph { Margin = margin };
        foreach (ReportInline run in inlines)
        {
            paragraph.Inlines.Add(BuildInline(run, missing));
        }

        return paragraph;
    }

    private System.Windows.Documents.List BuildList(ReportList list, HashSet<long> missing)
    {
        var result = new System.Windows.Documents.List
        {
            MarkerStyle = list.Ordered ? TextMarkerStyle.Decimal : TextMarkerStyle.Disc,
            Margin = new Thickness(0, 0, 0, 8),
            Padding = new Thickness(18, 0, 0, 0),
        };
        foreach (ReportListItem item in list.Items)
        {
            var listItem = new ListItem();
            listItem.Blocks.Add(BuildParagraph(item.Inlines, missing, new Thickness(0, 0, 0, 2)));
            if (item.Children is not null)
            {
                var nested = BuildList(item.Children, missing);
                nested.Margin = new Thickness(0, 0, 0, 2);
                listItem.Blocks.Add(nested);
            }

            result.ListItems.Add(listItem);
        }

        return result;
    }

    private Table BuildTable(ReportTable table, HashSet<long> missing)
    {
        var result = new Table { CellSpacing = 0, Margin = new Thickness(0, 0, 0, 8) };
        for (int i = 0; i < table.Header.Count; i++)
        {
            result.Columns.Add(new TableColumn { Width = new GridLength(1, GridUnitType.Star) });
        }

        var group = new TableRowGroup();
        group.Rows.Add(BuildRow(table.Header, missing, header: true));
        foreach (IReadOnlyList<IReadOnlyList<ReportInline>> row in table.Rows)
        {
            group.Rows.Add(BuildRow(row, missing, header: false));
        }

        result.RowGroups.Add(group);
        return result;
    }

    private TableRow BuildRow(IEnumerable<IReadOnlyList<ReportInline>> cells, HashSet<long> missing, bool header)
    {
        var row = new TableRow();
        foreach (IReadOnlyList<ReportInline> cell in cells)
        {
            Paragraph paragraph = BuildParagraph(cell, missing, new Thickness(0));
            if (header)
            {
                paragraph.FontWeight = FontWeights.SemiBold;
            }

            var tableCell = new TableCell(paragraph) { Padding = new Thickness(6, 3, 6, 3), BorderThickness = new Thickness(0, 0, 0, 1) };
            tableCell.SetResourceReference(Block.BorderBrushProperty, "Bn.Border");
            row.Cells.Add(tableCell);
        }

        return row;
    }

    private Inline BuildInline(ReportInline run, HashSet<long> missing)
    {
        var text = new Run(run.Text);
        if (run.Bold)
        {
            text.FontWeight = FontWeights.SemiBold;
        }

        if (run.Italic)
        {
            text.FontStyle = FontStyles.Italic;
        }

        if (run.Code)
        {
            text.SetResourceReference(TextElement.FontFamilyProperty, "Bn.Font.Mono");
            text.SetResourceReference(TextElement.BackgroundProperty, "Bn.Surface2");
        }

        if (run.ElementIds is not { Count: > 0 } ids)
        {
            return text;
        }

        // A link has no address: it only selects elements of the open model.
        var link = new Hyperlink(text) { Cursor = Cursors.Hand };
        link.SetResourceReference(TextElement.ForegroundProperty, ids.All(id => missing.Contains(id)) ? "Bn.Text3" : "Bn.Accent");
        if (ids.All(id => missing.Contains(id)))
        {
            link.TextDecorations = TextDecorations.Strikethrough;
        }

        link.Click += (_, _) =>
        {
            if (LinkCommand is { } command && command.CanExecute(ids))
            {
                command.Execute(ids);
            }
        };
        return link;
    }
}
