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

/// <summary>Handler for <c>find_elements_in_volume</c> (analysis, Read): elements inside or touching a box or a sphere.</summary>
public sealed class FindElementsInVolumeHandler : RevitToolHandler<FindElementsInVolumeRequest, Page<VolumeHit>>
{
    private const double MaxRadiusMetres = 1000;

    private readonly Paginator _paginator;
    private readonly ModelTextFactory _text;
    private readonly CategoryCatalog _categories;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    /// <param name="paginator">Paginator.</param>
    /// <param name="text">Model text factory.</param>
    /// <param name="categories">Category catalog.</param>
    public FindElementsInVolumeHandler(ToolHandlerServices services, Paginator paginator, ModelTextFactory text, CategoryCatalog categories)
        : base(services)
    {
        _paginator = paginator ?? throw new ArgumentNullException(nameof(paginator));
        _text = text ?? throw new ArgumentNullException(nameof(text));
        _categories = categories ?? throw new ArgumentNullException(nameof(categories));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => AnalysisTools.FindElementsInVolume;

    /// <inheritdoc />
    protected override JsonTypeInfo<FindElementsInVolumeRequest> RequestTypeInfo => ContractsJsonContext.Default.FindElementsInVolumeRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<Page<VolumeHit>>> ResponseTypeInfo => ContractsJsonContext.Default.ToolResponsePageVolumeHit;

    /// <inheritdoc />
    protected override UnitsInfo? Units => UnitsInfo.MetresProject;

    /// <inheritdoc />
    protected override Page<VolumeHit> Execute(ToolCall<FindElementsInVolumeRequest> toolCall)
    {
        PageWindow window = _paginator.GetWindow(toolCall.Request);
        Document document = toolCall.Document.Document;
        FindElementsInVolumeRequest request = toolCall.Request;
        Transform projectToInternal = AnalysisSupport.ProjectToInternal(document);

        bool isBox = request.Min is not null || request.Max is not null;
        bool isSphere = request.Center is not null || request.Radius is not null;
        if (isBox == isSphere)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "Give a box ('min' and 'max') or a sphere ('center' and 'radius').", "Points are [x, y, z] in metres, project coordinates.");
        }

        XYZ outlineMin;
        XYZ outlineMax;
        XYZ center = XYZ.Zero;
        double radiusFeet = 0;
        if (isBox)
        {
            XYZ a = AnalysisSupport.ToInternal(projectToInternal, AnalysisRules.ValidatePoint(request.Min, "min"));
            XYZ b = AnalysisSupport.ToInternal(projectToInternal, AnalysisRules.ValidatePoint(request.Max, "max"));
            outlineMin = new XYZ(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Min(a.Z, b.Z));
            outlineMax = new XYZ(Math.Max(a.X, b.X), Math.Max(a.Y, b.Y), Math.Max(a.Z, b.Z));
            if (outlineMax.X - outlineMin.X <= 0 || outlineMax.Y - outlineMin.Y <= 0 || outlineMax.Z - outlineMin.Z <= 0)
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "The box must have a positive size on every axis.", "Use two opposite corners that differ on x, y and z.");
            }
        }
        else
        {
            if (request.Radius is not { } radius || double.IsNaN(radius) || radius <= 0 || radius > MaxRadiusMetres)
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "'radius' must be above 0 and at most 1000 metres.", "Give the radius in metres.");
            }

            center = AnalysisSupport.ToInternal(projectToInternal, AnalysisRules.ValidatePoint(request.Center, "center"));
            radiusFeet = AnalysisSupport.Feet(radius);
            outlineMin = center - new XYZ(radiusFeet, radiusFeet, radiusFeet);
            outlineMax = center + new XYZ(radiusFeet, radiusFeet, radiusFeet);
        }

        using var collector = new FilteredElementCollector(document);
        FilteredElementCollector filtered = collector;
        if (request.Categories is { Count: > 0 })
        {
            List<BuiltInCategory> builtIns = request.Categories.Distinct().Select(_categories.ResolveOrThrow).ToList();
            filtered = filtered.WherePasses(new ElementMulticategoryFilter(builtIns));
        }

        filtered = filtered.WhereElementIsNotElementType().WherePasses(new BoundingBoxIntersectsFilter(new Outline(outlineMin, outlineMax)));
        if (request.Precise == true)
        {
            // ElementIntersectsSolidFilter: since Revit 2011 (needs no document context beyond the collector).
            filtered = filtered.WherePasses(new ElementIntersectsSolidFilter(isBox ? CreateBox(outlineMin, outlineMax) : CreateSphere(center, radiusFeet)));
        }

        // Ids first: the hits are kept as ids, sorted, and only the elements of the returned page are read again.
        var hits = new List<ElementId>();
        foreach (Element element in filtered)
        {
            toolCall.CancellationToken.ThrowIfCancellationRequested();
            if (element.Category is not { CategoryType: CategoryType.Model })
            {
                continue;
            }

            if (!isBox && request.Precise != true)
            {
                AnalysisBox? box = AnalysisSupport.GetBox(element);
                if (box is null || !box.Value.IntersectsSphere(center.X, center.Y, center.Z, radiusFeet))
                {
                    continue;
                }
            }

            hits.Add(element.Id);
        }

        hits.Sort((x, y) => RevitElements.ToInt64(x).CompareTo(RevitElements.ToInt64(y)));
        return Paginator.Paginate(
            hits,
            window,
            id =>
            {
                Element e = document.GetElement(id);
                return new VolumeHit(RevitElements.ToRef(e), _text.Create(e.Category?.Name, DataClass.Technical));
            });
    }

    private static Solid CreateBox(XYZ min, XYZ max)
    {
        var loop = new CurveLoop();
        var p0 = new XYZ(min.X, min.Y, min.Z);
        var p1 = new XYZ(max.X, min.Y, min.Z);
        var p2 = new XYZ(max.X, max.Y, min.Z);
        var p3 = new XYZ(min.X, max.Y, min.Z);
        loop.Append(Line.CreateBound(p0, p1));
        loop.Append(Line.CreateBound(p1, p2));
        loop.Append(Line.CreateBound(p2, p3));
        loop.Append(Line.CreateBound(p3, p0));

        // GeometryCreationUtilities.CreateExtrusionGeometry: since Revit 2012.
        return GeometryCreationUtilities.CreateExtrusionGeometry(new List<CurveLoop> { loop }, XYZ.BasisZ, max.Z - min.Z);
    }

    private static Solid CreateSphere(XYZ center, double radius)
    {
        var bottom = new XYZ(center.X, center.Y, center.Z - radius);
        var top = new XYZ(center.X, center.Y, center.Z + radius);
        var side = new XYZ(center.X + radius, center.Y, center.Z);
        var loop = new CurveLoop();
        loop.Append(Arc.Create(bottom, top, side));
        loop.Append(Line.CreateBound(top, bottom));

        // GeometryCreationUtilities.CreateRevolvedGeometry: since Revit 2012. The profile lies in the xz plane of the frame.
        var frame = new Frame(center, XYZ.BasisX, XYZ.BasisY, XYZ.BasisZ);
        return GeometryCreationUtilities.CreateRevolvedGeometry(frame, new List<CurveLoop> { loop }, 0, 2 * Math.PI);
    }
}
