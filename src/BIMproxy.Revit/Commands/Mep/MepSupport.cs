// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Electrical;
using Autodesk.Revit.DB.Mechanical;
using Autodesk.Revit.DB.Plumbing;
using BIMproxy.Contracts.Responses;
using BIMproxy.Core.Privacy;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.Commands.Analysis;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Mep;

/// <summary>Shared helpers of the MEP tools: connectors, sizes, roles and undo.</summary>
internal static class MepSupport
{
    /// <summary>Undo key: disconnect two connectors.</summary>
    public const string KeyDisconnect = "disconnect";

    /// <summary>Undo key: restore a system type.</summary>
    public const string KeySystemType = "systemType";

    /// <summary>Undo key: remove elements added to a system.</summary>
    public const string KeySystemAdd = "systemAdd";

    /// <summary>Undo key: add elements removed from a system.</summary>
    public const string KeySystemRemove = "systemRemove";

    /// <summary>Undo key: delete the fitting inserted by the call, before the curves it trimmed are restored.</summary>
    public const string KeyDeleteFitting = "deleteFitting";

    /// <summary>Distance in metres under which two connectors count as touching.</summary>
    public const double TouchMetres = 0.005;

    /// <summary>Gets the connector manager of an element, or null when it has none.</summary>
    /// <param name="element">The element.</param>
    /// <returns>The manager, or null.</returns>
    public static ConnectorManager? ManagerOf(Element element) => element switch
    {
        MEPCurve curve => curve.ConnectorManager,
        FamilyInstance instance => instance.MEPModel?.ConnectorManager,
        _ => null,
    };

    /// <summary>Gets the connectors of an element (empty for elements without MEP connectors).</summary>
    /// <param name="element">The element.</param>
    /// <returns>The connectors.</returns>
    public static List<Connector> ConnectorsOf(Element element)
    {
        var list = new List<Connector>();
        if (ManagerOf(element)?.Connectors is { } set)
        {
            foreach (Connector connector in set)
            {
                list.Add(connector);
            }
        }

        return list;
    }

    /// <summary>Tells whether a connector is a physical one (the ends and taps of curves and fittings), not a logical system connector.</summary>
    /// <param name="connector">The connector.</param>
    /// <returns>True for physical connectors.</returns>
    public static bool IsPhysical(Connector connector) =>
        connector.ConnectorType is ConnectorType.End or ConnectorType.Curve or ConnectorType.Physical;

    /// <summary>Gets the free physical connectors of an element.</summary>
    /// <param name="element">The element.</param>
    /// <returns>Connectors that are not connected.</returns>
    public static List<Connector> FreeConnectors(Element element) =>
        ConnectorsOf(element).Where(c => IsPhysical(c) && !c.IsConnected).ToList();

    /// <summary>Resolves an element that has MEP connectors, or refuses.</summary>
    /// <param name="document">The document.</param>
    /// <param name="id">The element id.</param>
    /// <param name="parameterName">JSON name of the argument.</param>
    /// <returns>The element.</returns>
    public static Element RequireMep(Document document, long id, string parameterName)
    {
        Element? element = id > 0 ? document.GetElement(new ElementId(id)) : null;
        if (element is null || element is ElementType || ManagerOf(element) is null)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'" + parameterName + "' is not an MEP element with connectors (curve, fitting, equipment, terminal).",
                "Check the id with query_elements or list_mep_systems.",
                ErrorDetails.Technical((parameterName, id.ToString(CultureInfo.InvariantCulture))));
        }

        return element;
    }

    /// <summary>Finds the free physical connector of an element nearest to a point.</summary>
    /// <param name="element">The element.</param>
    /// <param name="point">Point in internal feet.</param>
    /// <returns>The connector, or null when there is none.</returns>
    public static Connector? NearestFree(Element element, XYZ point) =>
        FreeConnectors(element).OrderBy(c => c.Origin.DistanceTo(point)).FirstOrDefault();

    /// <summary>Finds the pair of free connectors of two elements with the smallest distance, in the same domain.</summary>
    /// <param name="first">First element.</param>
    /// <param name="second">Second element.</param>
    /// <returns>The pair, or null when there is none.</returns>
    public static (Connector First, Connector Second)? NearestPair(Element first, Element second)
    {
        (Connector First, Connector Second)? best = null;
        double bestDistance = double.MaxValue;
        foreach (Connector a in FreeConnectors(first))
        {
            foreach (Connector b in FreeConnectors(second))
            {
                if (a.Domain != b.Domain)
                {
                    continue;
                }

                double distance = a.Origin.DistanceTo(b.Origin);
                if (distance < bestDistance)
                {
                    bestDistance = distance;
                    best = (a, b);
                }
            }
        }

        return best;
    }

    /// <summary>Gets the role of an MEP element for the network tools.</summary>
    /// <param name="element">The element.</param>
    /// <returns>'curve', 'fitting', 'equipment' or 'other'.</returns>
    public static string RoleOf(Element element) => element switch
    {
        MEPCurve => "curve",
        FamilyInstance { MEPModel: MechanicalFitting } => "fitting",
        FamilyInstance { MEPModel: not null } => "equipment",
        _ => "other",
    };

    /// <summary>Gets the built-in category name of an element, or an empty string.</summary>
    /// <param name="element">The element.</param>
    /// <returns>For example <c>OST_DuctCurves</c>.</returns>
    public static string CategoryOf(Element element) =>
        element.Category is { } category && category.BuiltInCategory != BuiltInCategory.INVALID ? category.BuiltInCategory.ToString() : string.Empty;

    /// <summary>Gets the length of a curve element in metres, or null.</summary>
    /// <param name="element">The element.</param>
    /// <returns>Length in metres.</returns>
    public static double? LengthMetres(Element element) =>
        element is MEPCurve { Location: LocationCurve { Curve: { } curve } } ? AnalysisSupport.Metres(curve.Length) : null;

    /// <summary>Builds the size text of a curve ('d0.2' or '0.4x0.2', metres), or null.</summary>
    /// <param name="element">The element.</param>
    /// <returns>The size text.</returns>
    public static string? SizeOf(Element element)
    {
        if (element is not MEPCurve curve)
        {
            return null;
        }

        if (element is CableTray && element.get_Parameter(BuiltInParameter.RBS_CABLETRAY_WIDTH_PARAM) is { HasValue: true } trayWidth)
        {
            double trayHeight = element.get_Parameter(BuiltInParameter.RBS_CABLETRAY_HEIGHT_PARAM)?.AsDouble() ?? 0;
            return SizeText(trayWidth.AsDouble(), trayHeight);
        }

        if (element is Conduit && element.get_Parameter(BuiltInParameter.RBS_CONDUIT_DIAMETER_PARAM) is { HasValue: true } conduitSize)
        {
            return "d" + Format(AnalysisSupport.Metres(conduitSize.AsDouble()));
        }

        if (curve.ConnectorManager?.Connectors is { } set)
        {
            foreach (Connector connector in set)
            {
                if (IsPhysical(connector))
                {
                    return SizeOf(connector);
                }
            }
        }

        return null;
    }

    /// <summary>Builds the size text of a connector ('d0.2' or '0.4x0.2', metres), or null.</summary>
    /// <param name="connector">The connector.</param>
    /// <returns>The size text.</returns>
    public static string? SizeOf(Connector connector)
    {
        (string? shape, double? diameter, double? width, double? height) = Dimensions(connector);
        if (shape is null)
        {
            return null;
        }

        return diameter is { } d ? "d" + Format(d) : Format(width ?? 0) + "x" + Format(height ?? 0);
    }

    /// <summary>Reads the shape and size of a connector in metres.</summary>
    /// <param name="connector">The connector.</param>
    /// <returns>Shape ('round', 'rectangular', 'oval') and the sizes that apply.</returns>
    public static (string? Shape, double? Diameter, double? Width, double? Height) Dimensions(Connector connector)
    {
        try
        {
            switch (connector.Shape)
            {
                case ConnectorProfileType.Round:
                    return ("round", AnalysisSupport.Metres(connector.Radius * 2), null, null);
                case ConnectorProfileType.Rectangular:
                    return ("rectangular", null, AnalysisSupport.Metres(connector.Width), AnalysisSupport.Metres(connector.Height));
                case ConnectorProfileType.Oval:
                    return ("oval", null, AnalysisSupport.Metres(connector.Width), AnalysisSupport.Metres(connector.Height));
                default:
                    return (null, null, null, null);
            }
        }
        catch (Autodesk.Revit.Exceptions.InvalidOperationException)
        {
            // Logical connectors and some family connectors have no size: the size is simply not reported.
            return (null, null, null, null);
        }
    }

    /// <summary>Gets the position of a connector in project metres.</summary>
    /// <param name="toProject">Transform from <see cref="AnalysisSupport.InternalToProject"/>.</param>
    /// <param name="connector">The connector.</param>
    /// <returns>[x, y, z].</returns>
    public static IReadOnlyList<double> PositionOf(Transform toProject, Connector connector) =>
        AnalysisSupport.ToProject(toProject, connector.Origin);

    /// <summary>Gets the elements a connector is connected to, skipping logical (system) references.</summary>
    /// <param name="connector">The connector.</param>
    /// <returns>The connectors it is connected to.</returns>
    public static List<Connector> Peers(Connector connector)
    {
        var peers = new List<Connector>();
        if (!connector.IsConnected)
        {
            return peers;
        }

        foreach (Connector other in connector.AllRefs)
        {
            if (other.Owner is { } owner && owner is not MEPSystem && owner.Id != connector.Owner.Id && IsPhysical(other))
            {
                peers.Add(other);
            }
        }

        return peers;
    }

    /// <summary>
    /// Gets every element of a system: the network of ducts, pipes and fittings (<c>DuctNetwork</c>, <c>PipingNetwork</c>), the terminals
    /// (<c>MEPSystem.Elements</c>, which holds terminals only) and the base equipment. Sorted by id, without duplicates.
    /// </summary>
    /// <param name="system">The system.</param>
    /// <returns>The members.</returns>
    public static List<Element> MembersOf(MEPSystem system)
    {
        var byId = new Dictionary<long, Element>();
        void Add(Element? element)
        {
            if (element is not null)
            {
                byId[RevitElements.ToInt64(element.Id)] = element;
            }
        }

        // MechanicalSystem.DuctNetwork and PipingSystem.PipingNetwork: no since tag (old); both leave out terminals and equipment.
        System.Collections.IEnumerable? network = system switch
        {
            MechanicalSystem mechanical => mechanical.DuctNetwork,
            PipingSystem piping => piping.PipingNetwork,
            _ => null,
        };
        if (network is not null)
        {
            foreach (object member in network)
            {
                Add(member as Element);
            }
        }

        if (system.Elements is { } terminals)
        {
            foreach (Element member in terminals)
            {
                Add(member);
            }
        }

        Add(system.BaseEquipment);
        return byId.OrderBy(p => p.Key).Select(p => p.Value).ToList();
    }

    /// <summary>Gets the system of a connector, or null.</summary>
    /// <param name="connector">The connector.</param>
    /// <returns>The system.</returns>
    public static MEPSystem? SystemOf(Connector connector) => connector.MEPSystem;

    /// <summary>Gets the system classification text of a connector by its domain, or null.</summary>
    /// <param name="connector">The connector.</param>
    /// <returns>For example <c>SupplyAir</c> or <c>DomesticColdWater</c>.</returns>
    public static string? SystemTypeOf(Connector connector)
    {
        try
        {
            return connector.Domain switch
            {
                Domain.DomainHvac => connector.DuctSystemType.ToString(),
                Domain.DomainPiping => connector.PipeSystemType.ToString(),
                Domain.DomainElectrical => connector.ElectricalSystemType.ToString(),
                _ => null,
            };
        }
        catch (Autodesk.Revit.Exceptions.InvalidOperationException)
        {
            // A connector that holds no system type (a logical or tap connector): nothing to report.
            return null;
        }
    }

    /// <summary>Gets the flow direction text of a connector, or null.</summary>
    /// <param name="connector">The connector.</param>
    /// <returns>'in', 'out', 'bidirectional', 'undefined' or null.</returns>
    public static string? DirectionOf(Connector connector)
    {
        if (connector.Domain is not (Domain.DomainHvac or Domain.DomainPiping))
        {
            return null;
        }

        try
        {
            return connector.Direction switch
            {
                FlowDirectionType.In => "in",
                FlowDirectionType.Out => "out",
                FlowDirectionType.Bidirectional => "bidirectional",
                _ => "undefined",
            };
        }
        catch (Autodesk.Revit.Exceptions.InvalidOperationException)
        {
            // Connectors of curves have no assigned direction: nothing to report.
            return null;
        }
    }

    /// <summary>Formats a length in metres for size texts.</summary>
    /// <param name="metres">Length in metres.</param>
    /// <returns>Invariant text.</returns>
    public static string Format(double metres) => metres.ToString("0.###", CultureInfo.InvariantCulture);

    /// <summary>Records the undo of a direct connection of two connectors, plus a marker on the second element.</summary>
    /// <typeparam name="TRequest">Request type.</typeparam>
    /// <param name="context">Write context.</param>
    /// <param name="first">First connector.</param>
    /// <param name="second">Second connector.</param>
    public static void RecordConnection<TRequest>(WriteContext<TRequest> context, Connector first, Connector second)
        where TRequest : BIMproxy.Contracts.Requests.WriteRequest
    {
        Element a = first.Owner;
        Element b = second.Owner;
        context.RecordUndoOperation(new UndoOperation(
            RevitElements.ToInt64(a.Id),
            a.UniqueId,
            UndoOperationKind.RestoreMepConnectivity,
            ParameterKey: KeyDisconnect,
            StringValue: first.Id.ToString(CultureInfo.InvariantCulture) + ";" + second.Id.ToString(CultureInfo.InvariantCulture),
            ElementIdValue: RevitElements.ToInt64(b.Id)));
        context.RecordUndoOperation(new UndoOperation(
            RevitElements.ToInt64(b.Id),
            b.UniqueId,
            UndoOperationKind.RestoreMepConnectivity));
        context.RecordModified(a);
        context.RecordModified(b);
    }

    /// <summary>Restores connectivity recorded by <see cref="RecordConnection{TRequest}"/> and the system operations. Runs inside the undo transaction.</summary>
    /// <param name="document">The document.</param>
    /// <param name="element">The element of the operation.</param>
    /// <param name="operation">The undo operation.</param>
    public static void Undo(Document document, Element element, UndoOperation operation)
    {
        switch (operation.ParameterKey)
        {
            case KeyDisconnect:
                UndoDisconnect(document, element, operation);
                break;
            case KeyDeleteFitting:
                UndoDeleteFitting(document, element);
                break;
            case KeySystemType:
                UndoSystemType(element, operation);
                break;
            case KeySystemAdd:
                UndoSystemAdd(element, operation);
                break;
            case KeySystemRemove:
                UndoSystemRemove(document, element, operation);
                break;
        }
    }

    private static void UndoDisconnect(Document document, Element element, UndoOperation operation)
    {
        if (operation.ElementIdValue is not { } otherId || operation.StringValue is not { } ids || document.GetElement(new ElementId(otherId)) is not { } other)
        {
            return;
        }

        string[] parts = ids.Split(';');
        if (parts.Length != 2
            || !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out int firstId)
            || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int secondId))
        {
            return;
        }

        // ConnectorManager.Lookup: since Revit 2016.
        Connector? a = ManagerOf(element)?.Lookup(firstId);
        Connector? b = ManagerOf(other)?.Lookup(secondId);
        if (a is not null && b is not null && a.IsConnectedTo(b))
        {
            a.DisconnectFrom(b);
        }
    }

    private static void UndoDeleteFitting(Document document, Element element)
    {
        // The fitting goes first, so that restoring the line of each curve afterwards does not drag it along.
        if (element is FamilyInstance { MEPModel: not null } && element.IsValidObject)
        {
            _ = document.Delete(element.Id);
        }
    }

    private static void UndoSystemType(Element element, UndoOperation operation)
    {
        if (operation.ElementIdValue is not { } typeId)
        {
            return;
        }

        var id = new ElementId(typeId);
        switch (element)
        {
            case Duct duct:
                // Duct.SetSystemType: since Revit 2017.
                duct.SetSystemType(id);
                break;
            case Pipe pipe:
                // Pipe.SetSystemType: since Revit 2015.
                pipe.SetSystemType(id);
                break;
        }
    }

    private static void UndoSystemAdd(Element element, UndoOperation operation)
    {
        if (element is not MEPSystem system || operation.StringValue is not { Length: > 0 } text)
        {
            return;
        }

        var ids = new List<ElementId>();
        foreach (string part in text.Split(','))
        {
            if (long.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out long value))
            {
                ids.Add(new ElementId(value));
            }
        }

        if (ids.Count > 0)
        {
            // MEPSystem.Remove(ICollection<ElementId>): no since tag (old).
            system.Remove(ids);
        }
    }

    private static void UndoSystemRemove(Document document, Element element, UndoOperation operation)
    {
        if (element is not MEPSystem system || operation.StringValue is not { Length: > 0 } text)
        {
            return;
        }

        var set = new ConnectorSet();
        foreach (string part in text.Split(','))
        {
            string[] pair = part.Split(':');
            if (pair.Length == 2
                && long.TryParse(pair[0], NumberStyles.None, CultureInfo.InvariantCulture, out long ownerId)
                && int.TryParse(pair[1], NumberStyles.None, CultureInfo.InvariantCulture, out int connectorId)
                && document.GetElement(new ElementId(ownerId)) is { } owner
                && ManagerOf(owner)?.Lookup(connectorId) is { } connector)
            {
                _ = set.Insert(connector);
            }
        }

        if (!set.IsEmpty)
        {
            // MEPSystem.Add(ConnectorSet): no since tag (old).
            system.Add(set);
        }
    }

    private static string SizeText(double widthFeet, double heightFeet) =>
        Format(AnalysisSupport.Metres(widthFeet)) + "x" + Format(AnalysisSupport.Metres(heightFeet));
}
