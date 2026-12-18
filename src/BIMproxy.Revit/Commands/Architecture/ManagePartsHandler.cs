// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Architecture;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Privacy;
using BIMproxy.Revit.Commands.Structural;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Architecture;

/// <summary>Handler for <c>manage_parts</c> (architecture, Write): list, create and divide parts.</summary>
public sealed class ManagePartsHandler : RevitWriteHandler<ManagePartsRequest, ManagePartsResult>
{
    /// <summary>Initializes a new instance.</summary>
    public ManagePartsHandler(ToolHandlerServices services)
        : base(services)
    {
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => PartsTool.Descriptor;

    /// <inheritdoc />
    protected override JsonTypeInfo<ManagePartsRequest> RequestTypeInfo => ContractsJsonContext.Default.ManagePartsRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<WriteResult<ManagePartsResult>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseWriteResultManagePartsResult;

    /// <inheritdoc />
    protected override UnitsInfo? Units => UnitsInfo.MetresProject;

    /// <inheritdoc />
    protected override WritePlan Plan(WriteContext<ManagePartsRequest> context)
    {
        Document document = context.Document.Document;
        ManagePartsRequest request = context.Request;
        switch (request.Operation)
        {
            case PartOperations.List:
                _ = Elements(document, request.Ids, optional: true);
                return new WritePlan(0, 0, 0, DeletedElementKinds.None, "Read parts.");
            case PartOperations.Create:
                {
                    List<Element> sources = Elements(document, request.Ids, optional: false);
                    CheckValidForParts(document, sources);
                    return new WritePlan(sources.Count, 0, 0, DeletedElementKinds.None, "Make parts from " + sources.Count.ToString(CultureInfo.InvariantCulture) + " element(s).");
                }

            case PartOperations.Divide:
                {
                    List<Element> parts = Elements(document, request.Ids, optional: false);
                    _ = DivisionOf(document, request, parts);
                    return new WritePlan(1, 0, 0, DeletedElementKinds.None, "Divide " + parts.Count.ToString(CultureInfo.InvariantCulture) + " part(s).");
                }

            default:
                throw new BimproxyException(ErrorCodes.InvalidArguments, "'operation' is unknown.", "Use list, create or divide.");
        }
    }

    /// <inheritdoc />
    protected override ManagePartsResult Apply(WriteContext<ManagePartsRequest> context)
    {
        Document document = context.Document.Document;
        ManagePartsRequest request = context.Request;
        if (request.Operation == PartOperations.List)
        {
            List<Element> filter = Elements(document, request.Ids, optional: true);
            HashSet<long> wanted = filter.Select(e => RevitElements.ToInt64(e.Id)).ToHashSet();
            List<Part> all = AllParts(document)
                .Where(p => wanted.Count == 0 || wanted.Contains(RevitElements.ToInt64(p.Id)) || SourceOf(p) is { } source && wanted.Contains(source))
                .ToList();
            return new ManagePartsResult(request.Operation, all.Take(PartLimits.MaxItems).Select(Describe).ToList(), all.Count > PartLimits.MaxItems);
        }

        HashSet<long> before = AllParts(document).Select(p => RevitElements.ToInt64(p.Id)).ToHashSet();
        List<Element> elements = Elements(document, request.Ids, optional: false);
        if (context.IsDryRun)
        {
            if (request.Operation == PartOperations.Create)
            {
                CheckValidForParts(document, elements);
            }
            else
            {
                _ = DivisionOf(document, request, elements);
            }

            return new ManagePartsResult(request.Operation, [], false);
        }

        PartMaker? maker = null;
        context.Transaction("BIMproxy: " + request.Operation + " parts", () =>
        {
            try
            {
                if (request.Operation == PartOperations.Create)
                {
                    CheckValidForParts(document, elements);
                    PartUtils.CreateParts(document, elements.Select(e => e.Id).ToList());
                }
                else
                {
                    Division division = DivisionOf(document, request, elements);
                    SketchPlane? plane = division.Level is null || division.Lines.Count == 0
                        ? null
                        : SketchPlane.Create(document, Plane.CreateByNormalAndOrigin(XYZ.BasisZ, new XYZ(0, 0, division.Level.Elevation)));
                    if (plane is not null)
                    {
                        context.RecordCreated(plane);
                    }

                    maker = PartUtils.DivideParts(document, elements.Select(e => e.Id).ToList(), division.References, division.Lines, plane?.Id ?? ElementId.InvalidElementId);
                }

                document.Regenerate();
            }
            catch (Exception ex) when (ex is Autodesk.Revit.Exceptions.ArgumentException or Autodesk.Revit.Exceptions.InvalidOperationException)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "Revit refused to " + request.Operation + " these parts: " + RevitMessage.Of(ex),
                    "Use walls, floors, roofs or ceilings (create); parts not divided yet, and levels, grids or reference planes that cross them (divide).",
                    ex);
            }
        });

        if (maker is not null)
        {
            context.RecordCreated(maker);
        }

        List<Part> created = AllParts(document).Where(p => !before.Contains(RevitElements.ToInt64(p.Id))).ToList();
        foreach (Part part in created)
        {
            context.RecordCreated(part);
        }

        if (created.Count == 0)
        {
            context.Warn("no_parts_made", "Revit made no new part: the elements may already have parts, or the references miss them.");
        }

        return new ManagePartsResult(request.Operation, created.Take(PartLimits.MaxItems).Select(Describe).ToList(), created.Count > PartLimits.MaxItems);
    }

    private static PartInfo Describe(Part part) => new(RevitElements.ToRef(part), SourceOf(part), part.Excluded);

    private static long? SourceOf(Part part) =>
        part.GetSourceElementIds().FirstOrDefault(id => id.HostElementId != ElementId.InvalidElementId && id.LinkInstanceId == ElementId.InvalidElementId) is { } link
            ? RevitElements.ToInt64(link.HostElementId)
            : null;

    private static List<Part> AllParts(Document document)
    {
        using var collector = new FilteredElementCollector(document);
        return collector.OfClass(typeof(Part)).Cast<Part>().OrderBy(p => RevitElements.ToInt64(p.Id)).ToList();
    }

    private static List<Element> Elements(Document document, IReadOnlyList<long>? ids, bool optional)
    {
        if (ids is null || ids.Count == 0)
        {
            return optional
                ? []
                : throw new BimproxyException(ErrorCodes.InvalidArguments, "'ids' is required for this operation.", "Pass 1 to 500 element ids.");
        }

        if (ids.Count > PartLimits.MaxItems)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'ids' holds more than 500 ids.", "Split the call.");
        }

        var result = new List<Element>();
        foreach (long id in ids.Distinct())
        {
            result.Add((id > 0 ? document.GetElement(new ElementId(id)) : null)
                ?? throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "An id is not an element of this document.",
                    "Check the ids with query_elements.",
                    ErrorDetails.Technical(("id", id.ToString(CultureInfo.InvariantCulture)))));
        }

        return result;
    }

    private static void CheckValidForParts(Document document, List<Element> sources)
    {
        if (!PartUtils.AreElementsValidForCreateParts(document, sources.Select(e => e.Id).ToList()))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Some elements cannot have parts.",
                "Pass walls, floors, roofs, ceilings or structural elements with a layered or solid body, not groups or elements that already have parts.");
        }
    }

    private static Division DivisionOf(Document document, ManagePartsRequest request, List<Element> parts)
    {
        if (parts.Any(p => p is not Part))
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'ids' must be parts to divide.", "Make parts with 'create' first, then list them.");
        }

        var references = new List<ElementId>();
        foreach (long id in request.ReferenceIds ?? [])
        {
            if ((id > 0 ? document.GetElement(new ElementId(id)) : null) is not (Level or Grid or ReferencePlane))
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "A 'referenceIds' entry is not a level, a grid or a reference plane.",
                    "Pass ids from list_levels, list_grids or create_reference_plane.",
                    ErrorDetails.Technical(("id", id.ToString(CultureInfo.InvariantCulture))));
            }

            references.Add(new ElementId(id));
        }

        var lines = new List<Curve>();
        Level? level = null;
        if (request.Lines is { Count: > 0 } drawn)
        {
            level = (request.LevelId is { } levelId && levelId > 0 ? document.GetElement(new ElementId(levelId)) : null) as Level
                ?? throw new BimproxyException(ErrorCodes.InvalidArguments, "'levelId' is required with 'lines'.", "Pass the level whose elevation is the plane of the lines.");
            if (drawn.Count > PartLimits.MaxLines)
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "'lines' holds more than 50 lines.", "Split the call.");
            }

            foreach (IReadOnlyList<IReadOnlyList<double>> line in drawn)
            {
                if (line is not { Count: 2 } || line.Any(p => p is not { Count: 2 }))
                {
                    throw new BimproxyException(ErrorCodes.InvalidArguments, "Each line must be [[x1, y1], [x2, y2]] in metres.", "Pass for example [[[0, 2], [10, 2]]].");
                }

                XYZ a = StructureSupport.ToInternal(document, line[0][0], line[0][1], level.Elevation);
                XYZ b = StructureSupport.ToInternal(document, line[1][0], line[1][1], level.Elevation);
                if (a.DistanceTo(b) < document.Application.ShortCurveTolerance)
                {
                    throw new BimproxyException(ErrorCodes.InvalidArguments, "A dividing line is too short.", "Pass two distinct points.");
                }

                lines.Add(Line.CreateBound(a, b));
            }
        }

        if (references.Count == 0 && lines.Count == 0)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "Give 'referenceIds' or 'lines' to divide with.", "Pass levels, grids, reference planes, or lines with a 'levelId'.");
        }

        return new Division(references, lines, level);
    }

    private sealed record Division(List<ElementId> References, List<Curve> Lines, Level? Level);
}
