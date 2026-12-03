// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Structural;
using BIMproxy.Core.Content;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Paging;
using BIMproxy.Revit.Commands.Walls;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Structural;

/// <summary>
/// Handler for <c>analyze_structural_connections</c> (structure, Read): for columns, beams and braces, the elements joined and touching
/// at each end, the foundation below a column, and the issues found.
/// </summary>
public sealed class AnalyzeStructuralConnectionsHandler : RevitToolHandler<AnalyzeStructuralConnectionsRequest, Page<StructuralConnectionInfo>>
{
    private const string Column = "column";
    private const string Beam = "beam";
    private const string Brace = "brace";
    private const int MaxListedSupports = 10;
    private const double DefaultToleranceMetres = 0.05;

    private static readonly string[] AllKinds = [Column, Beam, Brace];

    private readonly Paginator _paginator;
    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    /// <param name="paginator">Paginator.</param>
    /// <param name="text">Model text factory.</param>
    public AnalyzeStructuralConnectionsHandler(ToolHandlerServices services, Paginator paginator, ModelTextFactory text)
        : base(services)
    {
        _paginator = paginator ?? throw new ArgumentNullException(nameof(paginator));
        _text = text ?? throw new ArgumentNullException(nameof(text));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => Structure2Tools.AnalyzeConnections;

    /// <inheritdoc />
    protected override JsonTypeInfo<AnalyzeStructuralConnectionsRequest> RequestTypeInfo => ContractsJsonContext.Default.AnalyzeStructuralConnectionsRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<Page<StructuralConnectionInfo>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponsePageStructuralConnectionInfo;

    /// <inheritdoc />
    protected override UnitsInfo? Units => UnitsInfo.MetresProject;

    /// <inheritdoc />
    protected override Page<StructuralConnectionInfo> Execute(ToolCall<AnalyzeStructuralConnectionsRequest> toolCall)
    {
        PageWindow window = _paginator.GetWindow(toolCall.Request);
        Document document = toolCall.Document.Document;
        AnalyzeStructuralConnectionsRequest request = toolCall.Request;
        HashSet<string> kinds = ValidateKinds(request.Kinds);
        double tolerance = request.Tolerance ?? DefaultToleranceMetres;
        if (double.IsNaN(tolerance) || double.IsInfinity(tolerance) || tolerance < 0 || tolerance > 1)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'tolerance' must be between 0 and 1 metre.", "For example 0.05.");
        }

        ElementId? levelId = null;
        if (request.LevelId is { } id)
        {
            levelId = id > 0 && document.GetElement(new ElementId(id)) is Level level
                ? level.Id
                : throw new BimproxyException(ErrorCodes.InvalidArguments, "'levelId' is not a level of this document.", "Call list_levels.");
        }

        List<(FamilyInstance Element, string Kind)> subjects = Subjects(document, kinds, levelId);
        var index = new SupportIndex(document, WallSupport.MetresToFeet(tolerance));

        if (request.OnlyIssues == true)
        {
            List<StructuralConnectionInfo> withIssues = subjects.Select(s => Analyze(index, s.Element, s.Kind))
                .Where(info => info.Issues.Count > 0).ToList();
            return Paginator.Paginate(withIssues, window, info => info);
        }

        return Paginator.Paginate(subjects, window, s => Analyze(index, s.Element, s.Kind));
    }

    private static HashSet<string> ValidateKinds(IReadOnlyList<string>? kinds)
    {
        if (kinds is null || kinds.Count == 0)
        {
            return [.. AllKinds];
        }

        string? unknown = kinds.FirstOrDefault(k => !AllKinds.Contains(k, StringComparer.Ordinal));
        if (unknown is not null)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "Unknown kind in 'kinds'.", "Use 'column', 'beam' or 'brace'.");
        }

        return [.. kinds];
    }

    private static List<(FamilyInstance Element, string Kind)> Subjects(Document document, HashSet<string> kinds, ElementId? levelId)
    {
        var result = new List<(FamilyInstance, string)>();
        var categories = new List<BuiltInCategory>();
        if (kinds.Contains(Column))
        {
            categories.Add(BuiltInCategory.OST_StructuralColumns);
        }

        if (kinds.Contains(Beam) || kinds.Contains(Brace))
        {
            categories.Add(BuiltInCategory.OST_StructuralFraming);
        }

        if (categories.Count == 0)
        {
            return result;
        }

        using var collector = new FilteredElementCollector(document);
        using var filter = new ElementMulticategoryFilter(categories);
        foreach (FamilyInstance instance in collector.OfClass(typeof(FamilyInstance)).WherePasses(filter).Cast<FamilyInstance>()
            .OrderBy(e => RevitElements.ToInt64(e.Id)))
        {
            string? kind = instance.StructuralType switch
            {
                StructuralType.Column => Column,
                StructuralType.Beam => Beam,
                StructuralType.Brace => Brace,
                _ => null,
            };
            if (kind is null || !kinds.Contains(kind) || (levelId is not null && ReferenceLevelOf(instance) != levelId))
            {
                continue;
            }

            result.Add((instance, kind));
        }

        return result;
    }

    private static ElementId ReferenceLevelOf(FamilyInstance instance)
    {
        // Element.LevelId is the base level of a column but can be invalid for a beam or brace: use its 'Reference Level' parameter then.
        // BuiltInParameter.INSTANCE_REFERENCE_LEVEL_PARAM: since Revit 2014.
        if (instance.LevelId != ElementId.InvalidElementId)
        {
            return instance.LevelId;
        }

        return instance.get_Parameter(BuiltInParameter.INSTANCE_REFERENCE_LEVEL_PARAM)?.AsElementId() ?? ElementId.InvalidElementId;
    }

    private StructuralConnectionInfo Analyze(SupportIndex index, FamilyInstance element, string kind)
    {
        (XYZ? start, XYZ? end) = Ends(element);
        var issues = new List<string>();
        ConnectionEnd startEnd = DescribeEnd(index, element, start, 0, kind != Column);
        ConnectionEnd endEnd = DescribeEnd(index, element, end, 1, kind != Column);
        ElementRef? foundation = null;

        if (kind == Column)
        {
            if (start is not null)
            {
                List<Element> below = index.Touching(start, element, SupportKinds.Foundation);
                foundation = below.Count > 0 ? RevitElements.ToRef(below[0]) : null;
                bool carried = foundation is not null || index.Touching(start, element, SupportKinds.Column | SupportKinds.Wall).Count > 0;
                if (!carried)
                {
                    issues.Add("no_foundation");
                }
            }
        }
        else
        {
            if (!startEnd.Supported)
            {
                issues.Add("start_unsupported");
            }

            if (!endEnd.Supported)
            {
                issues.Add("end_unsupported");
            }
        }

        return new StructuralConnectionInfo(
            RevitElements.ToRef(element),
            kind,
            _text.Create(element.Name, DataClass.Technical),
            startEnd,
            endEnd,
            foundation,
            issues);
    }

    private static ConnectionEnd DescribeEnd(SupportIndex index, FamilyInstance element, XYZ? point, int endIndex, bool useJoins)
    {
        var joined = new List<ElementRef>();
        if (useJoins && element.Location is LocationCurve location)
        {
            // LocationCurve.get_ElementsAtJoin(int): since Revit 2008.
            using ElementArray array = location.get_ElementsAtJoin(endIndex);
            foreach (Element other in array)
            {
                if (other.Id != element.Id)
                {
                    joined.Add(RevitElements.ToRef(other));
                }
            }
        }

        List<ElementRef> supports = point is null
            ? []
            : index.Touching(point, element, SupportKinds.Column | SupportKinds.Wall | SupportKinds.Framing | SupportKinds.Foundation)
                .Take(MaxListedSupports).Select(RevitElements.ToRef).ToList();
        return new ConnectionEnd(joined, supports, joined.Count > 0 || supports.Count > 0);
    }

    private static (XYZ? Start, XYZ? End) Ends(FamilyInstance element)
    {
        if (element.Location is LocationCurve { Curve: { } curve })
        {
            return (curve.GetEndPoint(0), curve.GetEndPoint(1));
        }

        if (element.Location is LocationPoint point && element.get_BoundingBox(null) is { } box)
        {
            return (new XYZ(point.Point.X, point.Point.Y, box.Min.Z), new XYZ(point.Point.X, point.Point.Y, box.Max.Z));
        }

        return (null, null);
    }

    [Flags]
    private enum SupportKinds
    {
        None = 0,
        Column = 1,
        Wall = 2,
        Framing = 4,
        Foundation = 8,
    }

    /// <summary>Bounding boxes of the elements that can carry or support a structural element.</summary>
    private sealed class SupportIndex
    {
        private readonly List<(Element Element, SupportKinds Kind, XYZ Min, XYZ Max)> _items = [];
        private readonly double _tolerance;

        public SupportIndex(Document document, double toleranceFeet)
        {
            _tolerance = toleranceFeet;
            Add(document, BuiltInCategory.OST_StructuralColumns, SupportKinds.Column);
            Add(document, BuiltInCategory.OST_StructuralFraming, SupportKinds.Framing);
            Add(document, BuiltInCategory.OST_StructuralFoundation, SupportKinds.Foundation);
            Add(document, BuiltInCategory.OST_Walls, SupportKinds.Wall);
        }

        public List<Element> Touching(XYZ point, Element self, SupportKinds kinds)
        {
            var found = new List<Element>();
            foreach ((Element element, SupportKinds kind, XYZ min, XYZ max) in _items)
            {
                if ((kind & kinds) == 0 || element.Id == self.Id)
                {
                    continue;
                }

                // The bounding box is only a prefilter: the point must also be near the real solid or axis.
                if (point.X >= min.X - _tolerance && point.X <= max.X + _tolerance
                    && point.Y >= min.Y - _tolerance && point.Y <= max.Y + _tolerance
                    && point.Z >= min.Z - _tolerance && point.Z <= max.Z + _tolerance
                    && IsNear(element, point))
                {
                    found.Add(element);
                }
            }

            return found;
        }

        private static List<Solid> SolidsOf(Element element)
        {
            var solids = new List<Solid>();
            using var options = new Options { DetailLevel = ViewDetailLevel.Coarse, ComputeReferences = false };
            GeometryElement? geometry = element.get_Geometry(options);
            if (geometry is not null)
            {
                Collect(geometry, solids);
            }

            return solids;
        }

        private static void Collect(GeometryElement geometry, List<Solid> solids)
        {
            foreach (GeometryObject item in geometry)
            {
                switch (item)
                {
                    case Solid { Volume: > 0 } solid:
                        solids.Add(solid);
                        break;
                    case GeometryInstance instance:
                        // GeometryInstance.GetInstanceGeometry(): since Revit 2008.
                        Collect(instance.GetInstanceGeometry(), solids);
                        break;
                }
            }
        }

        private static bool IsNearSolid(Solid solid, XYZ point, double tolerance)
        {
            // Face.Project: since Revit 2008. Distance to the surface.
            foreach (Face face in solid.Faces)
            {
                if (face.Project(point) is { } projection && projection.Distance <= tolerance)
                {
                    return true;
                }
            }

            // Point inside the volume: a very short segment starting at the point lies in the solid.
            try
            {
                using Line probe = Line.CreateBound(point, point + new XYZ(0, 0, 0.001));
                // Solid.IntersectWithCurve: since Revit 2013.
                SolidCurveIntersection hit = solid.IntersectWithCurve(probe, new SolidCurveIntersectionOptions());
                return hit.SegmentCount > 0;
            }
            catch (Autodesk.Revit.Exceptions.ArgumentException)
            {
                // Solid is not a closed volume: only the surface distance applies.
                return false;
            }
        }

        private bool IsNear(Element element, XYZ point)
        {
            List<Solid> solids = SolidsOf(element);
            if (solids.Count > 0)
            {
                return solids.Any(s => IsNearSolid(s, point, _tolerance));
            }

            if (element.Location is LocationCurve { Curve: { } curve })
            {
                return curve.Distance(point) <= _tolerance;
            }

            // No usable geometry: the bounding box prefilter is all there is.
            return true;
        }

        private void Add(Document document, BuiltInCategory category, SupportKinds kind)
        {
            using var collector = new FilteredElementCollector(document);
            foreach (Element element in collector.OfCategory(category).WhereElementIsNotElementType())
            {
                if (element.get_BoundingBox(null) is { } box)
                {
                    _items.Add((element, kind, box.Min, box.Max));
                }
            }
        }
    }
}
