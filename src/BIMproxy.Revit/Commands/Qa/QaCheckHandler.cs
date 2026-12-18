// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Qa;
using BIMproxy.Core.Analysis;
using BIMproxy.Core.Content;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Paging;
using BIMproxy.Core.Rules;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.Commands.Analysis;
using BIMproxy.Revit.Commands.Views;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Naming;
using BIMproxy.Revit.Parameters;
using BIMproxy.Revit.Rules;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Qa;

/// <summary>Handler for <c>qa_check</c> (qa, Read): model quality checks with suggested fixes.</summary>
public sealed class QaCheckHandler : RevitToolHandler<QaCheckRequest, QaCheckResult>
{
    private const string Summary = "summary";
    private const string Warnings = "warnings";
    private const string Rooms = "rooms";
    private const string DuplicateMarks = "duplicate_marks";
    private const string WithoutLevel = "elements_without_level";
    private const string UnusedTypes = "unused_types";
    private const string ViewsNotOnSheets = "views_not_on_sheets";
    private const string EmptyParameters = "empty_parameters";
    private const string UnloadedLinks = "unloaded_links";
    private const string Naming = "naming";
    private const string RequiredParameters = "required_parameters";
    private const string LastWriteCheck = "last_write";

    private static readonly BuiltInCategory[] LevelBasedCategories =
    [
        BuiltInCategory.OST_Walls, BuiltInCategory.OST_Doors, BuiltInCategory.OST_Windows, BuiltInCategory.OST_Floors,
        BuiltInCategory.OST_Ceilings, BuiltInCategory.OST_Roofs, BuiltInCategory.OST_Rooms, BuiltInCategory.OST_Furniture,
        BuiltInCategory.OST_StructuralColumns, BuiltInCategory.OST_Columns, BuiltInCategory.OST_Stairs, BuiltInCategory.OST_GenericModel,
    ];

    private readonly Paginator _paginator;
    private readonly ModelTextFactory _text;
    private readonly CategoryCatalog _categories;
    private readonly ElementParameterResolver _parameters;
    private readonly ProjectRulesProvider _rules;

    /// <summary>Initializes a new instance.</summary>
    public QaCheckHandler(ToolHandlerServices services, Paginator paginator, ModelTextFactory text, CategoryCatalog categories, ElementParameterResolver parameters, ProjectRulesProvider rules)
        : base(services)
    {
        _rules = rules;
        _paginator = paginator;
        _text = text;
        _categories = categories;
        _parameters = parameters;
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => QaCheckTool.Descriptor;

    /// <inheritdoc />
    protected override JsonTypeInfo<QaCheckRequest> RequestTypeInfo => ContractsJsonContext.Default.QaCheckRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<QaCheckResult>> ResponseTypeInfo => ContractsJsonContext.Default.ToolResponseQaCheckResult;

    /// <inheritdoc />
    protected override QaCheckResult Execute(ToolCall<QaCheckRequest> toolCall)
    {
        PageWindow window = _paginator.GetWindow(toolCall.Request);
        Document document = toolCall.Document.Document;
        QaCheckRequest request = toolCall.Request;

        if (string.Equals(request.Check, Summary, StringComparison.Ordinal))
        {
            RejectWarningFilters(request);
            List<string> checks = [Warnings, Rooms, DuplicateMarks, WithoutLevel, UnusedTypes, ViewsNotOnSheets, UnloadedLinks];
            if (_rules.Get(document)?.IsValid == true)
            {
                checks.Add(Naming);
                checks.Add(RequiredParameters);
            }

            List<QaCount> counts = checks.Select(c => new QaCount(c, c == Warnings ? WarningCandidates(document, WarningFilterOf(document, new QaCheckRequest { Check = Warnings }), toolCall.CancellationToken).Count : Run(document, c, request with { Category = null }, toolCall.CancellationToken).Count)).ToList();
            return new QaCheckResult(Summary, counts.Sum(c => c.Count), counts, [], null);
        }

        if (string.Equals(request.Check, LastWriteCheck, StringComparison.Ordinal))
        {
            return CheckLastWrite(toolCall, document, window);
        }

        if (string.Equals(request.Check, Warnings, StringComparison.Ordinal))
        {
            return CheckWarnings(document, request, window, toolCall.CancellationToken);
        }

        RejectWarningFilters(request);
        List<QaIssue> issues = Run(document, request.Check, request, toolCall.CancellationToken);
        Page<QaIssue> page = Paginator.Paginate(issues, window, i => i);
        return new QaCheckResult(request.Check, issues.Count, [], page.Items, page.NextCursor);
    }

    private List<QaIssue> Run(Document document, string check, QaCheckRequest request, CancellationToken cancellationToken) => check switch
    {
        Warnings => throw new InvalidOperationException("The warnings check is paged by CheckWarnings."),
        Rooms => CheckRooms(document),
        DuplicateMarks => CheckDuplicateMarks(document, request.Category),
        WithoutLevel => CheckWithoutLevel(document),
        UnusedTypes => CheckUnusedTypes(document),
        ViewsNotOnSheets => CheckViewsNotOnSheets(document),
        EmptyParameters => CheckEmptyParameters(document, request, cancellationToken),
        UnloadedLinks => CheckUnloadedLinks(document),
        Naming => CheckNaming(document, RulesOrThrow(document)),
        RequiredParameters => CheckRequiredParameters(document, RulesOrThrow(document), cancellationToken),
        _ => throw new BimproxyException(
            ErrorCodes.InvalidArguments,
            "Unknown check.",
            "Use summary, warnings, rooms, duplicate_marks, elements_without_level, unused_types, views_not_on_sheets, empty_parameters, unloaded_links, naming, required_parameters or last_write."),
    };

    private QaCheckResult CheckLastWrite(ToolCall<QaCheckRequest> toolCall, Document document, PageWindow window)
    {
        LastWriteReport? report = Services.Safety?.LastWrite.Current;
        if (report is null)
        {
            return new QaCheckResult(LastWriteCheck, 0, [], [], null);
        }

        if (!string.Equals(report.DocumentId, toolCall.Document.Id, StringComparison.Ordinal))
        {
            toolCall.Warn("last_write_other_document", "The last write of this session targeted another document: call list_documents and pass its documentId.");
            return new QaCheckResult(LastWriteCheck, 0, [], [], null);
        }

        var issues = new List<QaIssue>(report.Failures.Count);
        foreach (LastWriteFailure failure in report.Failures.OrderBy(f => f.Step ?? 0))
        {
            // Elements of a rolled-back write may not exist any more (or the ids be reused)
            Element? element = failure.Handled && report.Outcome == LastWriteLog.Applied && failure.ElementIds.Count > 0
                ? document.GetElement(new ElementId(failure.ElementIds[0]))
                : null;
            string ids = failure.ElementIds.Count == 0
                ? string.Empty
                : " (elements: " + string.Join(", ", failure.ElementIds.Select(id => id.ToString(CultureInfo.InvariantCulture))) + ")";
            issues.Add(new QaIssue(
                element is null ? null : RevitElements.ToRef(element),
                failure.Kept ? "revit_warning_kept" : failure.Handled ? "revit_warning_handled" : "revit_failure_blocking",
                _text.Create((failure.Step is { } step ? "step " + step.ToString(CultureInfo.InvariantCulture) + ": " : string.Empty) + failure.Description + ids, DataClass.FreeText),
                null,
                failure.Kept
                    ? "Revit raised this warning and the change was kept, as for a user; check the elements and fix them if the result looks wrong."
                    : failure.Handled
                        ? "BIMproxy removed this warning and the change was kept; check the elements and fix them if the result looks wrong."
                        : "Revit refused the change and BIMproxy rolled it back; correct the arguments (see the elements) and retry."));
        }

        Page<QaIssue> page = Paginator.Paginate(issues, window, i => i);
        var info = new QaLastWrite(
            report.Tool,
            report.CallId,
            report.Outcome,
            report.ErrorCode,
            report.AtUtc.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture));
        return new QaCheckResult(LastWriteCheck, issues.Count, [], page.Items, page.NextCursor, info);
    }

    private static void RejectWarningFilters(QaCheckRequest request)
    {
        if (request.Ids is not null || request.Box is not null || request.FailureNames is not null)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'ids', 'box' and 'failureNames' only filter the 'warnings' check.",
                "Use check 'warnings', or remove these arguments.");
        }
    }

    private static WarningFilter WarningFilterOf(Document document, QaCheckRequest request)
    {
        WarningFilter.ValidateIds(request.Ids);

        List<string>? names = null;
        if (request.FailureNames is { Count: > 0 } requested)
        {
            names = [];
            foreach (string name in requested)
            {
                names.Add(RevitFailureNames.Current.Canonical(name) ?? throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "Unknown failure name.",
                    "Use a 'failureName' returned by a warning; closest: " + string.Join(", ", RevitFailureNames.Current.Closest(name, 3)) + "."));
            }
        }
        else if (request.FailureNames is not null)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'failureNames' takes 1 to 20 names.", "Use 'failureName' values returned by warnings.");
        }

        AnalysisBox? zone = null;
        if (request.Box is { } box)
        {
            Transform toInternal = AnalysisSupport.ProjectToInternal(document);
            XYZ a = AnalysisSupport.ToInternal(toInternal, AnalysisRules.ValidatePoint(box.Min, "box.min"));
            XYZ b = AnalysisSupport.ToInternal(toInternal, AnalysisRules.ValidatePoint(box.Max, "box.max"));
            zone = WarningFilter.ZoneOf((a.X, a.Y, a.Z), (b.X, b.Y, b.Z));
        }

        // The box of an element is read once, whatever the number of warnings that involve it.
        return new WarningFilter(
            request.Ids,
            zone,
            names,
            id => document.GetElement(new ElementId(id)) is { } element ? AnalysisSupport.GetBox(element) : null);
    }

    private static List<WarningCandidate> WarningCandidates(Document document, WarningFilter filter, CancellationToken cancellationToken)
    {
        var candidates = new List<WarningCandidate>();
        foreach (FailureMessage warning in document.GetWarnings())
        {
            cancellationToken.ThrowIfCancellationRequested();
            Guid failureId = warning.GetFailureDefinitionId().Guid;
            string? name = RevitFailureNames.Current.NameOf(failureId);
            long[] ids = warning.GetFailingElements().Concat(warning.GetAdditionalElements())
                .Where(id => id is not null && id != ElementId.InvalidElementId)
                .Select(RevitElements.ToInt64)
                .Distinct()
                .OrderBy(id => id)
                .ToArray();
            if (filter.Matches(name, ids))
            {
                candidates.Add(new WarningCandidate(warning, failureId, name, ids));
            }
        }

        // Stable pages: failure name (the failure id when it has none), then the lowest element id.
        return candidates
            .OrderBy(c => c.Name ?? c.FailureId.ToString("D"), StringComparer.Ordinal)
            .ThenBy(c => c.Ids.Length == 0 ? long.MaxValue : c.Ids[0])
            .ThenBy(c => c.FailureId)
            .ToList();
    }

    private QaCheckResult CheckWarnings(Document document, QaCheckRequest request, PageWindow window, CancellationToken cancellationToken)
    {
        List<WarningCandidate> candidates = WarningCandidates(document, WarningFilterOf(document, request), cancellationToken);
        Page<QaIssue> page = Paginator.Paginate(candidates, window, c => ToIssue(document, c));
        return new QaCheckResult(Warnings, candidates.Count, [], page.Items, page.NextCursor);
    }

    private QaIssue ToIssue(Document document, WarningCandidate candidate)
    {
        Element? first = candidate.Ids.Length == 0 ? null : document.GetElement(new ElementId(candidate.Ids[0]));
        return new QaIssue(
            first is null ? null : RevitElements.ToRef(first),
            "revit_warning",
            _text.Create(candidate.Warning.GetDescriptionText(), DataClass.FreeText),
            null,
            "Review the warning in Revit (Manage > Warnings); its elements are listed, read them with get_element.",
            candidate.FailureId.ToString("D"),
            candidate.Name,
            candidate.Ids.Take(QaIssue.MaxElements).ToArray(),
            candidate.Ids.Length);
    }

    private sealed record WarningCandidate(FailureMessage Warning, Guid FailureId, string? Name, long[] Ids);

    private static List<QaIssue> CheckRooms(Document document)
    {
        using var collector = new FilteredElementCollector(document);
        var issues = new List<QaIssue>();
        foreach (Room room in collector.OfCategory(BuiltInCategory.OST_Rooms).WhereElementIsNotElementType().OfType<Room>())
        {
            if (room.Location is null)
            {
                issues.Add(new QaIssue(RevitElements.ToRef(room), "room_not_placed", null, "delete_elements", "Delete the unplaced room, or place it in Revit."));
            }
            else if (room.Area <= 0)
            {
                issues.Add(new QaIssue(RevitElements.ToRef(room), "room_not_enclosed", null, "create_wall", "Close the room with walls or room separation lines, or delete it."));
            }
        }

        return issues;
    }

    private List<QaIssue> CheckDuplicateMarks(Document document, string? category)
    {
        using var collector = new FilteredElementCollector(document);
        FilteredElementCollector scoped = collector.WhereElementIsNotElementType();
        if (!string.IsNullOrWhiteSpace(category))
        {
            scoped = scoped.OfCategory(_categories.ResolveOrThrow(category!));
        }

        var groups = new Dictionary<(long Category, string Mark), List<Element>>();
        foreach (Element element in scoped)
        {
            string? mark = element.Category is null ? null : element.get_Parameter(BuiltInParameter.ALL_MODEL_MARK)?.AsString();
            if (string.IsNullOrWhiteSpace(mark))
            {
                continue;
            }

            var key = (RevitElements.ToInt64(element.Category!.Id), mark!);
            if (!groups.TryGetValue(key, out List<Element>? list))
            {
                groups[key] = list = [];
            }

            list.Add(element);
        }

        return groups
            .Where(g => g.Value.Count > 1)
            .OrderBy(g => g.Key.Category).ThenBy(g => g.Key.Mark, StringComparer.Ordinal)
            .SelectMany(g => g.Value.OrderBy(e => RevitElements.ToInt64(e.Id)).Select(e => new QaIssue(
                RevitElements.ToRef(e),
                "duplicate_mark",
                _text.Create(g.Key.Mark, DataClass.FreeText),
                "renumber",
                "Renumber the elements of this category with renumber (target 'mark'), or set a unique Mark with set_parameters.")))
            .ToList();
    }

    private static List<QaIssue> CheckWithoutLevel(Document document)
    {
        var filter = new ElementMulticategoryFilter(LevelBasedCategories);
        using var collector = new FilteredElementCollector(document);
        return collector.WherePasses(filter).WhereElementIsNotElementType()
            .Where(e => e.LevelId == ElementId.InvalidElementId && e.ViewSpecific == false && e is not FamilyInstance { Host: not null } && !HasReferenceLevel(e))
            .Select(e => new QaIssue(RevitElements.ToRef(e), "element_without_level", null, "set_parameters", "Associate the element with a level (its level parameter) in Revit or with set_parameters."))
            .ToList();
    }

    // A roof by extrusion has no LevelId but keeps its level in the reference level parameter.
    private static bool HasReferenceLevel(Element element) =>
        element.get_Parameter(BuiltInParameter.ROOF_CONSTRAINT_LEVEL_PARAM)?.AsElementId() is { } levelId && levelId != ElementId.InvalidElementId;

    private static List<QaIssue> CheckUnusedTypes(Document document)
    {
        var used = new HashSet<long>();
        using (var instances = new FilteredElementCollector(document))
        {
            foreach (Element element in instances.WhereElementIsNotElementType())
            {
                ElementId typeId = element.GetTypeId();
                if (typeId != ElementId.InvalidElementId)
                {
                    _ = used.Add(RevitElements.ToInt64(typeId));
                }
            }
        }

        using var types = new FilteredElementCollector(document);
        return types.WhereElementIsElementType()
            .Where(t => t.Category is { CategoryType: CategoryType.Model } && t is FamilySymbol or HostObjAttributes)
            .Where(t => !used.Contains(RevitElements.ToInt64(t.Id)))
            .OrderBy(t => RevitElements.ToInt64(t.Id))
            .Select(t => new QaIssue(RevitElements.ToRef(t), "unused_type", null, "delete_elements", "Delete the unused type if it is not needed (check with the user first)."))
            .ToList();
    }

    private static List<QaIssue> CheckViewsNotOnSheets(Document document)
    {
        var placed = new HashSet<long>();
        using (var sheets = new FilteredElementCollector(document))
        {
            foreach (ViewSheet sheet in sheets.OfClass(typeof(ViewSheet)).Cast<ViewSheet>())
            {
                foreach (ElementId id in sheet.GetAllPlacedViews())
                {
                    _ = placed.Add(RevitElements.ToInt64(id));
                }
            }
        }

        using (var scheduleInstances = new FilteredElementCollector(document))
        {
            foreach (ScheduleSheetInstance instance in scheduleInstances.OfClass(typeof(ScheduleSheetInstance)).Cast<ScheduleSheetInstance>())
            {
                _ = placed.Add(RevitElements.ToInt64(instance.ScheduleId));
            }
        }

        using var views = new FilteredElementCollector(document);
        return views.OfClass(typeof(View)).Cast<View>()
            .Where(v => !v.IsTemplate && v is not ViewSheet && v.CanBePrinted && !ViewWriteHelpers.IsExcludedViewType(v.ViewType))
            .Where(v => v is not ViewSchedule { IsTitleblockRevisionSchedule: true } and not ViewSchedule { IsInternalKeynoteSchedule: true })
            .Where(v => !placed.Contains(RevitElements.ToInt64(v.Id)))
            .OrderBy(v => RevitElements.ToInt64(v.Id))
            .Select(v => new QaIssue(RevitElements.ToRef(v), "view_not_on_sheet", null, "place_view_on_sheet", "Place the view on a sheet with place_view_on_sheet, or delete it if it is a working view."))
            .ToList();
    }

    private ProjectRules RulesOrThrow(Document document) =>
        _rules.Get(document)?.Rules ?? throw new BimproxyException(
            ErrorCodes.InvalidArguments,
            "This model has no valid project rules file.",
            "Rules live in bimproxy.rules.json next to the .rvt file; call get_project_rules to see its state.");

    private List<QaIssue> CheckNaming(Document document, ProjectRules rules)
    {
        var issues = new List<QaIssue>();
        foreach (NamingRule rule in rules.Naming)
        {
            foreach ((Element element, string value) in NamedValues(document, rule))
            {
                if (!rule.Matches(value))
                {
                    issues.Add(new QaIssue(
                        RevitElements.ToRef(element),
                        "naming_mismatch",
                        _text.Create(value, DataClass.FreeText),
                        rule.Target == "number" ? "renumber" : "rename_elements",
                        "The value does not follow the project naming rule for " + rule.Kind + "; see get_project_rules for the pattern and an example."));
                }
            }
        }

        return issues;
    }

    private IEnumerable<(Element Element, string Value)> NamedValues(Document document, NamingRule rule)
    {
        using var collector = new FilteredElementCollector(document);
        switch (rule.Kind)
        {
            case "views":
                return collector.OfClass(typeof(View)).Cast<View>()
                    .Where(v => !v.IsTemplate && v is not ViewSheet && !ViewWriteHelpers.IsExcludedViewType(v.ViewType))
                    .Where(v => rule.ViewType is null || string.Equals(v.ViewType.ToString(), rule.ViewType, StringComparison.OrdinalIgnoreCase))
                    .Select(v => ((Element)v, v.Name)).ToList();
            case "sheets":
                return collector.OfClass(typeof(ViewSheet)).Cast<ViewSheet>()
                    .Select(s => ((Element)s, rule.Target == "number" ? s.SheetNumber : s.Name)).ToList();
            case "levels":
                return collector.OfClass(typeof(Level)).Cast<Level>().Select(l => ((Element)l, l.Name)).ToList();
            case "rooms":
                return collector.OfCategory(BuiltInCategory.OST_Rooms).WhereElementIsNotElementType().OfType<Room>()
                    .Select(r => ((Element)r, (rule.Target == "number" ? r.Number : r.get_Parameter(BuiltInParameter.ROOM_NAME)?.AsString()) ?? string.Empty)).ToList();
            default:
                FilteredElementCollector types = collector.WhereElementIsElementType();
                if (rule.Category is { } category)
                {
                    types = types.OfCategory(_categories.ResolveOrThrow(category));
                }

                return types.Where(t => t.Category is { CategoryType: CategoryType.Model }).Select(t => (t, t.Name)).ToList();
        }
    }

    private List<QaIssue> CheckRequiredParameters(Document document, ProjectRules rules, CancellationToken cancellationToken)
    {
        var issues = new List<QaIssue>();
        foreach (RequiredParametersRule rule in rules.RequiredParameters)
        {
            foreach (string parameter in rule.Parameters)
            {
                foreach (QaIssue issue in EmptyValues(document, rule.Category, parameter, cancellationToken))
                {
                    issues.Add(issue with { Problem = "required_parameter_empty", Detail = _text.Create(parameter, DataClass.FreeText) });
                }
            }
        }

        return issues;
    }

    private List<QaIssue> CheckEmptyParameters(Document document, QaCheckRequest request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Category) || string.IsNullOrWhiteSpace(request.Parameter))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'empty_parameters' needs 'category' and 'parameter'.",
                "For example {\"check\": \"empty_parameters\", \"category\": \"OST_Doors\", \"parameter\": \"ALL_MODEL_MARK\"}.");
        }

        return EmptyValues(document, request.Category!, request.Parameter!, cancellationToken);
    }

    private List<QaIssue> EmptyValues(Document document, string categoryInput, string parameterInput, CancellationToken cancellationToken)
    {
        BuiltInCategory category = _categories.ResolveOrThrow(categoryInput);
        using var collector = new FilteredElementCollector(document);
        var issues = new List<QaIssue>();
        bool resolvedOnce = false;

        // The parameter is resolved by name once per (category, type)
        var resolved = new Dictionary<(long Category, long Type), (string CanonicalId, bool IsInstance)>();
        foreach (Element element in collector.OfCategory(category).WhereElementIsNotElementType())
        {
            cancellationToken.ThrowIfCancellationRequested();
            long categoryId = element.Category is { } elementCategory ? RevitElements.ToInt64(elementCategory.Id) : -1L;
            long typeId = element.GetTypeId() is { } id ? RevitElements.ToInt64(id) : -1L;

            ParameterSlot? slot = null;
            if (resolved.TryGetValue((categoryId, typeId), out (string CanonicalId, bool IsInstance) known))
            {
                slot = ElementParameterResolver.TryLookupSlot(element, null, known.CanonicalId, known.IsInstance);
            }

            if (slot is null)
            {
                try
                {
                    slot = _parameters.ResolveRequested(element, elementType: null, [parameterInput])[0];
                    resolvedOnce = true;
                    resolved[(categoryId, typeId)] = (slot.CanonicalId, slot.IsInstance);
                }
                catch (BimproxyException) when (resolvedOnce)
                {
                    // The parameter exists on other elements of the category but not on this one: not an empty value.
                    continue;
                }
            }

            Parameter parameter = slot.Parameter;
            bool empty = !parameter.HasValue || (parameter.StorageType == StorageType.String && string.IsNullOrWhiteSpace(parameter.AsString()));
            if (empty)
            {
                issues.Add(new QaIssue(RevitElements.ToRef(element), "empty_parameter", null, "set_parameters", "Fill the value with set_parameters."));
            }
        }

        return issues;
    }

    private static List<QaIssue> CheckUnloadedLinks(Document document)
    {
        using var collector = new FilteredElementCollector(document);

        return collector.OfClass(typeof(RevitLinkType)).Cast<RevitLinkType>()
            .Where(t => !RevitLinkType.IsLoaded(document, t.Id))
            .Select(t => new QaIssue(RevitElements.ToRef(t), "link_not_loaded", null, null, "Ask the user to reload the link in Revit (Manage Links)."))
            .ToList();
    }
}
