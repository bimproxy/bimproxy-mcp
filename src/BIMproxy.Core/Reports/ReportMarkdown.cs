// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace BIMproxy.Core.Reports;

/// <summary>
/// Parser of the Markdown subset of a task report: headings, paragraphs, lists, tables, bold, italic, inline code and
/// links to elements. Anything else is plain text. Nothing is interpreted as HTML and no URL becomes a link.
/// </summary>
public static class ReportMarkdown
{
    private const int MaxListDepth = 6;
    private const string ElementScheme = "element:";

    private static readonly Regex ListItem = new(
        @"^(?<indent>[ \t]*)(?:[-*+]|(?<number>\d{1,9})[.)])[ \t]+(?<text>.*)$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex TableSeparator = new(
        @"^[ \t]*\|?[ \t]*:?-+:?[ \t]*(\|[ \t]*:?-+:?[ \t]*)*\|?[ \t]*$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>Parses a report body.</summary>
    public static ReportDocument Parse(string? text)
    {
        var blocks = new List<ReportBlock>();
        if (string.IsNullOrEmpty(text))
        {
            return new ReportDocument(blocks);
        }

        string[] lines = text!.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var paragraph = new List<string>();
        ListBuilder? list = null;
        bool blankAfterList = false;

        void FlushParagraph()
        {
            if (paragraph.Count > 0)
            {
                blocks.Add(new ReportParagraph(ParseInlines(string.Join(" ", paragraph))));
                paragraph.Clear();
            }
        }

        void FlushList()
        {
            if (list is not null)
            {
                blocks.Add(list.Build());
                list = null;
            }

            blankAfterList = false;
        }

        for (int i = 0; i < lines.Length; i++)
        {
            string line = lines[i];
            if (string.IsNullOrWhiteSpace(line))
            {
                FlushParagraph();
                blankAfterList = list is not null;
                continue;
            }

            if (TryHeading(line, out int level, out string headingText))
            {
                FlushParagraph();
                FlushList();
                blocks.Add(new ReportHeading(level, ParseInlines(headingText)));
                continue;
            }

            if (i + 1 < lines.Length && line.IndexOf('|') >= 0 && TableSeparator.IsMatch(lines[i + 1]) && lines[i + 1].IndexOf('|') >= 0)
            {
                List<string> header = SplitRow(line);
                if (header.Count == SplitRow(lines[i + 1]).Count)
                {
                    FlushParagraph();
                    FlushList();
                    var rows = new List<IReadOnlyList<IReadOnlyList<ReportInline>>>();
                    int j = i + 2;
                    for (; j < lines.Length && !string.IsNullOrWhiteSpace(lines[j]) && lines[j].IndexOf('|') >= 0; j++)
                    {
                        rows.Add(Normalize(SplitRow(lines[j]), header.Count));
                    }

                    blocks.Add(new ReportTable(Normalize(header, header.Count), rows));
                    i = j - 1;
                    continue;
                }
            }

            Match item = ListItem.Match(line);
            if (item.Success)
            {
                FlushParagraph();
                list ??= new ListBuilder();
                int indent = Indent(item.Groups["indent"].Value);
                bool ordered = item.Groups["number"].Success;
                string itemText = item.Groups["text"].Value.Trim();
                if (!list.Add(indent, ordered, itemText))
                {
                    FlushList();
                    list = new ListBuilder();
                    _ = list.Add(indent, ordered, itemText);
                }

                blankAfterList = false;
                continue;
            }

            if (list is not null && !blankAfterList)
            {
                list.AppendToLast(line.Trim());
                continue;
            }

            FlushList();
            paragraph.Add(line.Trim());
        }

        FlushParagraph();
        FlushList();
        return new ReportDocument(blocks);
    }

    /// <summary>Gets the distinct element ids every link of the document names, in order of appearance.</summary>
    public static IReadOnlyList<long> ElementIds(ReportDocument document)
    {
        if (document is null)
        {
            throw new ArgumentNullException(nameof(document));
        }

        var ids = new List<long>();
        var seen = new HashSet<long>();
        void Collect(IEnumerable<ReportInline> inlines)
        {
            foreach (ReportInline run in inlines)
            {
                if (run.ElementIds is not null)
                {
                    foreach (long id in run.ElementIds)
                    {
                        if (seen.Add(id))
                        {
                            ids.Add(id);
                        }
                    }
                }
            }
        }

        void CollectList(ReportList list)
        {
            foreach (ReportListItem item in list.Items)
            {
                Collect(item.Inlines);
                if (item.Children is not null)
                {
                    CollectList(item.Children);
                }
            }
        }

        foreach (ReportBlock block in document.Blocks)
        {
            switch (block)
            {
                case ReportHeading heading:
                    Collect(heading.Inlines);
                    break;
                case ReportParagraph paragraph:
                    Collect(paragraph.Inlines);
                    break;
                case ReportList list:
                    CollectList(list);
                    break;
                case ReportTable table:
                    foreach (IReadOnlyList<ReportInline> cell in table.Header)
                    {
                        Collect(cell);
                    }

                    foreach (IReadOnlyList<ReportInline> cell in table.Rows.SelectMany(row => row))
                    {
                        Collect(cell);
                    }

                    break;
            }
        }

        return ids;
    }

    /// <summary>Parses the inline formats of one text.</summary>
    public static IReadOnlyList<ReportInline> ParseInlines(string text) => ParseInlines(text, allowLinks: true, link: null, bold: false, italic: false);

    private static List<ReportInline> ParseInlines(string s, bool allowLinks, IReadOnlyList<long>? link, bool bold, bool italic)
    {
        var runs = new List<ReportInline>();
        var buffer = new StringBuilder();

        void Flush()
        {
            if (buffer.Length > 0)
            {
                Add(runs, new ReportInline(buffer.ToString(), bold, italic, false, link));
                buffer.Clear();
            }
        }

        int i = 0;
        while (i < s.Length)
        {
            char c = s[i];
            if (c == '\\' && i + 1 < s.Length && IsAsciiPunctuation(s[i + 1]))
            {
                _ = buffer.Append(s[i + 1]);
                i += 2;
            }
            else if (c == '`' && s.IndexOf('`', i + 1) is int close && close > i + 1)
            {
                Flush();
                Add(runs, new ReportInline(s.Substring(i + 1, close - i - 1), bold, italic, true, link));
                i = close + 1;
            }
            else if (c == '[' && allowLinks && (i == 0 || s[i - 1] != '!') && TryLink(s, i, out string label, out IReadOnlyList<long>? ids, out int end))
            {
                Flush();
                foreach (ReportInline run in ParseInlines(label, allowLinks: false, link: ids, bold, italic))
                {
                    Add(runs, run);
                }

                i = end;
            }
            else if (c == '*' && i + 1 < s.Length && s[i + 1] == '*')
            {
                if (ToggleMarker(s, i, 2, ref bold))
                {
                    Flush();
                    bold = !bold;
                }
                else
                {
                    _ = buffer.Append("**");
                }

                i += 2;
            }
            else if (c == '*')
            {
                if (ToggleMarker(s, i, 1, ref italic))
                {
                    Flush();
                    italic = !italic;
                }
                else
                {
                    _ = buffer.Append('*');
                }

                i++;
            }
            else
            {
                _ = buffer.Append(c);
                i++;
            }
        }

        Flush();
        return runs;
    }

    // Whether the marker at 'index' opens (not flanked by a space, a closer follows) or closes (preceded by a non-space).
    private static bool ToggleMarker(string s, int index, int length, ref bool open)
    {
        if (open)
        {
            return index > 0 && !char.IsWhiteSpace(s[index - 1]);
        }

        int after = index + length;
        return after < s.Length && !char.IsWhiteSpace(s[after]) && s.IndexOf(new string('*', length), after + 1, StringComparison.Ordinal) > after;
    }

    private static bool TryLink(string s, int start, out string label, out IReadOnlyList<long>? ids, out int end)
    {
        label = string.Empty;
        ids = null;
        end = start;
        int closeLabel = s.IndexOf(']', start + 1);
        if (closeLabel <= start + 1 || closeLabel + 1 >= s.Length || s[closeLabel + 1] != '(')
        {
            return false;
        }

        int closeTarget = s.IndexOf(')', closeLabel + 2);
        if (closeTarget < 0)
        {
            return false;
        }

        string target = s.Substring(closeLabel + 2, closeTarget - closeLabel - 2).Trim();
        if (!target.StartsWith(ElementScheme, StringComparison.Ordinal) || !TryIds(target.Substring(ElementScheme.Length), out ids))
        {
            return false;
        }

        label = s.Substring(start + 1, closeLabel - start - 1);
        end = closeTarget + 1;
        return true;
    }

    private static bool TryIds(string text, out IReadOnlyList<long>? ids)
    {
        ids = null;
        string[] parts = text.Split(',');
        if (parts.Length == 0 || parts.Length > ReportLimits.MaxIdsPerLink)
        {
            return false;
        }

        var list = new List<long>(parts.Length);
        foreach (string part in parts)
        {
            string digits = part.Trim();
            if (digits.Length is 0 or > 18 || !digits.All(ch => ch is >= '0' and <= '9')
                || !long.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out long id) || id <= 0)
            {
                return false;
            }

            if (!list.Contains(id))
            {
                list.Add(id);
            }
        }

        ids = list;
        return true;
    }

    private static void Add(List<ReportInline> runs, ReportInline run)
    {
        if (run.Text.Length == 0)
        {
            return;
        }

        if (runs.Count > 0 && runs[runs.Count - 1] is { ElementIds: null, Code: false } last
            && run.ElementIds is null && !run.Code && last.Bold == run.Bold && last.Italic == run.Italic)
        {
            runs[runs.Count - 1] = last with { Text = last.Text + run.Text };
            return;
        }

        runs.Add(run);
    }

    private static bool IsAsciiPunctuation(char c) => c < 128 && (char.IsPunctuation(c) || char.IsSymbol(c));

    private static bool TryHeading(string line, out int level, out string text)
    {
        level = 0;
        text = string.Empty;
        int i = 0;
        while (i < line.Length && i < 4 && line[i] == ' ')
        {
            i++;
        }

        if (i > 3)
        {
            return false;
        }

        int hashes = 0;
        while (i + hashes < line.Length && line[i + hashes] == '#')
        {
            hashes++;
        }

        if (hashes is 0 or > 6 || i + hashes >= line.Length || (line[i + hashes] != ' ' && line[i + hashes] != '\t'))
        {
            return false;
        }

        string content = line.Substring(i + hashes).Trim();
        int trim = content.Length;
        while (trim > 0 && content[trim - 1] == '#')
        {
            trim--;
        }

        if (trim < content.Length && (trim == 0 || content[trim - 1] == ' '))
        {
            content = content.Substring(0, trim).TrimEnd();
        }

        if (content.Length == 0)
        {
            return false;
        }

        level = hashes;
        text = content;
        return true;
    }

    private static int Indent(string whitespace) => whitespace.Sum(c => c == '\t' ? 4 : 1);

    private static List<string> SplitRow(string line)
    {
        string row = line.Trim();
        if (row.StartsWith("|", StringComparison.Ordinal))
        {
            row = row.Substring(1);
        }

        if (row.EndsWith("|", StringComparison.Ordinal) && !row.EndsWith("\\|", StringComparison.Ordinal))
        {
            row = row.Substring(0, row.Length - 1);
        }

        var cells = new List<string>();
        var cell = new StringBuilder();
        for (int i = 0; i < row.Length; i++)
        {
            if (row[i] == '\\' && i + 1 < row.Length && row[i + 1] == '|')
            {
                _ = cell.Append("\\|");
                i++;
            }
            else if (row[i] == '|')
            {
                cells.Add(cell.ToString().Trim());
                _ = cell.Clear();
            }
            else
            {
                _ = cell.Append(row[i]);
            }
        }

        cells.Add(cell.ToString().Trim());
        return cells;
    }

    private static List<IReadOnlyList<ReportInline>> Normalize(List<string> cells, int count)
    {
        var row = new List<IReadOnlyList<ReportInline>>(count);
        for (int i = 0; i < count; i++)
        {
            row.Add(i < cells.Count ? ParseInlines(cells[i]) : []);
        }

        return row;
    }

    private sealed class ListBuilder
    {
        private readonly List<Level> _stack = [];
        private Level? _root;

        public bool Add(int indent, bool ordered, string text)
        {
            if (_root is null)
            {
                _root = new Level(indent, ordered);
                _stack.Add(_root);
            }

            while (_stack.Count > 1 && indent < _stack[_stack.Count - 1].Indent)
            {
                _stack.RemoveAt(_stack.Count - 1);
            }

            Level top = _stack[_stack.Count - 1];
            if (indent > top.Indent && top.Items.Count > 0 && _stack.Count < MaxListDepth)
            {
                var child = new Level(indent, ordered);
                top.Items[top.Items.Count - 1].Child = child;
                _stack.Add(child);
                top = child;
            }
            else if (_stack.Count == 1 && top.Ordered != ordered)
            {
                return false;
            }
            else if (_stack.Count == 1 && indent < top.Indent)
            {
                top.Indent = indent;
            }

            top.Items.Add(new Item(text));
            return true;
        }

        public void AppendToLast(string text)
        {
            if (_stack.Count > 0 && _stack[_stack.Count - 1].Items.Count > 0)
            {
                Item last = _stack[_stack.Count - 1].Items[_stack[_stack.Count - 1].Items.Count - 1];
                last.Text = last.Text.Length == 0 ? text : last.Text + " " + text;
            }
        }

        public ReportList Build() => Build(_root!);

        private static ReportList Build(Level level) =>
            new(level.Ordered, level.Items.Select(item => new ReportListItem(ParseInlines(item.Text), item.Child is null ? null : Build(item.Child))).ToList());

        private sealed class Level(int indent, bool ordered)
        {
            public int Indent { get; set; } = indent;

            public bool Ordered { get; } = ordered;

            public List<Item> Items { get; } = [];
        }

        private sealed class Item(string text)
        {
            public string Text { get; set; } = text;

            public Level? Child { get; set; }
        }
    }
}
