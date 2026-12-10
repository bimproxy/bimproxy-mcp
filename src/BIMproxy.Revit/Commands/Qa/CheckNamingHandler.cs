// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Qa;
using BIMproxy.Core.Content;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Naming;
using BIMproxy.Core.Paging;
using BIMproxy.Core.Privacy;
using BIMproxy.Core.Rules;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Documents;
using BIMproxy.Revit.Naming;
using BIMproxy.Revit.Rules;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Qa;

/// <summary>
/// Handler for <c>check_naming</c> (qa, Read): infers the dominant naming pattern of views, view templates, sheets, levels and types
/// and lists the names that break it. Proposals are applied with <c>rename_elements</c>; this handler never writes.
/// </summary>
public sealed class CheckNamingHandler : RevitToolHandler<CheckNamingRequest, CheckNamingResult>
{
    private const int MaxCategories = 50;

    private readonly Paginator _paginator;
    private readonly ModelTextFactory _text;
    private readonly CategoryCatalog _categories;
    private readonly ProjectRulesProvider _rules;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    /// <param name="paginator">Paginator.</param>
    /// <param name="text">Model text factory.</param>
    /// <param name="categories">Category catalog.</param>
    /// <param name="rules">Project rules provider (the practice charter of the model, if any).</param>
    public CheckNamingHandler(ToolHandlerServices services, Paginator paginator, ModelTextFactory text, CategoryCatalog categories, ProjectRulesProvider rules)
        : base(services)
    {
        _paginator = paginator ?? throw new ArgumentNullException(nameof(paginator));
        _text = text ?? throw new ArgumentNullException(nameof(text));
        _categories = categories ?? throw new ArgumentNullException(nameof(categories));
        _rules = rules ?? throw new ArgumentNullException(nameof(rules));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => CheckNamingTool.Descriptor;

    /// <inheritdoc />
    protected override JsonTypeInfo<CheckNamingRequest> RequestTypeInfo => ContractsJsonContext.Default.CheckNamingRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<CheckNamingResult>> ResponseTypeInfo => ContractsJsonContext.Default.ToolResponseCheckNamingResult;

    /// <inheritdoc />
    protected override CheckNamingResult Execute(ToolCall<CheckNamingRequest> toolCall)
    {
        PageWindow window = _paginator.GetWindow(toolCall.Request);
        Document document = toolCall.Document.Document;
        HashSet<string> kinds = ParseKinds(toolCall.Request.Kinds);
        HashSet<BuiltInCategory>? typeCategories = ParseCategories(toolCall.Request.Categories);

        var refs = new Dictionary<long, ElementRef>();
        var groups = new SortedDictionary<(int Kind, string Group), List<NameCandidate>>(new GroupComparer());
        if (kinds.Contains(NamingKinds.Views) || kinds.Contains(NamingKinds.ViewTemplates))
        {
            foreach (View view in ViewReader.ReadSupportedViews(document, includeTemplates: true))
            {
                string kind = view.IsTemplate ? NamingKinds.ViewTemplates : NamingKinds.Views;
                if (kinds.Contains(kind))
                {
                    string group = view.ViewType.ToString();
                    Add(groups, refs, kind, group, view, view.IsTemplate ? "template" : group);
                }
            }
        }

        if (kinds.Contains(NamingKinds.Sheets))
        {
            foreach (ViewSheet sheet in ViewReader.ReadSheets(document))
            {
                Add(groups, refs, NamingKinds.Sheets, string.Empty, sheet, "sheet");
            }
        }

        if (kinds.Contains(NamingKinds.SheetNumbers))
        {
            foreach (ViewSheet sheet in ViewReader.ReadSheets(document))
            {
                Add(groups, refs, NamingKinds.SheetNumbers, string.Empty, sheet, "sheetnumber", sheet.SheetNumber);
            }
        }

        if (kinds.Contains(NamingKinds.Levels))
        {
            using var levels = new FilteredElementCollector(document);
            foreach (Level level in levels.OfClass(typeof(Level)).Cast<Level>())
            {
                Add(groups, refs, NamingKinds.Levels, string.Empty, level, "level");
            }
        }

        // Types of a restricted category that the charter does not allow (ADR 0034); kept only when an instance uses them.
        var offCharter = new Dictionary<long, (string Group, string Name)>();
        PracticeCharter? charter = PracticeCharter.From(_rules.Get(document)?.Rules);
        if (kinds.Contains(NamingKinds.Types))
        {
            using var types = new FilteredElementCollector(document);
            foreach (ElementType type in types.WhereElementIsElementType().OfType<ElementType>())
            {
                toolCall.CancellationToken.ThrowIfCancellationRequested();
                Category? category = type.Category;
                if (type is ViewFamilyType || category is null || category.BuiltInCategory == BuiltInCategory.INVALID
                    || category.CategoryType is not (CategoryType.Model or CategoryType.Annotation)
                    || (typeCategories is not null && !typeCategories.Contains(category.BuiltInCategory)))
                {
                    continue;
                }

                // FamilySymbol names are unique per family; the other types are unique per category.
                string scope = type is FamilySymbol { Family: { } family }
                    ? "family:" + RevitElements.ToInt64(family.Id)
                    : "category:" + category.BuiltInCategory;
                Add(groups, refs, NamingKinds.Types, category.BuiltInCategory.ToString(), type, scope);
                if (charter is not null && !charter.IsTypeAllowed(category.BuiltInCategory.ToString(), category.Name, type.Name))
                {
                    offCharter[RevitElements.ToInt64(type.Id)] = (category.BuiltInCategory.ToString(), type.Name);
                }
            }
        }

        var summaries = new List<NamingGroup>();
        var outliers = new List<(int Kind, string Group, NameOutlier Outlier)>();
        bool truncated = false;
        foreach (KeyValuePair<(int Kind, string Group), List<NameCandidate>> entry in groups.Where(g => g.Value.Count >= NamingAnalyzer.MinNames))
        {
            if (summaries.Count >= CheckNamingTool.MaxGroups)
            {
                truncated = true;
                break;
            }

            toolCall.CancellationToken.ThrowIfCancellationRequested();
            NamingAnalysis analysis = NamingAnalyzer.Analyze(entry.Value);
            string kind = NamingKinds.All[entry.Key.Kind];
            summaries.Add(new NamingGroup(
                kind,
                entry.Key.Group,
                analysis.Count,
                analysis.ConformingCount,
                analysis.Status,
                analysis.Pattern is null ? null : _text.Create(analysis.Pattern, DataClass.Technical)));
            outliers.AddRange(analysis.Outliers.Select(o => (entry.Key.Kind, entry.Key.Group, o)));
        }

        if (offCharter.Count > 0)
        {
            AddOffCharter(document, offCharter, outliers);
        }

        List<(int Kind, string Group, NameOutlier Outlier)> ordered = outliers
            .OrderBy(o => o.Kind)
            .ThenBy(o => o.Group, StringComparer.Ordinal)
            .ThenBy(o => o.Outlier.Id)
            .ToList();
        Page<NamingOutlier> page = Paginator.Paginate(ordered, window, o => new NamingOutlier(
            refs[o.Outlier.Id],
            NamingKinds.All[o.Kind],
            o.Group,
            _text.Create(o.Outlier.Name, DataClass.Technical),
            o.Outlier.Reasons,
            o.Outlier.Proposal is null ? null : _text.Create(o.Outlier.Proposal, DataClass.Technical)));
        return new CheckNamingResult(window.Offset == 0 ? summaries : [], page.Items, page.TotalCount, page.NextCursor, truncated);
    }

    private static void AddOffCharter(Document document, Dictionary<long, (string Group, string Name)> offCharter, List<(int Kind, string Group, NameOutlier Outlier)> outliers)
    {
        using var instances = new FilteredElementCollector(document);
        var used = new HashSet<long>(instances.WhereElementIsNotElementType().Select(e => RevitElements.ToInt64(e.GetTypeId())));
        int typesKind = NamingKinds.All.ToList().IndexOf(NamingKinds.Types);
        foreach (KeyValuePair<long, (string Group, string Name)> entry in offCharter.Where(e => used.Contains(e.Key)))
        {
            int existing = outliers.FindIndex(o => o.Kind == typesKind && o.Outlier.Id == entry.Key);
            if (existing >= 0)
            {
                (int kind, string group, NameOutlier outlier) = outliers[existing];
                outliers[existing] = (kind, group, outlier with { Reasons = [.. outlier.Reasons, NamingReasons.OffCharter] });
            }
            else
            {
                outliers.Add((typesKind, entry.Value.Group, new NameOutlier(entry.Key, entry.Value.Name, [NamingReasons.OffCharter], null)));
            }
        }
    }

    private static void Add(
        SortedDictionary<(int Kind, string Group), List<NameCandidate>> groups,
        Dictionary<long, ElementRef> refs,
        string kind,
        string group,
        Element element,
        string scope,
        string? nameOverride = null)
    {
        string name = nameOverride ?? element.Name;
        if (string.IsNullOrWhiteSpace(name))
        {
            return;
        }

        long id = RevitElements.ToInt64(element.Id);
        (int, string) key = (NamingKinds.All.ToList().IndexOf(kind), group);
        if (!groups.TryGetValue(key, out List<NameCandidate>? list))
        {
            list = [];
            groups[key] = list;
        }

        list.Add(new NameCandidate(id, name, scope));
        refs[id] = RevitElements.ToRef(element);
    }

    private static HashSet<string> ParseKinds(IReadOnlyList<string>? requested)
    {
        if (requested is null || requested.Count == 0)
        {
            return new HashSet<string>(NamingKinds.All, StringComparer.Ordinal);
        }

        string? unknown = requested.FirstOrDefault(k => !NamingKinds.All.Contains(k));
        if (unknown is not null)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'kinds' holds a value that is not a kind of names.",
                "Use 'views', 'view_templates', 'sheets', 'sheet_numbers', 'levels' and 'types', or omit 'kinds'.",
                ErrorDetails.Technical(("validValues", string.Join(", ", NamingKinds.All))));
        }

        return new HashSet<string>(requested, StringComparer.Ordinal);
    }

    private HashSet<BuiltInCategory>? ParseCategories(IReadOnlyList<string>? requested)
    {
        if (requested is null || requested.Count == 0)
        {
            return null;
        }

        if (requested.Count > MaxCategories)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'categories' has more than 50 entries.", "Pass at most 50 categories.");
        }

        return new HashSet<BuiltInCategory>(requested.Select(_categories.ResolveOrThrow));
    }

    private sealed class GroupComparer : IComparer<(int Kind, string Group)>
    {
        public int Compare((int Kind, string Group) x, (int Kind, string Group) y)
        {
            int kind = x.Kind.CompareTo(y.Kind);
            return kind != 0 ? kind : string.CompareOrdinal(x.Group, y.Group);
        }
    }
}
