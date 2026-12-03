// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.IO;
using System.Text;
using BIMproxy.Core.Exports;

namespace BIMproxy.Revit.Commands.Exports;

/// <summary>Applies the spreadsheet formula guard to a schedule file that Revit wrote.</summary>
internal static class ScheduleCsvFile
{
    /// <summary>
    /// Rewrites <paramref name="path"/> with the cells that a spreadsheet would run as a formula protected (model text such as
    /// a mark or a comment may start with <c>=</c>). The encoding Revit chose is kept: a byte order mark decides it, and a file without
    /// one is read byte for byte (Latin-1), which round-trips any ASCII-compatible encoding because only ASCII characters are added.
    /// </summary>
    /// <param name="path">The exported file.</param>
    /// <param name="delimiter">The field delimiter used for the export.</param>
    public static void Guard(string path, char delimiter)
    {
        byte[] bytes = File.ReadAllBytes(path);
        Encoding encoding = DetectEncoding(bytes, out int preamble);
        string text = encoding.GetString(bytes, preamble, bytes.Length - preamble);
        string guarded = CsvFormulaGuard.Neutralize(text, delimiter);
        if (string.Equals(text, guarded, System.StringComparison.Ordinal))
        {
            return;
        }

        byte[] body = encoding.GetBytes(guarded);
        byte[] result = new byte[preamble + body.Length];
        System.Array.Copy(bytes, 0, result, 0, preamble);
        System.Array.Copy(body, 0, result, preamble, body.Length);
        File.WriteAllBytes(path, result);
    }

    private static Encoding DetectEncoding(byte[] bytes, out int preambleLength)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            preambleLength = 3;
            return new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        }

        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
        {
            preambleLength = 2;
            return new UnicodeEncoding(bigEndian: false, byteOrderMark: false);
        }

        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
        {
            preambleLength = 2;
            return new UnicodeEncoding(bigEndian: true, byteOrderMark: false);
        }

        preambleLength = 0;
        return Encoding.GetEncoding(28591);
    }
}
