// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Text;

namespace BIMproxy.Core.Exports;

/// <summary>
/// Writes CSV text (RFC 4180 quoting). Text cells that a spreadsheet would run as a formula (starting with
/// <c>=</c>, <c>+</c>, <c>-</c>, <c>@</c>, tab or carriage return) are prefixed with an apostrophe.
/// </summary>
public sealed class CsvWriter
{
    private readonly char _delimiter;
    private readonly StringBuilder _text = new();

    /// <summary>Initializes a new instance.</summary>
    /// <param name="delimiter">Field delimiter: ',' or tab.</param>
    public CsvWriter(char delimiter = ',')
    {
        if (delimiter != ',' && delimiter != '\t' && delimiter != ';')
        {
            throw new ArgumentOutOfRangeException(nameof(delimiter), "The delimiter must be a comma, a semicolon or a tab.");
        }

        _delimiter = delimiter;
    }

    /// <summary>Adds a row of text cells.</summary>
    /// <param name="cells">The cells; null is an empty cell.</param>
    public void AddTextRow(IReadOnlyList<string?> cells)
    {
        AddRow(cells, neutralizeFormulas: true);
    }

    /// <summary>Adds a row where only the cells flagged as text are neutralized.</summary>
    /// <param name="cells">The cells; null is an empty cell.</param>
    /// <param name="isText">One flag per cell: true when the cell is user text.</param>
    public void AddMixedRow(IReadOnlyList<string?> cells, IReadOnlyList<bool> isText)
    {
        if (cells is null)
        {
            throw new ArgumentNullException(nameof(cells));
        }

        if (isText is null || isText.Count != cells.Count)
        {
            throw new ArgumentException("One flag per cell is required.", nameof(isText));
        }

        for (int i = 0; i < cells.Count; i++)
        {
            if (i > 0)
            {
                _text.Append(_delimiter);
            }

            _text.Append(Escape(cells[i], isText[i]));
        }

        _text.Append("\r\n");
    }

    /// <summary>Gets the CSV text written so far.</summary>
    /// <returns>The text, rows ending with CR LF.</returns>
    public override string ToString() => _text.ToString();

    /// <summary>
    /// Protects a text a spreadsheet would run as a formula: one apostrophe is added to a text that starts with any number of
    /// apostrophes followed by <c>=</c>, <c>+</c>, <c>-</c>, <c>@</c>, a tab or a carriage return. Other texts are unchanged.
    /// <see cref="RemoveFormulaGuard"/> is the exact inverse, so a value survives a round trip through a file.
    /// </summary>
    /// <param name="text">The text.</param>
    /// <returns>The guarded text.</returns>
    public static string AddFormulaGuard(string text) => NeedsGuard(text) ? "'" + text : text;

    /// <summary>
    /// Undoes <see cref="AddFormulaGuard"/>: removes one apostrophe at the start of a text that is made of apostrophes followed by
    /// <c>=</c>, <c>+</c>, <c>-</c>, <c>@</c>, a tab or a carriage return. Any other text is returned unchanged.
    /// </summary>
    /// <param name="text">A text read back from a table.</param>
    /// <returns>The text without the guard apostrophe.</returns>
    public static string RemoveFormulaGuard(string text) =>
        text.Length > 1 && text[0] == '\'' && NeedsGuard(text) ? text.Substring(1) : text;

    private static bool NeedsGuard(string text)
    {
        int i = 0;
        while (i < text.Length && text[i] == '\'')
        {
            i++;
        }

        return i < text.Length && text[i] is '=' or '+' or '-' or '@' or '\t' or '\r';
    }

    /// <summary>Quotes a cell when it contains the delimiter, a quote or a line break.</summary>
    /// <param name="value">The cell.</param>
    /// <param name="neutralizeFormulas">True to prefix text a spreadsheet would run as a formula.</param>
    /// <returns>The cell as written.</returns>
    public string Escape(string? value, bool neutralizeFormulas)
    {
        string text = value ?? string.Empty;
        if (neutralizeFormulas)
        {
            text = AddFormulaGuard(text);
        }

        bool quote = text.IndexOf(_delimiter) >= 0 || text.IndexOf('"') >= 0 || text.IndexOf('\n') >= 0 || text.IndexOf('\r') >= 0;
        return quote ? "\"" + text.Replace("\"", "\"\"") + "\"" : text;
    }

    private void AddRow(IReadOnlyList<string?> cells, bool neutralizeFormulas)
    {
        if (cells is null)
        {
            throw new ArgumentNullException(nameof(cells));
        }

        for (int i = 0; i < cells.Count; i++)
        {
            if (i > 0)
            {
                _text.Append(_delimiter);
            }

            _text.Append(Escape(cells[i], neutralizeFormulas));
        }

        _text.Append("\r\n");
    }
}
