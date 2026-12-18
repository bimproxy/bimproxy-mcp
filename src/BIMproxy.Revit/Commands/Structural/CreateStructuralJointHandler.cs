// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Structural;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Structural;

/// <summary>Handler for <c>create_structural_joint</c> (structure, Write): connections and boundary conditions.</summary>
public sealed class CreateStructuralJointHandler : RevitWriteHandler<CreateStructuralJointRequest, CreateStructuralJointResult>
{
    private const int MaxConnected = 50;

    private static readonly BuiltInCategory[] ConnectableCategories =
    [
        BuiltInCategory.OST_StructuralFraming,
        BuiltInCategory.OST_StructuralColumns,
        BuiltInCategory.OST_Walls,
        BuiltInCategory.OST_Floors,
        BuiltInCategory.OST_StructuralFoundation,
    ];

    /// <summary>Initializes a new instance.</summary>
    public CreateStructuralJointHandler(ToolHandlerServices services)
        : base(services)
    {
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => Structure3Tools.CreateStructuralJoint;

    /// <inheritdoc />
    protected override JsonTypeInfo<CreateStructuralJointRequest> RequestTypeInfo => ContractsJsonContext.Default.CreateStructuralJointRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<WriteResult<CreateStructuralJointResult>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseWriteResultCreateStructuralJointResult;

    /// <inheritdoc />
    protected override UnitsInfo? Units => UnitsInfo.MetresProject;

    /// <inheritdoc />
    protected override WritePlan Plan(WriteContext<CreateStructuralJointRequest> context)
    {
        Document document = context.Document.Document;
        if (IsAnalytical(context.Request))
        {
            _ = ValidateAnalytical(document, context.Request);
            return new WritePlan(0, 1, 0, DeletedElementKinds.None, "Change the analytical properties of one element.");
        }

        if (IsBoundary(context.Request))
        {
            _ = ValidateBoundary(document, context.Request);
        }
        else
        {
            _ = ValidateConnection(document, context.Request);
        }

        return new WritePlan(1, 0, 0, DeletedElementKinds.None, "Create 1 structural joint.");
    }

    /// <inheritdoc />
    protected override CreateStructuralJointResult Apply(WriteContext<CreateStructuralJointRequest> context)
    {
        Document document = context.Document.Document;
        CreateStructuralJointRequest request = context.Request;
        if (IsAnalytical(request))
        {
            AnalyticalElement analytical = ValidateAnalytical(document, request);
            AnalyticalInfo info = context.Transaction("BIMproxy: set analytical properties", () =>
            {
                context.RecordUndoOperation(new UndoOperation(
                    RevitElements.ToInt64(analytical.Id),
                    analytical.UniqueId,
                    UndoOperationKind.RestoreAnalytical,
                    StringValue: AnalyticalSupport.Capture(analytical).Encode()));
                try
                {
                    AnalyticalSupport.Apply(analytical, request.Analytical!);
                }
                catch (Autodesk.Revit.Exceptions.ArgumentException ex)
                {
                    throw Refused(ex);
                }
                catch (Autodesk.Revit.Exceptions.InvalidOperationException ex)
                {
                    throw Refused(ex);
                }

                context.RecordModified(analytical);
                return AnalyticalSupport.ToInfo(analytical);
            });

            return new CreateStructuralJointResult(request.Kind, RevitElements.ToRef(analytical), [], info);
        }

        if (IsBoundary(request))
        {
            BoundaryPlan plan = ValidateBoundary(document, request);
            Element boundary = context.Transaction("BIMproxy: create boundary conditions", () =>
            {
                try
                {
                    Element? created = plan.Geometry switch
                    {
                        SupportGeometries.Line => BoundaryConditionsCompatibility.CreateLine(document, plan.Host, Autodesk.Revit.DB.Line.CreateBound(plan.Points[0], plan.Points[1]), plan.FixedX, plan.FixedY, plan.FixedZ, plan.FixedRotation),
                        SupportGeometries.Area => BoundaryConditionsCompatibility.CreateArea(document, plan.Host, [plan.Loop!], plan.FixedX, plan.FixedY, plan.FixedZ),
                        _ => BoundaryConditionsCompatibility.CreatePoint(document, plan.Host, plan.Points[0], plan.FixedX, plan.FixedY, plan.FixedZ, plan.FixedRotation),
                    };
                    return created ?? throw new BimproxyException(ErrorCodes.RevitFailure, "Revit did not create the boundary conditions.", "Check that the host is an analytical member or panel.");
                }
                catch (Autodesk.Revit.Exceptions.ArgumentException ex)
                {
                    throw new BimproxyException(
                        ErrorCodes.InvalidArguments,
                        "Revit refused the boundary conditions on this host: " + RevitMessage.Of(ex),
                        "Use an analytical member or panel that can host this kind of support, with no support at this place yet.",
                        ex);
                }
            });

            context.RecordCreated(boundary);
            return new CreateStructuralJointResult(request.Kind, RevitElements.ToRef(boundary), []);
        }

        ConnectionPlan connection = ValidateConnection(document, request);
        Element handler = context.Transaction("BIMproxy: create structural connection", () =>
        {
            try
            {
                Element? created = connection.TypeId is { } typeId
                    ? StructuralConnectionHandler.Create(document, connection.Ids, typeId)
                    : StructuralConnectionHandler.CreateGenericConnection(document, connection.Ids);
                return created ?? throw new BimproxyException(ErrorCodes.RevitFailure, "Revit did not create the connection.", "Check the elements and the connection type.");
            }
            catch (Autodesk.Revit.Exceptions.ArgumentException ex)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "Revit refused the connection: " + RevitMessage.Of(ex),
                    "Check that the elements are structural and that the connection type suits them; a detailed steel connection type needs the Steel Connections add-in to be running in this Revit.",
                    ex);
            }
            catch (Autodesk.Revit.Exceptions.InvalidOperationException ex)
            {
                throw new BimproxyException(
                    ErrorCodes.RevitFailure,
                    "Revit refused to create the connection in the current state of the model: " + RevitMessage.Of(ex),
                    "Retry once the other edits are finished.",
                    ex);
            }
        });

        context.RecordCreated(handler);
        return new CreateStructuralJointResult(
            request.Kind,
            RevitElements.ToRef(handler),
            connection.Ids.Select(id => RevitElements.ToRef(document.GetElement(id))).ToList());
    }

    private static bool IsAnalytical(CreateStructuralJointRequest request) =>
        string.Equals(request.Kind, StructuralJointKinds.AnalyticalProperties, StringComparison.Ordinal);

    private static AnalyticalElement ValidateAnalytical(Document document, CreateStructuralJointRequest request)
    {
        AnalyticalElement element = AnalyticalSupport.Resolve(document, request.HostId);
        AnalyticalSupport.Validate(document, element, request.Analytical);
        return element;
    }

    private static BimproxyException Refused(Exception ex) =>
        new(
            ErrorCodes.InvalidArguments,
            "Revit refused the analytical properties: " + RevitMessage.Of(ex),
            "Check the values against the analytical member or panel and retry.",
            ex);

    private static bool IsBoundary(CreateStructuralJointRequest request) =>
        string.Equals(request.Kind, StructuralJointKinds.BoundaryConditions, StringComparison.Ordinal);

    private static ConnectionPlan ValidateConnection(Document document, CreateStructuralJointRequest request)
    {
        if (!string.Equals(request.Kind, StructuralJointKinds.Connection, StringComparison.Ordinal))
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "Unknown 'kind'.", "Use 'connection', 'boundary_conditions' or 'analytical_properties'.");
        }

        List<long> ids = StructuralElementSupport.Ids(request.Ids, "ids", MaxConnected);
        var elementIds = new List<ElementId>(ids.Count);
        foreach (long id in ids)
        {
            Element? element = document.GetElement(new ElementId(id));
            if (element?.Category is not { } category || !ConnectableCategories.Any(c => category.Id == new ElementId(c)))
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "An id of 'ids' is not a structural framing, column, wall, floor or foundation.",
                    "Pass ids from query_elements.",
                    BIMproxy.Core.Privacy.ErrorDetails.Technical(("id", id.ToString(System.Globalization.CultureInfo.InvariantCulture))));
            }

            elementIds.Add(element.Id);
        }

        ElementId? typeId = null;
        if (request.ConnectionTypeId is { } given)
        {
            if (given <= 0 || document.GetElement(new ElementId(given)) is not StructuralConnectionHandlerType)
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "'connectionTypeId' is not a structural connection type of this document.", "Omit it for a generic connection.");
            }

            typeId = new ElementId(given);
        }

        return new ConnectionPlan(elementIds, typeId);
    }

    private static BoundaryPlan ValidateBoundary(Document document, CreateStructuralJointRequest request)
    {
        if (!BoundaryConditionsCompatibility.IsAvailable)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "The API creates boundary conditions from Revit 2027 only.", "Use Revit 2027, or add them in Revit.");
        }

        AnalyticalElement analytical = AnalyticalSupport.Resolve(document, request.HostId);

        string geometry = request.Geometry ?? SupportGeometries.Point;
        if (geometry is not (SupportGeometries.Point or SupportGeometries.Line or SupportGeometries.Area))
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "Unknown 'geometry'.", "Use 'point', 'line' or 'area'.");
        }

        if (!BoundaryConditionsCompatibility.CanHost(document, analytical.Id, geometry))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "This analytical element cannot host " + geometry + " boundary conditions.",
                geometry == SupportGeometries.Area ? "Area supports go on an analytical panel." : "Line supports go on an analytical member or the edge of a panel.");
        }

        List<XYZ> points = [];
        CurveLoop? loop = null;
        switch (geometry)
        {
            case SupportGeometries.Point:
                if (request.Point is not null)
                {
                    points.Add(StructuralElementSupport.ToInternalPoint(document, request.Point, "point"));
                }
                else if (analytical is AnalyticalMember member)
                {
                    points.Add(member.GetCurve().GetEndPoint(0));
                }
                else
                {
                    throw new BimproxyException(ErrorCodes.InvalidArguments, "Pass 'point' on the panel.", "Points are [x, y, z] in metres.");
                }

                break;
            case SupportGeometries.Line:
                points = ReadPoints(document, request.Points, 2, 2, "a line support needs exactly 2 points");
                if (points[0].DistanceTo(points[1]) < document.Application.ShortCurveTolerance)
                {
                    throw new BimproxyException(ErrorCodes.InvalidArguments, "The two points of the line are the same.", "Give two distinct points [x, y, z] in metres.");
                }

                break;
            default:
                points = ReadPoints(document, request.Points, 3, 100, "an area support needs 3 to 100 points");
                loop = new CurveLoop();
                for (int i = 0; i < points.Count; i++)
                {
                    XYZ from = points[i];
                    XYZ to = points[(i + 1) % points.Count];
                    if (from.DistanceTo(to) < document.Application.ShortCurveTolerance)
                    {
                        throw new BimproxyException(ErrorCodes.InvalidArguments, "Two consecutive points of the area are the same.", "Give distinct points; the polygon closes by itself.");
                    }

                    loop.Append(Autodesk.Revit.DB.Line.CreateBound(from, to));
                }

                if (!BoundaryConditionsCompatibility.AreLoopsValid([loop]))
                {
                    throw new BimproxyException(ErrorCodes.InvalidArguments, "The polygon cannot bound an area support.", "Give a simple closed polygon in one plane that does not cross itself.");
                }

                break;
        }

        return request.Support switch
        {
            SupportKinds.Fixed => new BoundaryPlan(analytical.Id, geometry, points, loop, true, true, true, true),
            SupportKinds.Pinned => new BoundaryPlan(analytical.Id, geometry, points, loop, true, true, true, false),
            SupportKinds.Roller => new BoundaryPlan(analytical.Id, geometry, points, loop, false, false, true, false),
            _ => throw new BimproxyException(ErrorCodes.InvalidArguments, "'support' is required.", "Use 'fixed', 'pinned' or 'roller'."),
        };
    }

    private static List<XYZ> ReadPoints(Document document, IReadOnlyList<IReadOnlyList<double>>? values, int min, int max, string need)
    {
        if (values is null || values.Count < min || values.Count > max)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'points': " + need + ".", "Points are [x, y, z] in metres.");
        }

        return values.Select(v => StructuralElementSupport.ToInternalPoint(document, v, "points")).ToList();
    }

    private sealed record ConnectionPlan(List<ElementId> Ids, ElementId? TypeId);

    private sealed record BoundaryPlan(ElementId Host, string Geometry, List<XYZ> Points, CurveLoop? Loop, bool FixedX, bool FixedY, bool FixedZ, bool FixedRotation);
}
