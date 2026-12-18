// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Tools.Elements;
using BIMproxy.Core.Content;
using BIMproxy.Core.Query;
using BIMproxy.Core.Units;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Documents;
using BIMproxy.Revit.Naming;
using BIMproxy.Revit.Parameters;
using ContractModelText = BIMproxy.Contracts.Model.ModelText;
using ContractParameterValue = BIMproxy.Contracts.Model.ParameterValue;

namespace BIMproxy.Revit.Query;

/// <summary>
/// Projects a matching element onto the fields a query asked for, in project coordinates (metres); the element of a linked
/// model is placed in the coordinates of the host.
/// </summary>
internal sealed class QueryElementProjector
{
    private readonly ParameterReader _parameterReader;
    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    public QueryElementProjector(ParameterReader parameterReader, ModelTextFactory text)
    {
        _parameterReader = parameterReader;
        _text = text;
    }

    /// <summary>Projects <paramref name="element"/>, filling the page caches of types, levels and categories.</summary>
    /// <param name="doc">Document of the element: the host, or the linked document</param>
    /// <param name="element">Element</param>
    /// <param name="view">View of the bounding box, or null; never a host view for an element of a link</param>
    /// <param name="projectBasePosition">Project base point of the host, or null when no coordinate is asked</param>
    /// <param name="query">Validated query</param>
    /// <param name="resolvedFieldParams">Parameters to read</param>
    /// <param name="typeCache">Types of the page</param>
    /// <param name="levelCache">Levels of the page</param>
    /// <param name="categoryCache">Categories of the page</param>
    /// <param name="link">Link the element belongs to, or null for an element of the host</param>
    public QueryElementItem Project(
        Document doc,
        Element element,
        View? view,
        XYZ? projectBasePosition,
        ValidatedElementQuery query,
        List<ResolvedQueryParameter> resolvedFieldParams,
        Dictionary<long, QueryTypeInfo> typeCache,
        Dictionary<long, QueryLevelInfo> levelCache,
        Dictionary<long, CategoryRef> categoryCache,
        LinkedModel? link = null)
    {
        ValidatedFieldSelection fields = query.Fields;

        ContractModelText? name = fields.IncludeName
            ? _text.Create(element.Name, DataClass.Technical)
            : null;

        long? categoryId = null;
        if (fields.IncludeCategory && element.Category is { } cat)
        {
            categoryId = RevitElements.ToInt64(cat.Id);
            if (!categoryCache.ContainsKey(categoryId.Value))
            {
                categoryCache[categoryId.Value] = CategoryCatalog.ToRef(cat, _text);
            }
        }

        ElementType? elementType = null;
        bool typeLoaded = false;

        long? typeId = null;
        if (fields.IncludeType)
        {
            elementType = GetElementType(doc, element);
            typeLoaded = true;
            if (elementType is not null)
            {
                string? familyName = elementType.FamilyName;
                typeId = RevitElements.ToInt64(elementType.Id);
                if (!typeCache.ContainsKey(typeId.Value))
                {
                    typeCache[typeId.Value] = new QueryTypeInfo(
                        _text.Create(elementType.Name, DataClass.Technical),
                        string.IsNullOrEmpty(familyName) ? null : _text.Create(familyName, DataClass.Technical));
                }
            }
        }

        long? levelId = null;
        if (fields.IncludeLevel && ResolveElementLevel(doc, element) is { } levelEntry)
        {
            levelId = RevitElements.ToInt64(levelEntry.Id);
            if (!levelCache.ContainsKey(levelId.Value))
            {
                levelCache[levelId.Value] = new QueryLevelInfo(_text.Create(levelEntry.Name, DataClass.Technical));
            }
        }

        bool? isElementType = query.IncludeTypes ? element is ElementType : null;

        ElementBoundingBox? boundingBox = fields.IncludeBoundingBox && projectBasePosition is not null
            ? ReadBoundingBox(element, view, projectBasePosition, link)
            : null;

        ElementLocation? location = fields.IncludeLocation && projectBasePosition is not null
            ? ReadLocation(element, projectBasePosition, link)
            : null;

        IReadOnlyList<ContractParameterValue>? parameters = null;
        if (resolvedFieldParams.Count > 0)
        {
            if (!typeLoaded)
            {
                elementType = GetElementType(doc, element);
            }

            var list = new List<ContractParameterValue>(resolvedFieldParams.Count);
            for (int i = 0; i < resolvedFieldParams.Count; i++)
            {
                Parameter? param = resolvedFieldParams[i].FindOn(element, elementType, out bool isInstance);
                if (param is not null)
                {
                    list.Add(_parameterReader.Read(doc, param, isInstance));
                }
            }

            parameters = list;
        }

        return new QueryElementItem(
            new CompactElementRef(RevitElements.ToInt64(element.Id), fields.IncludeUniqueId ? element.UniqueId : null),
            name,
            categoryId,
            typeId,
            levelId,
            isElementType,
            boundingBox,
            location,
            parameters,
            link?.InstanceId,
            fields.IncludeDesignOption && element.DesignOption is { } option ? RevitElements.ToInt64(option.Id) : null);
    }

    /// <summary>Returns the type of <paramref name="element"/>, or null.</summary>
    public static ElementType? GetElementType(Document doc, Element element)
    {
        ElementId typeId = element.GetTypeId();
        return typeId is not null && typeId != ElementId.InvalidElementId
            ? doc.GetElement(typeId) as ElementType
            : null;
    }

    private static Level? ResolveElementLevel(Document doc, Element element)
    {
        ElementId levelId = element.LevelId;
        if (levelId is not null && levelId != ElementId.InvalidElementId && doc.GetElement(levelId) is Level level)
        {
            return level;
        }

        if (element is View { GenLevel: { } genLevel })
        {
            return genLevel;
        }

        return null;
    }

    /// <summary>Gets the axis-aligned bounds of an element in host internal coordinates (feet), or false without a box.</summary>
    public static bool TryGetHostBounds(Element element, View? view, LinkedModel? link, out XYZ min, out XYZ max)
    {
        BoundingBoxXYZ? bb = element.get_BoundingBox(link is null ? view : null);
        if (bb is null)
        {
            min = XYZ.Zero;
            max = XYZ.Zero;
            return false;
        }

        Transform? transform = bb.Transform is null || bb.Transform.IsIdentity ? null : bb.Transform;
        if (link is not null)
        {
            transform = transform is null ? link.ToHost : link.ToHost.Multiply(transform);
        }

        if (transform is null)
        {
            min = bb.Min;
            max = bb.Max;
        }
        else
        {
            ComputeTransformedBounds(bb.Min, bb.Max, transform, out min, out max);
        }

        return true;
    }

    /// <summary>Gets the axis-aligned bounds of a box once transformed.</summary>
    public static void ComputeTransformedBounds(XYZ localMin, XYZ localMax, Transform transform, out XYZ min, out XYZ max)
    {
        double minX = double.PositiveInfinity;
        double minY = double.PositiveInfinity;
        double minZ = double.PositiveInfinity;
        double maxX = double.NegativeInfinity;
        double maxY = double.NegativeInfinity;
        double maxZ = double.NegativeInfinity;

        double[] xs = [localMin.X, localMax.X];
        double[] ys = [localMin.Y, localMax.Y];
        double[] zs = [localMin.Z, localMax.Z];

        for (int ix = 0; ix < 2; ix++)
        {
            for (int iy = 0; iy < 2; iy++)
            {
                for (int iz = 0; iz < 2; iz++)
                {
                    XYZ pt = transform.OfPoint(new XYZ(xs[ix], ys[iy], zs[iz]));
                    if (pt.X < minX) { minX = pt.X; }
                    if (pt.Y < minY) { minY = pt.Y; }
                    if (pt.Z < minZ) { minZ = pt.Z; }
                    if (pt.X > maxX) { maxX = pt.X; }
                    if (pt.Y > maxY) { maxY = pt.Y; }
                    if (pt.Z > maxZ) { maxZ = pt.Z; }
                }
            }
        }

        min = new XYZ(minX, minY, minZ);
        max = new XYZ(maxX, maxY, maxZ);
    }

    private static ElementBoundingBox? ReadBoundingBox(Element element, View? view, XYZ projectBasePosition, LinkedModel? link)
    {
        if (!TryGetHostBounds(element, view, link, out XYZ min, out XYZ max))
        {
            return null;
        }

        return new ElementBoundingBox(
            ToProjectMetres(min, projectBasePosition),
            ToProjectMetres(max, projectBasePosition));
    }

    private static ElementLocation? ReadLocation(Element element, XYZ projectBasePosition, LinkedModel? link)
    {
        Location? location = element.Location;
        Transform toHost = link?.ToHost ?? Transform.Identity;
        if (location is LocationPoint lp && lp.Point is not null)
        {
            double? rotation = null;
            try
            {
                double rawRotation = lp.Rotation;
                if (!double.IsNaN(rawRotation) && !double.IsInfinity(rawRotation))
                {
                    if (link is not null)
                    {
                        double turn = 2 * Math.PI;
                        rawRotation = (((rawRotation + link.RotationAroundZ()) % turn) + turn) % turn;
                    }

                    rotation = Quantities.RoundAngle(rawRotation * (180.0 / Math.PI));
                }
            }
            catch (Autodesk.Revit.Exceptions.InvalidOperationException)
            {
                // Some Revit elements with a LocationPoint do not define a rotation angle.
            }

            return new ElementLocation(
                ElementLocationKinds.Point,
                Point: ToProjectMetres(toHost.OfPoint(lp.Point), projectBasePosition),
                Rotation: rotation);
        }

        if (location is LocationCurve lc && lc.Curve is { } curve)
        {
            double length = Quantities.RoundLength(UnitUtils.ConvertFromInternalUnits(curve.Length, UnitTypeId.Meters));
            IReadOnlyList<double>? start = curve.IsBound ? ToProjectMetres(toHost.OfPoint(curve.GetEndPoint(0)), projectBasePosition) : null;
            IReadOnlyList<double>? end = curve.IsBound ? ToProjectMetres(toHost.OfPoint(curve.GetEndPoint(1)), projectBasePosition) : null;
            return new ElementLocation(
                ElementLocationKinds.Curve,
                Start: start,
                End: end,
                Length: length);
        }

        return null;
    }

    private static double[] ToProjectMetres(XYZ internalPoint, XYZ projectBasePosition) =>
    [
        Quantities.RoundLength(UnitUtils.ConvertFromInternalUnits(internalPoint.X - projectBasePosition.X, UnitTypeId.Meters)),
        Quantities.RoundLength(UnitUtils.ConvertFromInternalUnits(internalPoint.Y - projectBasePosition.Y, UnitTypeId.Meters)),
        Quantities.RoundLength(UnitUtils.ConvertFromInternalUnits(internalPoint.Z - projectBasePosition.Z, UnitTypeId.Meters)),
    ];
}
