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
using BIMproxy.Contracts.Tools.Analysis;
using BIMproxy.Core.Analysis;
using BIMproxy.Core.Content;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Paging;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Naming;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Analysis;

/// <summary>Handler for <c>find_duplicates</c> (analysis, Read): elements of the same category and type at the same location.</summary>
public sealed class FindDuplicatesHandler : RevitToolHandler<FindDuplicatesRequest, FindDuplicatesResult>
{
    private readonly Paginator _paginator;
    private readonly ModelTextFactory _text;
    private readonly CategoryCatalog _categories;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    /// <param name="paginator">Paginator.</param>
    /// <param name="text">Model text factory.</param>
    /// <param name="categories">Category catalog.</param>
    public FindDuplicatesHandler(ToolHandlerServices services, Paginator paginator, ModelTextFactory text, CategoryCatalog categories)
        : base(services)
    {
        _paginator = paginator ?? throw new ArgumentNullException(nameof(paginator));
        _text = text ?? throw new ArgumentNullException(nameof(text));
        _categories = categories ?? throw new ArgumentNullException(nameof(categories));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => RelationshipTools.FindDuplicates;

    /// <inheritdoc />
    protected override JsonTypeInfo<FindDuplicatesRequest> RequestTypeInfo => ContractsJsonContext.Default.FindDuplicatesRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<FindDuplicatesResult>> ResponseTypeInfo => ContractsJsonContext.Default.ToolResponseFindDuplicatesResult;

    /// <inheritdoc />
    protected override UnitsInfo? Units => UnitsInfo.MetresProject;

    /// <inheritdoc />
    protected override FindDuplicatesResult Execute(ToolCall<FindDuplicatesRequest> toolCall)
    {
        PageWindow window = _paginator.GetWindow(toolCall.Request);
        Document document = toolCall.Document.Document;
        FindDuplicatesRequest request = toolCall.Request;
        double toleranceFeet = AnalysisSupport.Feet(RelationshipRules.ValidateDuplicateTolerance(request.Tolerance));

        using var collector = new FilteredElementCollector(document);
        FilteredElementCollector filtered = collector;
        if (request.Categories is { Count: > 0 })
        {
            List<BuiltInCategory> builtIns = request.Categories.Distinct().Select(_categories.ResolveOrThrow).ToList();
            filtered = filtered.WherePasses(new ElementMulticategoryFilter(builtIns));
        }

        filtered = filtered.WhereElementIsNotElementType();
        if (request.LevelId is { } levelId)
        {
            if (document.GetElement(new ElementId(levelId)) is not Level)
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "'levelId' is not a level of this document.", "Use an id from list_levels.");
            }

            filtered = filtered.WherePasses(new ElementLevelFilter(new ElementId(levelId)));
        }

        bool allCategories = request.Categories is not { Count: > 0 };
        var candidates = new List<DuplicateCandidate>();
        bool truncated = false;
        foreach (Element element in filtered)
        {
            toolCall.CancellationToken.ThrowIfCancellationRequested();
            if (element.Category is not { } category || (allCategories && category.CategoryType != CategoryType.Model))
            {
                continue;
            }

            if (Candidate(element, category) is not { } candidate)
            {
                continue;
            }

            if (candidates.Count >= RelationshipLimits.MaxScannedElements)
            {
                truncated = true;
                break;
            }

            candidates.Add(candidate);
        }

        if (truncated)
        {
            toolCall.Warn("work_capped", "More than " + RelationshipLimits.MaxScannedElements + " elements matched: only the first were compared. Narrow with 'categories' or 'levelId'.");
        }

        IReadOnlyList<IReadOnlyList<long>> groups = RelationshipRules.FindDuplicateGroups(
            candidates,
            toleranceFeet,
            RelationshipRules.DefaultMaxComparisons,
            toolCall.CancellationToken,
            out bool comparisonsCapped);
        if (comparisonsCapped)
        {
            truncated = true;
            toolCall.Warn("work_capped", "The comparison budget was spent: the duplicates found so far are returned. Narrow with 'categories' or 'levelId', or lower 'tolerance'.");
        }

        Transform internalToProject = AnalysisSupport.InternalToProject(document);
        var byId = candidates.ToDictionary(c => c.Id);
        Page<DuplicateGroup> page = Paginator.Paginate(groups, window, group =>
        {
            // Only ids were kept during the scan: the elements of the returned page are read again.
            var members = group.Select(id => document.GetElement(new ElementId(id))).Where(e => e is not null).ToList();
            Element first = members[0];
            DuplicateCandidate c = byId[group[0]];
            XYZ anchor = c.IsCurve ? new XYZ((c.X1 + c.X2) / 2, (c.Y1 + c.Y2) / 2, (c.Z1 + c.Z2) / 2) : new XYZ(c.X1, c.Y1, c.Z1);
            return new DuplicateGroup(
                _text.Create(first.Category.Name, DataClass.Technical),
                c.TypeId == 0 ? null : c.TypeId,
                members.Select(RevitElements.ToRef).ToList(),
                AnalysisSupport.ToProject(internalToProject, anchor),
                first.LevelId == ElementId.InvalidElementId ? null : RevitElements.ToInt64(first.LevelId));
        });
        return new FindDuplicatesResult(page.Items, page.TotalCount, page.NextCursor, candidates.Count, truncated);
    }

    internal static DuplicateCandidate? Candidate(Element element, Category category)
    {
        // Rooms, areas and spaces are not compared: Revit throws on LocationPoint.Rotation for them ("The rotation property
        // is not supported for the Element related to this LocationPoint"), which made the whole call fail on any model
        // with a room. Two rooms in one enclosed region are reported by Revit itself, and by qa_check.
        if (element is SpatialElement)
        {
            return null;
        }

        long id = RevitElements.ToInt64(element.Id);
        long categoryId = RevitElements.ToInt64(category.Id);
        ElementId typeElementId = element.GetTypeId();
        long typeId = typeElementId == ElementId.InvalidElementId ? 0 : RevitElements.ToInt64(typeElementId);

        // Element.DesignOption, CreatedPhaseId, DemolishedPhaseId: since Revit 2011; FamilyInstance.Mirrored: since Revit 2011.
        // Two elements in different design options or phases, or one mirrored, are not duplicates.
        long designOption = element.DesignOption is { } option ? RevitElements.ToInt64(option.Id) : 0;
        long createdPhase = element.CreatedPhaseId == ElementId.InvalidElementId ? 0 : RevitElements.ToInt64(element.CreatedPhaseId);
        long demolishedPhase = element.DemolishedPhaseId == ElementId.InvalidElementId ? 0 : RevitElements.ToInt64(element.DemolishedPhaseId);
        bool mirrored = element is FamilyInstance { Mirrored: true };
        switch (element.Location)
        {
            case LocationPoint point:
                // LocationPoint.Point and Rotation: since Revit 2011.
                return new DuplicateCandidate(id, categoryId, typeId, false, point.Point.X, point.Point.Y, point.Point.Z, 0, 0, 0, point.Rotation, designOption, createdPhase, demolishedPhase, mirrored);
            case LocationCurve { Curve: { IsBound: true } curve }:
                // Curve.GetEndPoint: since Revit 2011.
                XYZ start = curve.GetEndPoint(0);
                XYZ end = curve.GetEndPoint(1);
                return new DuplicateCandidate(id, categoryId, typeId, true, start.X, start.Y, start.Z, end.X, end.Y, end.Z, 0, designOption, createdPhase, demolishedPhase, mirrored);
            default:
                return null;
        }
    }
}
