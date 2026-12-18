// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Tools.Structural;
using BIMproxy.Core.Content;
using BIMproxy.Core.Paging;
using BIMproxy.Revit.Compatibility;

namespace BIMproxy.Revit.Commands.Structural;

/// <summary>Reads structural loads, load cases, natures and combinations.</summary>
internal static class StructuralLoadReading
{
    private const int MaxItems = 500;

    /// <summary>Lists one page of the loads of a document, with the load cases.</summary>
    internal static StructuralLoadsResult List(ModelTextFactory text, Document document, PageWindow window)
    {
        var loadElements = new List<Element>();
        foreach (Type loadClass in new[] { typeof(PointLoad), typeof(LineLoad), typeof(AreaLoad) })
        {
            using var collector = new FilteredElementCollector(document);
            loadElements.AddRange(collector.OfClass(loadClass).ToElements().OrderBy(e => RevitElements.ToInt64(e.Id)));
        }

        Page<LoadInfo> page = Paginator.Paginate(loadElements, window, load => Describe(text, document, load));
        if (window.Offset > 0)
        {
            // The other lists are small and come with the first page only.
            return new StructuralLoadsResult("list", page.Items, [], [], [], Truncated: false, page.NextCursor, page.TotalCount);
        }

        List<LoadCaseInfo> cases = Collect<LoadCase>(document).Select(c => DescribeCase(text, document, c)).ToList();
        List<LoadNatureInfo> natures = Collect<LoadNature>(document)
            .Select(n => new LoadNatureInfo(RevitElements.ToRef(n), text.Create(n.Name, DataClass.Technical))).ToList();
        List<LoadCombinationInfo> combinations = Collect<LoadCombination>(document).Select(c => DescribeCombination(text, c, withFactors: false)).ToList();

        bool truncated = cases.Count > MaxItems || natures.Count > MaxItems || combinations.Count > MaxItems;
        return new StructuralLoadsResult(
            "list",
            page.Items,
            cases.Take(MaxItems).ToList(),
            natures.Take(MaxItems).ToList(),
            combinations.Take(MaxItems).ToList(),
            truncated,
            page.NextCursor,
            page.TotalCount);
    }

    /// <summary>Describes one load.</summary>
    internal static LoadInfo Describe(ModelTextFactory text, Document document, Element element)
    {
        var load = (LoadBase)element;
        LoadCase? loadCase = document.GetElement(load.LoadCaseId) as LoadCase;
        double[]? point = element is PointLoad p ? StructuralElementSupport.ToMetres(document, p.Point) : null;
        return new LoadInfo(
            RevitElements.ToRef(element),
            StructuralLoadSupport.KindOf(element) ?? "unknown",
            StructuralElementSupport.RefOf(document, load.HostElementId),
            loadCase is null ? null : RevitElements.ToRef(loadCase),
            text.Create(loadCase?.Name ?? string.Empty, DataClass.Technical),
            StructuralLoadSupport.Force(element),
            StructuralLoadSupport.Moment(element),
            point);
    }

    /// <summary>Describes one load case.</summary>
    internal static LoadCaseInfo DescribeCase(ModelTextFactory text, Document document, LoadCase loadCase)
    {
        Element? nature = document.GetElement(loadCase.NatureId);
        return new LoadCaseInfo(
            RevitElements.ToRef(loadCase),
            text.Create(loadCase.Name, DataClass.Technical),
            loadCase.Number,
            nature is null ? null : RevitElements.ToRef(nature),
            text.Create(nature?.Name ?? string.Empty, DataClass.Technical));
    }

    /// <summary>Describes one load combination, with its weighted components when asked.</summary>
    internal static LoadCombinationInfo DescribeCombination(ModelTextFactory text, LoadCombination combination, bool withFactors)
    {
        IList<LoadComponent> components = combination.GetComponents();
        List<LoadComponentInfo>? factors = withFactors
            ? components
                .Select(c => combination.Document.GetElement(c.LoadCaseOrCombinationId) is { } source ? new LoadComponentInfo(RevitElements.ToRef(source), c.Factor) : null)
                .OfType<LoadComponentInfo>()
                .ToList()
            : null;
        return new LoadCombinationInfo(
            RevitElements.ToRef(combination),
            text.Create(combination.Name, DataClass.Technical),
            combination.Type.ToString(),
            combination.State.ToString(),
            components.Count,
            factors);
    }

    private static List<T> Collect<T>(Document document)
        where T : Element
    {
        using var collector = new FilteredElementCollector(document);
        return collector.OfClass(typeof(T)).Cast<T>().OrderBy(e => RevitElements.ToInt64(e.Id)).ToList();
    }
}
