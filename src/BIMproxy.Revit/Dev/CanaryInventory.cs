// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

#if DEBUG
using System;
using System.IO;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Autodesk.Revit.DB;
using BIMproxy.Revit.Compatibility;

namespace BIMproxy.Revit.Dev;

/// <summary>Arguments of the DEBUG method <c>canaryInventory</c>.</summary>
internal sealed record CanaryInventoryParams(string? Action, string? Path, string? ActivatePath = null, int MaxPerCategory = 30, string? Level = null, IReadOnlyList<long>? ViewIds = null);

/// <summary>One canary of the dictionary.</summary>
internal sealed record CanaryEntry(string Token, long ElementId, string Source, string Kind, string Category, string? BuiltInCategory = null);

/// <summary>Result of <c>canaryInventory</c>.</summary>
internal sealed record CanaryInventoryResult(
    string? DocumentId,
    IReadOnlyList<CanaryEntry> Canaries,
    int Planted,
    int Skipped,
    IReadOnlyDictionary<string, int> SkippedBy,
    bool Closed = false,
    string? PreviousLevel = null,
    long? ActiveViewId = null,
    string? ActiveViewName = null);

/// <summary>Plants a distinct canary in every writable text of an open working copy.</summary>
internal static class CanaryInventory
{
    /// <summary>The identity fields keep the canaries of the older leak tests, followed by the token.</summary>
    public const string NoBuiltInCategory = "none";

    private static readonly Dictionary<BuiltInParameter, string> LegacyCanaries = new()
    {
        [BuiltInParameter.PROJECT_NAME] = "Canary Tower ",
        [BuiltInParameter.CLIENT_NAME] = "Canary Client SA ",
        [BuiltInParameter.PROJECT_ADDRESS] = "1 rue du Canari 75001 Paris ",
        [BuiltInParameter.PROJECT_AUTHOR] = "Jean Canari ",
    };

    private static readonly HashSet<BuiltInParameter> PeopleParameters =
    [
        BuiltInParameter.PROJECT_AUTHOR,
        BuiltInParameter.SHEET_DRAWN_BY,
        BuiltInParameter.SHEET_CHECKED_BY,
        BuiltInParameter.SHEET_DESIGNED_BY,
        BuiltInParameter.SHEET_APPROVED_BY,
        BuiltInParameter.PROJECT_REVISION_REVISION_ISSUED_BY,
        BuiltInParameter.PROJECT_REVISION_REVISION_ISSUED_TO,
    ];

    // Last write attempted, kept on disk so that a native crash of Revit names its culprit; one file per Revit process.
    private static readonly string TracePath = TraceFile();

    /// <summary>Plants the canaries in one transaction that is committed (the document is never saved).</summary>
    public static CanaryInventoryResult Plant(Document document, int maxPerCategory, string? documentId)
    {
        var state = new State(document);
        int cap = Math.Max(1, maxPerCategory);

        RunGuarded(state, "project information", () => PlantProjectInformation(state));
        foreach (IGrouping<string, Element> group in CollectElements(document).GroupBy(CategoryNameOf, StringComparer.Ordinal))
        {
            foreach (Element element in group.Take(cap))
            {
                // One transaction per element: a failure rolls back this element only and is recorded.
                RunGuarded(state, "element", () => PlantElement(state, element, group.Key));
            }
        }

        RunGuarded(state, "schedules and notes", () => PlantSchedulesAndNotes(state, cap));
        List<CanaryEntry> canaries = [.. state.Canaries.Select(c => c with { BuiltInCategory = BuiltInCategoryOf(document, c.ElementId) })];
        return new CanaryInventoryResult(documentId, canaries, canaries.Count, state.SkippedTotal, state.SkippedBy, false);
    }

    private static string? BuiltInCategoryOf(Document document, long elementId)
    {
        Element? element = document.GetElement(new ElementId(elementId));
        if (element is null)
        {
            return null;
        }

        return element.Category is { } category && category.BuiltInCategory != BuiltInCategory.INVALID
            ? category.BuiltInCategory.ToString()
            : NoBuiltInCategory;
    }

    /// <summary>Runs one planting step in its own transaction.</summary>
    private static void RunGuarded(State state, string what, Action body)
    {
        int before = state.Canaries.Count;
        var guard = new RollBackOnFailure();
        // The inventory looks for "canar" in every response: the planting name must not contain it.
        using var transaction = new Transaction(state.Document, "BIMproxy dev: leak inventory planting");
        FailureHandlingOptions options = transaction.GetFailureHandlingOptions();
        _ = options.SetFailuresPreprocessor(guard);
        _ = options.SetForcedModalHandling(false);
        _ = options.SetClearAfterRollback(true);
        transaction.SetFailureHandlingOptions(options);
        bool committed = false;
        try
        {
            _ = transaction.Start();
            body();
            committed = transaction.Commit() == TransactionStatus.Committed && !guard.RolledBack;
        }
        catch (Exception ex) when (ex is Autodesk.Revit.Exceptions.ApplicationException or InvalidOperationException or ArgumentException or System.Runtime.InteropServices.SEHException)
        {
            state.Skip("not planted (" + what + "): " + ex.GetType().Name);
        }
        finally
        {
            if (transaction.GetStatus() == TransactionStatus.Started)
            {
                _ = transaction.RollBack();
            }
        }

        if (!committed)
        {
            if (state.Canaries.Count > before)
            {
                state.Canaries.RemoveRange(before, state.Canaries.Count - before);
            }

            state.Skip("not planted (" + what + "): rolled back by a Revit failure");
        }
    }

    private sealed class RollBackOnFailure : IFailuresPreprocessor
    {
        public bool RolledBack { get; private set; }

        public FailureProcessingResult PreprocessFailures(FailuresAccessor failuresAccessor)
        {
            foreach (FailureMessageAccessor message in failuresAccessor.GetFailureMessages())
            {
                if (message.GetSeverity() == FailureSeverity.Warning)
                {
                    failuresAccessor.DeleteWarning(message);
                }
                else
                {
                    RolledBack = true;
                    return FailureProcessingResult.ProceedWithRollBack;
                }
            }

            return FailureProcessingResult.Continue;
        }
    }
    private static IEnumerable<Element> CollectElements(Document document)
    {
        // Instances first (a bounded sample per category), then every type.
        IEnumerable<Element> instances = new FilteredElementCollector(document).WhereElementIsNotElementType().ToElements();
        IEnumerable<Element> types = new FilteredElementCollector(document).WhereElementIsElementType().ToElements();
        return instances.Concat(types)
            .Where(e => e is not ProjectInfo && e.IsValidObject)
            .OrderBy(e => RevitElements.ToInt64(e.Id));
    }

    private static string CategoryNameOf(Element element)
    {
        string name = element.Category?.Name ?? "(no category)";
        // Instances and types of a category are sampled separately, so the types of a category are not crowded out.
        return element is ElementType ? name + " [type]" : name;
    }

    private static void PlantProjectInformation(State state)
    {
        ProjectInfo? info = state.Document.ProjectInformation;
        if (info is null)
        {
            state.Skip("no project information");
            return;
        }

        foreach (Parameter parameter in info.Parameters.Cast<Parameter>().ToList())
        {
            BuiltInParameter builtIn = BuiltInOf(parameter);
            string kind = builtIn == BuiltInParameter.PROJECT_ADDRESS ? "Address" : PeopleParameters.Contains(builtIn) ? "Person" : "ProjectIdentity";
            _ = TryPlant(state, info, parameter, kind, "Project Information", LegacyCanaries.TryGetValue(builtIn, out string? legacy) ? legacy : string.Empty);
        }
    }

    private static void PlantElement(State state, Element element, string category)
    {
        string? originalName = SafeName(element);
        bool namePlanted = false;
        IList<Parameter> parameters;
        try
        {
            parameters = element.Parameters.Cast<Parameter>().ToList();
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException)
        {
            state.Skip("parameters unavailable");
            return;
        }

        foreach (Parameter parameter in parameters)
        {
            BuiltInParameter builtIn = BuiltInOf(parameter);
            string kind = PeopleParameters.Contains(builtIn) ? "Person" : "FreeText";
            string? token = TryPlant(state, element, parameter, kind, category, string.Empty);
            if (token is not null && string.Equals(SafeName(element), token, StringComparison.Ordinal))
            {
                // The parameter is the name of the element (level name, type name, view name, sheet name...).
                state.Canaries[^1] = state.Canaries[^1] with { Kind = "Name" };
                namePlanted = true;
            }
        }

        if (!namePlanted && originalName is not null && CanRename(element))
        {
            string token = state.NextToken();
            Trace(category + " #" + RevitElements.ToInt64(element.Id) + " Name");
            try
            {
                element.Name = token;
                if (string.Equals(SafeName(element), token, StringComparison.Ordinal))
                {
                    state.Canaries.Add(new CanaryEntry(token, RevitElements.ToInt64(element.Id), "name", "Name", category));
                }
                else
                {
                    state.Skip("name: not applied");
                }
            }
            catch (Exception ex) when (ex is Autodesk.Revit.Exceptions.ApplicationException or InvalidOperationException or ArgumentException)
            {
                state.Skip("name: " + ex.GetType().Name);
            }
        }
    }

    private static void PlantSchedulesAndNotes(State state, int cap)
    {
        Document document = state.Document;
        foreach (ViewSchedule schedule in new FilteredElementCollector(document).OfClass(typeof(ViewSchedule)).Cast<ViewSchedule>().Where(s => !s.IsTemplate).Take(cap))
        {
            ScheduleDefinition definition;
            try
            {
                definition = schedule.Definition;
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException)
            {
                state.Skip("schedule definition unavailable");
                continue;
            }

            for (int i = 0; i < definition.GetFieldCount(); i++)
            {
                try
                {
                    ScheduleField field = definition.GetField(i);
                    string token = state.NextToken();
                    field.ColumnHeading = token;
                    state.Canaries.Add(new CanaryEntry(token, RevitElements.ToInt64(schedule.Id), "schedule column heading", "Name", "Schedules"));
                }
                catch (Exception ex) when (ex is Autodesk.Revit.Exceptions.ApplicationException or InvalidOperationException or ArgumentException)
                {
                    state.Skip("schedule heading: " + ex.GetType().Name);
                }
            }
        }

        foreach (TextNote note in new FilteredElementCollector(document).OfClass(typeof(TextNote)).Cast<TextNote>().Take(cap))
        {
            string token = state.NextToken();
            try
            {
                note.Text = token;
                state.Canaries.Add(new CanaryEntry(token, RevitElements.ToInt64(note.Id), "text note", "FreeText", "Text Notes"));
            }
            catch (Exception ex) when (ex is Autodesk.Revit.Exceptions.ApplicationException or InvalidOperationException or ArgumentException)
            {
                state.Skip("text note: " + ex.GetType().Name);
            }
        }

        // Keynote and tag texts live in files and families outside the model.
        state.Skip("keynote and tag texts: stored outside the model file");
    }

    /// <summary>Writes a fresh canary in a text parameter; returns the token.</summary>
    private static string? TryPlant(State state, Element owner, Parameter parameter, string kind, string category, string prefix)
    {
        BuiltInParameter builtInParameter = BuiltInOf(parameter);
        if (parameter.StorageType != StorageType.String)
        {
            return null;
        }

        if (!PlantableParameters.IsPlantable(true, parameter.IsReadOnly, builtInParameter == BuiltInParameter.INVALID ? null : builtInParameter.ToString(), out string? excluded))
        {
            state.Skip(excluded!);
            return null;
        }

        string token = state.NextToken();
        Trace(category + " #" + RevitElements.ToInt64(owner.Id) + " " + SourceOf(parameter) + " (" + parameter.Definition?.Name + ")");
        try
        {
            if (!parameter.Set(prefix + token))
            {
                state.Skip("parameter refused the value");
                return null;
            }
        }
        catch (Exception ex) when (ex is Autodesk.Revit.Exceptions.ApplicationException or InvalidOperationException or ArgumentException)
        {
            state.Skip("parameter: " + ex.GetType().Name);
            return null;
        }

        state.Canaries.Add(new CanaryEntry(token, RevitElements.ToInt64(owner.Id), SourceOf(parameter), kind, category));
        return token;
    }

    private static BuiltInParameter BuiltInOf(Parameter parameter) =>
        parameter.Definition is InternalDefinition internalDefinition ? internalDefinition.BuiltInParameter : BuiltInParameter.INVALID;

    private static string SourceOf(Parameter parameter)
    {
        if (parameter.IsShared)
        {
            return parameter.GUID.ToString("D", CultureInfo.InvariantCulture);
        }

        BuiltInParameter builtIn = BuiltInOf(parameter);
        return builtIn != BuiltInParameter.INVALID ? builtIn.ToString() : "param:" + parameter.Definition?.Name;
    }

    private static void Trace(string line) => File.WriteAllText(TracePath, line);

    private static string TraceFile()
    {
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        return Path.Combine(Path.GetTempPath(), "bimproxy-canary-trace-" + process.Id.ToString(CultureInfo.InvariantCulture) + ".txt");
    }

    private static string? SafeName(Element element)
    {
        try
        {
            return element.Name;
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException)
        {
            return null;
        }
    }

    // Kinds of element whose name must not be written: links keep their file.
    private static bool CanRename(Element element) =>
        element is not (RevitLinkType or RevitLinkInstance or CADLinkType or ImportInstance or ImageType or ImageInstance or Family);

    private sealed class State(Document document)
    {
        private int _counter;
        private int _skipped;
        private readonly Dictionary<string, int> _skippedBy = new(StringComparer.Ordinal);

        public Document Document { get; } = document;

        public List<CanaryEntry> Canaries { get; } = [];

        public int SkippedTotal => _skipped;

        public IReadOnlyDictionary<string, int> SkippedBy => _skippedBy;

        public string NextToken() => TokenOf(_counter++);

        public void Skip(string reason)
        {
            _skipped++;
            _skippedBy[reason] = _skippedBy.TryGetValue(reason, out int count) ? count + 1 : 1;
        }

        // The same rule as CanaryInventoryRules.Token in the tests: ZQ + five base-36 digits + QZ.
        private static string TokenOf(int counter)
        {
            const string digits = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ";
            var chars = new char[5];
            int value = counter;
            for (int i = 4; i >= 0; i--)
            {
                chars[i] = digits[value % 36];
                value /= 36;
            }

            return "ZQ" + new string(chars) + "QZ";
        }
    }
}
#endif
