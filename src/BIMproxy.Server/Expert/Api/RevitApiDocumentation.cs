// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Xml;

namespace BIMproxy.Server.Expert.Api;

/// <summary>The summary and first Revit year of a documented symbol.</summary>
internal sealed record ApiDocEntry(string? Summary, int? Since);

/// <summary>
/// The XML documentation file that sits beside a Revit API assembly in the user's installation, read at run time.
/// Only the summary (cut at <see cref="MaxSummaryLength"/>) and the <c>since</c> year are kept; the file is never copied or shipped.
/// </summary>
internal sealed class RevitApiDocumentation
{
    /// <summary>Longest summary returned.</summary>
    public const int MaxSummaryLength = 200;

    private readonly Dictionary<string, ApiDocEntry> _entries = new(StringComparer.Ordinal);

    /// <summary>Gets the number of documented symbols.</summary>
    public int Count => _entries.Count;

    /// <summary>Reads a documentation file; a missing or unreadable file adds nothing.</summary>
    /// <returns>True when the file was read</returns>
    /// <param name="file">Path of the XML file</param>
    public bool TryLoad(string file)
    {
        if (!File.Exists(file))
        {
            return false;
        }

        try
        {
            var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, IgnoreComments = true };
            using XmlReader reader = XmlReader.Create(file, settings);
            while (reader.ReadToFollowing("member"))
            {
                string? id = reader.GetAttribute("name");
                using XmlReader member = reader.ReadSubtree();
                ApiDocEntry? entry = ReadMember(member);
                if (id is not null && entry is not null)
                {
                    _entries[id] = entry;
                }
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or XmlException)
        {
            return false;
        }
    }

    /// <summary>Returns the entry of a documentation comment id such as <c>M:Autodesk.Revit.DB.Wall.Create(...)</c>.</summary>
    /// <returns>The entry, or null</returns>
    /// <param name="id">Documentation comment id</param>
    public ApiDocEntry? Find(string? id) => id is not null && _entries.TryGetValue(id, out ApiDocEntry? entry) ? entry : null;

    /// <summary>Cuts a text at <see cref="MaxSummaryLength"/> characters.</summary>
    /// <returns>The text, cut</returns>
    /// <param name="text">Text</param>
    internal static string Cut(string text) =>
        text.Length <= MaxSummaryLength ? text : string.Concat(text.AsSpan(0, MaxSummaryLength - 3), "...");

    private static ApiDocEntry? ReadMember(XmlReader member)
    {
        string? summary = null;
        int? since = null;
        _ = member.Read();
        while (!member.EOF)
        {
            if (member.NodeType == XmlNodeType.Element && member.Name == "summary")
            {
                summary = ReadText(member.ReadSubtree());
                _ = member.Read();
                continue;
            }

            if (member.NodeType == XmlNodeType.Element && member.Name == "since")
            {
                string year = member.ReadElementContentAsString().Trim();
                since = int.TryParse(year, NumberStyles.None, CultureInfo.InvariantCulture, out int value) ? value : null;
                continue;
            }

            _ = member.Read();
        }

        return summary is null && since is null ? null : new ApiDocEntry(summary, since);
    }

    // Text of a summary on one line: a reference (see cref, paramref) becomes the name it points to.
    private static string? ReadText(XmlReader summary)
    {
        using (summary)
        {
            var text = new StringBuilder();
            while (summary.Read())
            {
                switch (summary.NodeType)
                {
                    case XmlNodeType.Text or XmlNodeType.CDATA or XmlNodeType.Whitespace or XmlNodeType.SignificantWhitespace:
                        _ = text.Append(summary.Value);
                        break;
                    case XmlNodeType.Element when summary.Name is "see" or "seealso":
                        _ = text.Append(ShortName(summary.GetAttribute("cref") ?? summary.GetAttribute("langword")));
                        break;
                    case XmlNodeType.Element when summary.Name == "paramref" || summary.Name == "typeparamref":
                        _ = text.Append(summary.GetAttribute("name"));
                        break;
                }
            }

            string flat = string.Join(' ', text.ToString().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            return flat.Length == 0 ? null : Cut(flat);
        }
    }

    // "M:Autodesk.Revit.DB.Wall.Create(System.Int32)" -> "Wall.Create"
    private static string ShortName(string? cref)
    {
        if (string.IsNullOrEmpty(cref))
        {
            return string.Empty;
        }

        string name = cref.Length > 2 && cref[1] == ':' ? cref.Substring(2) : cref;
        int paren = name.IndexOf('(', StringComparison.Ordinal);
        if (paren >= 0)
        {
            name = name.Substring(0, paren);
        }

        string[] parts = name.Split('.');
        return parts.Length >= 2 && char.IsUpper(parts[^1][0]) && char.IsUpper(parts[^2][0]) ? parts[^2] + "." + parts[^1] : parts[^1];
    }
}
