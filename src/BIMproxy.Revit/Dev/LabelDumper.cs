// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

#if DEBUG
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Autodesk.Revit.ApplicationServices;
using Autodesk.Revit.DB;
using BIMproxy.Revit.Naming;

namespace BIMproxy.Revit.Dev;

/// <summary>Writes the category and parameter labels of the running Revit language to a JSON file (<c>dumpLabels</c>).</summary>
internal static class LabelDumper
{
    public static DumpLabelsResult Dump(Application app, DumpLabelsParams request)
    {
        var sortedCategories = new SortedDictionary<string, string>(StringComparer.Ordinal);
        var seenCategories = new HashSet<BuiltInCategory>();
        foreach (BuiltInCategory builtIn in EmbeddedLabels.GetEnumValues<BuiltInCategory>())
        {
            if (builtIn == BuiltInCategory.INVALID || !seenCategories.Add(builtIn))
            {
                continue;
            }

            try
            {
                string label = LabelUtils.GetLabelFor(builtIn);
                if (!string.IsNullOrWhiteSpace(label))
                {
                    sortedCategories[builtIn.ToString()] = label;
                }
            }
            catch (Autodesk.Revit.Exceptions.InvalidOperationException)
            {
                // Revit throws InvalidOperationException for built-in categories that have no user-visible label.
            }
        }

        var sortedParameters = new SortedDictionary<string, string>(StringComparer.Ordinal);
        var seenParameters = new HashSet<BuiltInParameter>();
        foreach (BuiltInParameter builtIn in EmbeddedLabels.GetEnumValues<BuiltInParameter>())
        {
            if (builtIn == BuiltInParameter.INVALID || !seenParameters.Add(builtIn))
            {
                continue;
            }

            try
            {
                string label = LabelUtils.GetLabelFor(builtIn);
                if (!string.IsNullOrWhiteSpace(label))
                {
                    sortedParameters[builtIn.ToString()] = label;
                }
            }
            catch (Autodesk.Revit.Exceptions.InvalidOperationException)
            {
                // Revit throws InvalidOperationException for built-in parameters that have no user-visible label.
            }
        }

        string languageCode = EmbeddedLabels.ToLanguageCode(app.Language);
        var dump = new LabelDump(
            languageCode,
            app.Language.ToString(),
            app.VersionNumber,
            new Dictionary<string, string>(sortedCategories, StringComparer.Ordinal),
            new Dictionary<string, string>(sortedParameters, StringComparer.Ordinal));

        string? directory = Path.GetDirectoryName(request.OutputPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        WriteJsonLf(request.OutputPath, dump);
        return new DumpLabelsResult(request.OutputPath, languageCode, app.Language.ToString(), dump.Categories.Count, dump.Parameters.Count);
    }

    private static void WriteJsonLf(string path, LabelDump dump)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            JsonSerializer.Serialize(writer, dump, LabelDumpJsonContext.Default.LabelDump);
        }

        string utf8 = Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
        var lf = new StringBuilder(utf8.Length + 1);
        foreach (char c in utf8)
        {
            if (c != '\r')
            {
                lf.Append(c);
            }
        }

        lf.Append('\n');
        File.WriteAllText(path, lf.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }
}

internal sealed record DumpLabelsParams(string OutputPath);

internal sealed record DumpLabelsResult(string OutputPath, string Language, string RevitLanguage, int CategoryCount, int ParameterCount);
#endif
