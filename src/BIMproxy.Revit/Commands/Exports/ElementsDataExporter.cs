// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Tools.Exports;
using BIMproxy.Core.Content;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Exports;
using BIMproxy.Core.Privacy;
using BIMproxy.Revit.Commands.Elements;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Naming;
using BIMproxy.Revit.Parameters;
using ModelText = BIMproxy.Contracts.Model.ModelText;

namespace BIMproxy.Revit.Commands.Exports;

/// <summary>
/// The <c>elements-data</c> export: parameter values of chosen elements as CSV or JSON, one row per element with its id and
/// uniqueId. Text values go through the egress filter (the same anonymization as every response) before they reach the file;
/// numbers are written in the units <c>set_parameters</c> and <c>apply_parameter_table</c> read back (metres, m2, m3, degrees).
/// </summary>
internal sealed class ElementsDataExporter
{
    private const int ProgressStep = 200;

    private readonly CategoryCatalog _categories;
    private readonly ElementParameterResolver _resolver;
    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="categories">Category catalog.</param>
    /// <param name="resolver">Element parameter resolver.</param>
    /// <param name="text">Model text factory.</param>
    public ElementsDataExporter(CategoryCatalog categories, ElementParameterResolver resolver, ModelTextFactory text)
    {
        _categories = categories ?? throw new ArgumentNullException(nameof(categories));
        _resolver = resolver ?? throw new ArgumentNullException(nameof(resolver));
        _text = text ?? throw new ArgumentNullException(nameof(text));
    }

    /// <summary>Gets the file extension of an elements-data export, with the dot.</summary>
    /// <param name="arguments">Validated arguments.</param>
    /// <returns>The extension.</returns>
    public static string Extension(ValidatedExport arguments) => arguments.Json ? ".json" : arguments.Tab ? ".tsv" : ".csv";

    /// <summary>Resolves the category names before any work, so that a wrong name is refused first.</summary>
    /// <param name="arguments">Validated arguments.</param>
    /// <returns>The built-in categories, in request order.</returns>
    public List<BuiltInCategory> ResolveCategories(ValidatedExport arguments)
    {
        var result = new List<BuiltInCategory>(arguments.Categories.Count);
        foreach (string name in arguments.Categories)
        {
            BuiltInCategory category = _categories.ResolveOrThrow(name);
            if (!result.Contains(category))
            {
                result.Add(category);
            }
        }

        return result;
    }

    /// <summary>Writes the file in the staging folder.</summary>
    /// <param name="document">The document.</param>
    /// <param name="arguments">Validated arguments.</param>
    /// <param name="categories">Categories resolved by <see cref="ResolveCategories"/>.</param>
    /// <param name="egress">Egress filter of the call's project.</param>
    /// <param name="staging">Staging folder.</param>
    /// <param name="baseName">File name without extension.</param>
    /// <param name="problems">Receives what could not be exported.</param>
    /// <param name="reportProgress">Progress callback (done, total).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public void Write(
        Document document,
        ValidatedExport arguments,
        IReadOnlyList<BuiltInCategory> categories,
        EgressFilter egress,
        string staging,
        string baseName,
        List<ExportProblem> problems,
        Action<int, int> reportProgress,
        CancellationToken cancellationToken)
    {
        List<Element> elements = CollectElements(document, arguments, categories, problems);
        if (elements.Count == 0)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "There are no elements to export.",
                "Check the categories and element ids (query_elements, list_categories); types are not exported, only instances.");
        }

        if (elements.Count > ExportTools.MaxElements)
        {
            throw new BimproxyException(
                ErrorCodes.LimitExceeded,
                "Too many elements in one export (maximum " + ExportTools.MaxElements.ToString(CultureInfo.InvariantCulture) + ").",
                "Split the export by category, level or element ids.");
        }

        int parameterCount = arguments.Parameters.Count;
        var rows = new List<object?[]>(elements.Count);
        var texts = new List<ModelText>();
        var missing = new int[parameterCount];
        var ambiguous = new int[parameterCount];
        var firstCanonical = new string?[parameterCount];
        var readOnly = new bool[parameterCount];

        // Only a found parameter is cached: a parameter that one element lacks (or finds ambiguous) never hides it on another.
        var resolutions = new Dictionary<(long Category, long Type, int Query), Resolution>();
        var types = new Dictionary<long, ElementType?>();

        for (int e = 0; e < elements.Count; e++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (e % ProgressStep == 0)
            {
                reportProgress(e, elements.Count);
            }

            Element element = elements[e];
            ElementType? type = TypeOf(document, element, types);
            // The full parameter collection is only paid when the cache cannot answer a cell directly.
            List<ParameterSlot>? slots = null;
            Dictionary<(string Id, bool Instance), ParameterSlot>? byKey = null;

            // The names are resolved against the parameters of this element, collected once, and only when the cache cannot answer.
            ParameterScope? scope = null;
            long categoryId = element.Category is { } category ? RevitElements.ToInt64(category.Id) : -1L;
            long typeId = element.GetTypeId() is { } id ? RevitElements.ToInt64(id) : -1L;
            var cells = new object?[parameterCount];
            for (int p = 0; p < parameterCount; p++)
            {
                ParameterSlot? found = null;
                if (resolutions.TryGetValue((categoryId, typeId, p), out Resolution? cached))
                {
                    found = ElementParameterResolver.TryLookupSlot(element, type, cached.CanonicalId, cached.IsInstance);
                    if (found is null)
                    {
                        slots ??= ElementParameterResolver.CollectAll(element, type);
                        byKey ??= IndexSlots(slots);
                        _ = byKey.TryGetValue((cached.CanonicalId, cached.IsInstance), out found);
                    }
                }

                if (found is null)
                {
                    slots ??= ElementParameterResolver.CollectAll(element, type);
                    scope ??= _resolver.CreateScope(element, type, slots);
                    try
                    {
                        List<ParameterSlot> resolved = _resolver.ResolveRequested(scope, [arguments.Parameters[p]]);
                        found = resolved.FirstOrDefault(static s => s.IsInstance) ?? resolved[0];
                        resolutions[(categoryId, typeId, p)] = new Resolution(found.CanonicalId, found.IsInstance);
                    }
                    catch (BimproxyException ex)
                    {
                        // Unknown or ambiguous on this element: the cell stays empty and the export reports it, each case on its own.
                        if (ex.Code == ErrorCodes.AmbiguousName)
                        {
                            ambiguous[p]++;
                        }
                        else
                        {
                            missing[p]++;
                        }
                    }
                }

                if (found is not null)
                {
                    firstCanonical[p] ??= found.CanonicalId;
                    readOnly[p] |= found.Parameter.IsReadOnly;
                    cells[p] = ReadCell(document, found.Parameter, texts);
                }
            }

            rows.Add(cells);
        }

        reportProgress(elements.Count, elements.Count);

        // Two names that are the same parameter give one column (the first), so that a table never carries a value twice.
        var columns = new List<int>(parameterCount);
        var byCanonical = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int p = 0; p < parameterCount; p++)
        {
            if (firstCanonical[p] is { } canonical && byCanonical.TryGetValue(canonical, out int earlier))
            {
                problems.Add(new ExportProblem(
                    null,
                    "Parameter '" + arguments.Parameters[p] + "' is the same parameter as '" + arguments.Parameters[earlier] + "': its column was left out."));
                continue;
            }

            if (firstCanonical[p] is { } first)
            {
                byCanonical[first] = p;
            }

            columns.Add(p);
        }

        // The text of every cell is anonymized as a whole batch, like the fields of one response.
        IReadOnlyList<string> rendered = egress.RenderForFile(texts, cancellationToken);

        int masked = 0;
        foreach (string cell in rendered)
        {
            if (cell.StartsWith(Aliases.MaskPrefix, StringComparison.Ordinal))
            {
                masked++;
            }
        }

        if (masked > 0)
        {
            problems.Add(new ExportProblem(
                null,
                masked.ToString(CultureInfo.InvariantCulture) + " text cell(s) were masked by the privacy level: the file holds '" + Aliases.MaskPrefix
                + "...' placeholders for them, which apply_parameter_table refuses to write back."));
        }

        foreach (int p in columns)
        {
            if (missing[p] > 0)
            {
                problems.Add(new ExportProblem(
                    null,
                    "Parameter '" + arguments.Parameters[p] + "' was not found on " + missing[p].ToString(CultureInfo.InvariantCulture)
                    + " of " + elements.Count.ToString(CultureInfo.InvariantCulture) + " element(s): those cells are empty."));
            }

            if (ambiguous[p] > 0)
            {
                problems.Add(new ExportProblem(
                    null,
                    "Parameter '" + arguments.Parameters[p] + "' is ambiguous on " + ambiguous[p].ToString(CultureInfo.InvariantCulture)
                    + " of " + elements.Count.ToString(CultureInfo.InvariantCulture) + " element(s): those cells are empty; use a built-in id or a GUID."));
            }
        }

        List<string> readOnlyNames = columns.Where(p => readOnly[p]).Select(p => "'" + arguments.Parameters[p] + "'").ToList();
        if (readOnlyNames.Count > 0)
        {
            problems.Add(new ExportProblem(
                null,
                "Read-only parameter(s) " + string.Join(", ", readOnlyNames) + ": the columns are kept to be read; apply_parameter_table ignores them while the value is unchanged and refuses a changed value."));
        }

        string path = Path.Combine(staging, baseName + Extension(arguments));
        if (arguments.Json)
        {
            File.WriteAllBytes(path, BuildJson(elements, arguments, columns, rows, rendered));
        }
        else
        {
            // UTF-8 with a byte order mark so that spreadsheets show accents correctly.
            File.WriteAllText(path, BuildCsv(elements, arguments, columns, rows, rendered), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        }
    }

    private static Dictionary<(string Id, bool Instance), ParameterSlot> IndexSlots(List<ParameterSlot> slots)
    {
        var byKey = new Dictionary<(string Id, bool Instance), ParameterSlot>();
        foreach (ParameterSlot slot in slots)
        {
            if (!byKey.ContainsKey((slot.CanonicalId, slot.IsInstance)))
            {
                byKey[(slot.CanonicalId, slot.IsInstance)] = slot;
            }
        }

        return byKey;
    }

    private static List<Element> CollectElements(
        Document document,
        ValidatedExport arguments,
        IReadOnlyList<BuiltInCategory> categories,
        List<ExportProblem> problems)
    {
        var seen = new HashSet<long>();
        var elements = new List<Element>();

        foreach (BuiltInCategory category in categories)
        {
            using var collector = new FilteredElementCollector(document);
            foreach (Element element in collector.OfCategory(category).WhereElementIsNotElementType())
            {
                if (seen.Add(RevitElements.ToInt64(element.Id)))
                {
                    elements.Add(element);
                }

                if (elements.Count > ExportTools.MaxElements)
                {
                    return elements;
                }
            }
        }

        int notFound = 0;
        foreach (long id in arguments.ElementIds)
        {
            Element? element = document.GetElement(new ElementId(id));
            if (element is null || element is ElementType)
            {
                notFound++;
                continue;
            }

            if (seen.Add(id))
            {
                elements.Add(element);
            }
        }

        if (notFound > 0)
        {
            problems.Add(new ExportProblem(null, notFound.ToString(CultureInfo.InvariantCulture) + " element id(s) are not elements of this document (or are types) and were left out."));
        }

        elements.Sort(static (a, b) => RevitElements.ToInt64(a.Id).CompareTo(RevitElements.ToInt64(b.Id)));
        return elements;
    }

    private static ElementType? TypeOf(Document document, Element element, Dictionary<long, ElementType?> cache)
    {
        ElementId typeId = element.GetTypeId();
        if (typeId is null || typeId == ElementId.InvalidElementId)
        {
            return null;
        }

        long key = RevitElements.ToInt64(typeId);
        if (!cache.TryGetValue(key, out ElementType? type))
        {
            type = document.GetElement(typeId) as ElementType;
            cache[key] = type;
        }

        return type;
    }

    private object? ReadCell(Document document, Parameter parameter, List<ModelText> texts)
    {
        if (!parameter.HasValue)
        {
            return null;
        }

        switch (parameter.StorageType)
        {
            case StorageType.String:
                string? raw = parameter.AsString();
                if (string.IsNullOrEmpty(raw))
                {
                    return null;
                }

                texts.Add(_text.Create(raw, DataClass.FreeText));
                return new TextRef(texts.Count - 1);

            case StorageType.Integer:
                return (long)parameter.AsInteger();

            case StorageType.Double:
                double internalValue = parameter.AsDouble();
                if (double.IsNaN(internalValue) || double.IsInfinity(internalValue))
                {
                    return null;
                }

                // Full precision of the converted value: the round trip must not lose digits.
                return SetParametersHandler.ResolveTableUnit(document, parameter) is { } unit
                    ? UnitUtils.ConvertFromInternalUnits(internalValue, unit)
                    : internalValue;

            case StorageType.ElementId:
                long target = RevitElements.ToInt64(parameter.AsElementId());
                return target > 0 ? target : null;

            default:
                return null;
        }
    }

    private static string BuildCsv(List<Element> elements, ValidatedExport arguments, List<int> columns, List<object?[]> rows, IReadOnlyList<string> rendered)
    {
        int parameterCount = columns.Count;
        var csv = new CsvWriter(arguments.Tab ? '\t' : ',');
        var header = new List<string?>(parameterCount + 2) { "id", "uniqueId" };
        header.AddRange(columns.Select(p => arguments.Parameters[p]));
        csv.AddTextRow(header);

        var flags = new bool[parameterCount + 2];
        for (int r = 0; r < rows.Count; r++)
        {
            var cells = new string?[parameterCount + 2];
            cells[0] = RevitElements.ToInt64(elements[r].Id).ToString(CultureInfo.InvariantCulture);
            cells[1] = elements[r].UniqueId;
            for (int p = 0; p < parameterCount; p++)
            {
                object? cell = rows[r][columns[p]];
                flags[p + 2] = cell is TextRef;
                cells[p + 2] = cell switch
                {
                    null => null,
                    TextRef text => rendered[text.Index],
                    double number => number.ToString("R", CultureInfo.InvariantCulture),
                    long integer => integer.ToString(CultureInfo.InvariantCulture),
                    _ => null,
                };
            }

            csv.AddMixedRow(cells, flags);
        }

        return csv.ToString();
    }

    private static byte[] BuildJson(List<Element> elements, ValidatedExport arguments, List<int> columns, List<object?[]> rows, IReadOnlyList<string> rendered)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            writer.WriteStartArray("elements");
            for (int r = 0; r < rows.Count; r++)
            {
                writer.WriteStartObject();
                writer.WriteNumber("id", RevitElements.ToInt64(elements[r].Id));
                writer.WriteString("uniqueId", elements[r].UniqueId);
                writer.WriteStartObject("values");
                foreach (int p in columns)
                {
                    switch (rows[r][p])
                    {
                        case TextRef text:
                            // The same guard as the CSV: apply_parameter_table removes it, so the value comes back exactly.
                            writer.WriteString(arguments.Parameters[p], CsvWriter.AddFormulaGuard(rendered[text.Index]));
                            break;
                        case double number:
                            writer.WriteNumber(arguments.Parameters[p], number);
                            break;
                        case long integer:
                            writer.WriteNumber(arguments.Parameters[p], integer);
                            break;
                        default:
                            writer.WriteNull(arguments.Parameters[p]);
                            break;
                    }
                }

                writer.WriteEndObject();
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        return stream.ToArray();
    }

    private sealed record Resolution(string CanonicalId, bool IsInstance);

    private readonly record struct TextRef(int Index);
}
