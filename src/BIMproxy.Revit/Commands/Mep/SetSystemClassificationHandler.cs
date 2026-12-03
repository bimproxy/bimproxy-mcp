// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Mechanical;
using Autodesk.Revit.DB.Plumbing;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Mep;
using BIMproxy.Core.Content;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Mep;

/// <summary>Handler for <c>set_system_classification</c> (mep, Write): system type, creation, renaming and membership of duct and piping systems.</summary>
public sealed class SetSystemClassificationHandler : RevitWriteHandler<SetSystemClassificationRequest, SetSystemClassificationResult>
{
    private const int MaxNameLength = 100;

    private const int MaxNetworkElements = 5000;

    private readonly ModelTextFactory _text;

    // Set by Apply of the current call (calls run one at a time on the Revit thread): undo cannot restore everything.
    private bool _notExactlyUndoable;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    /// <param name="text">Model text factory.</param>
    public SetSystemClassificationHandler(ToolHandlerServices services, ModelTextFactory text)
        : base(services)
    {
        _text = text ?? throw new ArgumentNullException(nameof(text));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => MepCreationTools.SetSystemClassification;

    /// <inheritdoc />
    protected override bool ShouldSaveUndoRecord => !_notExactlyUndoable;

    /// <inheritdoc />
    protected override JsonTypeInfo<SetSystemClassificationRequest> RequestTypeInfo => ContractsJsonContext.Default.SetSystemClassificationRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<WriteResult<SetSystemClassificationResult>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseWriteResultSetSystemClassificationResult;

    /// <inheritdoc />
    protected override UnitsInfo? Units => UnitsInfo.MetresProject;

    /// <inheritdoc />
    protected override WritePlan Plan(WriteContext<SetSystemClassificationRequest> context)
    {
        Document document = context.Document.Document;
        SetSystemClassificationRequest request = context.Request;
        switch (request.Operation)
        {
            case MepSystemOperations.SetType:
                int count = ValidateSetType(document, request).Elements.Count;
                return new WritePlan(0, count, 0, DeletedElementKinds.None, string.Format(CultureInfo.InvariantCulture, "Change the system type of {0} element(s).", count));
            case MepSystemOperations.CreateSystem:
                int members = ValidateCreate(document, request).Connectors.Count;
                return new WritePlan(1, members, 0, DeletedElementKinds.None, string.Format(CultureInfo.InvariantCulture, "Create one system with {0} element(s).", members));
            case MepSystemOperations.Rename:
                _ = ValidateRename(document, request);
                return new WritePlan(0, 1, 0, DeletedElementKinds.None, "Rename one system.");
            case MepSystemOperations.Add:
            case MepSystemOperations.Remove:
                int moving = ValidateMembership(document, request).Elements.Count;
                return new WritePlan(0, moving + 1, 0, DeletedElementKinds.None, string.Format(CultureInfo.InvariantCulture, "Change the membership of {0} element(s).", moving));
            default:
                throw UnknownOperation();
        }
    }

    /// <inheritdoc />
    protected override UndoAvailability BuildUndoHook(WriteContext<SetSystemClassificationRequest> context, WriteChangeSnapshot changes) =>
        _notExactlyUndoable && !context.IsDryRun
            ? UndoAvailability.Unavailable("not_exactly_undoable")
            : base.BuildUndoHook(context, changes);

    /// <inheritdoc />
    protected override SetSystemClassificationResult Apply(WriteContext<SetSystemClassificationRequest> context)
    {
        _notExactlyUndoable = false;
        Document document = context.Document.Document;
        SetSystemClassificationRequest request = context.Request;
        return request.Operation switch
        {
            MepSystemOperations.SetType => SetType(context, document, request),
            MepSystemOperations.CreateSystem => CreateSystem(context, document, request),
            MepSystemOperations.Rename => Rename(context, document, request),
            MepSystemOperations.Add or MepSystemOperations.Remove => Membership(context, document, request),
            _ => throw UnknownOperation(),
        };
    }

    private static BimproxyException UnknownOperation() => new(
        ErrorCodes.InvalidArguments,
        "'operation' must be 'set_type', 'create_system', 'rename', 'add_to_system' or 'remove_from_system'.",
        "Pass one of the five operations.");

    private static BimproxyException Refused(string detail, string hint) =>
        new(ErrorCodes.InvalidArguments, "Revit refused the change: " + detail, hint);

    private static List<Element> Elements(Document document, SetSystemClassificationRequest request)
    {
        if (request.ElementIds is not { Count: > 0 and <= MepCreationTools.MaxElements } ids)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'elementIds' must hold 1 to 200 ids.", "Pass the ducts, pipes, equipment or terminals to change.");
        }

        return ids.Distinct().Select(id => MepSupport.RequireMep(document, id, "elementIds")).ToList();
    }

    private static MEPSystem RequireSystem(Document document, long? id)
    {
        if (id is not { } systemId || systemId <= 0 || document.GetElement(new ElementId(systemId)) is not MEPSystem system)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'systemId' is not an MEP system of this document.", "Call list_mep_systems to find system ids.");
        }

        return system;
    }

    private static Domain DomainOf(MEPSystem system) => system switch
    {
        MechanicalSystem => Domain.DomainHvac,
        PipingSystem => Domain.DomainPiping,
        _ => throw new BimproxyException(
            ErrorCodes.InvalidArguments,
            "Only duct (mechanical) and piping systems are supported here.",
            "Electrical circuits are not handled by this tool."),
    };

    private static Connector? ConnectorFor(Element element, Domain domain) =>
        MepSupport.FreeConnectors(element).FirstOrDefault(c => c.Domain == domain);

    private static (List<Element> Elements, ElementId SystemTypeId) ValidateSetType(Document document, SetSystemClassificationRequest request)
    {
        if (request.SystemTypeId is not { } typeId || typeId <= 0)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'systemTypeId' is required.", "Call list_mep_systems: 'systemTypes' lists them.");
        }

        List<Element> elements = Elements(document, request);
        var id = new ElementId(typeId);
        foreach (Element element in elements)
        {
            bool ok = element switch
            {
                // Duct.IsHvacSystemTypeId and Pipe.IsPipingSystemTypeId: since Revit 2014.
                Duct => Duct.IsHvacSystemTypeId(document, id),
                Pipe => Pipe.IsPipingSystemTypeId(document, id),
                _ => throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "Only ducts and pipes take a system type this way.",
                    "Flexible curves, fittings and equipment follow the system they are connected to."),
            };
            if (!ok)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "'systemTypeId' does not fit all elements: ducts need a duct (HVAC) system type, pipes a piping system type.",
                    "Call list_mep_systems: 'systemTypes' tells the kind of each type.");
            }
        }

        return (elements, id);
    }

    private static (ElementType Type, string? Name, List<Connector> Connectors) ValidateCreate(Document document, SetSystemClassificationRequest request)
    {
        ElementType? type = request.SystemTypeId is { } typeId && typeId > 0 ? document.GetElement(new ElementId(typeId)) as ElementType : null;
        if (type is not (MechanicalSystemType or PipingSystemType))
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'systemTypeId' is not a duct or piping system type.", "Call list_mep_systems: 'systemTypes' lists them.");
        }

        string? name = CheckName(request.Name, required: false);
        Domain domain = type is MechanicalSystemType ? Domain.DomainHvac : Domain.DomainPiping;
        List<Connector> connectors = Elements(document, request)
            .Select(e => ConnectorFor(e, domain)
                ?? throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "An element has no free connector of the " + (domain == Domain.DomainHvac ? "duct" : "piping") + " domain.",
                    "Use get_connectors to see the connectors, or pick equipment and terminals with free connectors."))
            .ToList();
        return (type, name, connectors);
    }

    private static (MEPSystem System, string Name) ValidateRename(Document document, SetSystemClassificationRequest request)
    {
        MEPSystem system = RequireSystem(document, request.SystemId);
        return (system, CheckName(request.Name, required: true)!);
    }

    private static (MEPSystem System, Domain Domain, List<Element> Elements, bool Add) ValidateMembership(Document document, SetSystemClassificationRequest request)
    {
        MEPSystem system = RequireSystem(document, request.SystemId);
        Domain domain = DomainOf(system);
        bool add = request.Operation == MepSystemOperations.Add;
        List<Element> elements = Elements(document, request);
        foreach (Element element in elements)
        {
            if (add)
            {
                Connector connector = ConnectorFor(element, domain)
                    ?? throw new BimproxyException(
                        ErrorCodes.InvalidArguments,
                        "An element has no free connector of the system's domain.",
                        "Use get_connectors to see the connectors of the elements.");

                // Moving an element from one system to another cannot be undone exactly: refuse it, the caller removes it first.
                if (connector.MEPSystem is { } current)
                {
                    throw new BimproxyException(
                        ErrorCodes.InvalidArguments,
                        "Element " + RevitElements.ToInt64(element.Id).ToString(CultureInfo.InvariantCulture) + " already belongs to system "
                            + RevitElements.ToInt64(current.Id).ToString(CultureInfo.InvariantCulture) + ".",
                        "Call remove_from_system on its current system first, then add_to_system.");
                }
            }

            if (!add && !MepSupport.ConnectorsOf(element).Any(c => c.MEPSystem?.Id == system.Id))
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "An element is not in this system.", "Use get_connectors: the connectors list their system.");
            }
        }

        return (system, domain, elements, add);
    }

    private static string? CheckName(string? name, bool required)
    {
        string? trimmed = string.IsNullOrWhiteSpace(name) ? null : name!.Trim();
        if (trimmed is null && required)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'name' is required.", "Pass the new system name.");
        }

        if (trimmed is { Length: > MaxNameLength })
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'name' is longer than 100 characters.", "Use a shorter name.");
        }

        return trimmed;
    }

    private static BuiltInParameter TypeParameterOf(Element element) =>
        element is Duct ? BuiltInParameter.RBS_DUCT_SYSTEM_TYPE_PARAM : BuiltInParameter.RBS_PIPING_SYSTEM_TYPE_PARAM;

    private static ElementId? TypeOf(Element element) => element.get_Parameter(TypeParameterOf(element))?.AsElementId();

    private static HashSet<long> SystemIds(Document document)
    {
        var ids = new HashSet<long>();
        foreach (Type systemClass in new[] { typeof(MechanicalSystem), typeof(PipingSystem) })
        {
            using var collector = new FilteredElementCollector(document);
            foreach (Element system in collector.OfClass(systemClass).WhereElementIsNotElementType())
            {
                _ = ids.Add(RevitElements.ToInt64(system.Id));
            }
        }

        return ids;
    }

    /// <summary>Walks the ducts and pipes connected to the elements: a system type change spreads through them.</summary>
    private static (Dictionary<long, (Element Element, ElementId? Type)> Snapshot, bool Complete) SnapshotNetwork(IEnumerable<Element> seeds)
    {
        var snapshot = new Dictionary<long, (Element Element, ElementId? Type)>();
        var seen = new HashSet<long>();
        var queue = new Queue<Element>();
        foreach (Element seed in seeds)
        {
            if (seen.Add(RevitElements.ToInt64(seed.Id)))
            {
                queue.Enqueue(seed);
            }
        }

        while (queue.Count > 0)
        {
            Element current = queue.Dequeue();
            if (current is Duct or Pipe)
            {
                snapshot[RevitElements.ToInt64(current.Id)] = (current, TypeOf(current));
            }

            foreach (Connector connector in MepSupport.ConnectorsOf(current).Where(MepSupport.IsPhysical))
            {
                foreach (Connector peer in MepSupport.Peers(connector))
                {
                    if (!seen.Add(RevitElements.ToInt64(peer.Owner.Id)))
                    {
                        continue;
                    }

                    if (seen.Count > MaxNetworkElements)
                    {
                        return (snapshot, false);
                    }

                    queue.Enqueue(peer.Owner);
                }
            }
        }

        return (snapshot, true);
    }

    private void LimitUndo(WriteContext<SetSystemClassificationRequest> context, string detail)
    {
        _notExactlyUndoable = true;
        context.Warn("not_exactly_undoable", detail + " Undo is not offered: use Ctrl+Z in Revit.");
    }

    private SetSystemClassificationResult SetType(WriteContext<SetSystemClassificationRequest> context, Document document, SetSystemClassificationRequest request)
    {
        (List<Element> elements, ElementId typeId) = ValidateSetType(document, request);
        var changed = new List<Element>();
        context.Transaction("BIMproxy: set system type", () =>
        {
            // SetSystemType spreads through the connected network and may create systems: record both before the call.
            (Dictionary<long, (Element Element, ElementId? Type)> before, bool complete) = SnapshotNetwork(elements);
            if (!complete)
            {
                LimitUndo(context, "The connected network has more than " + MaxNetworkElements.ToString(CultureInfo.InvariantCulture) + " elements: its previous system types are not all recorded.");
            }

            HashSet<long> systemsBefore = SystemIds(document);
            foreach (Element element in elements)
            {
                ElementId? current = TypeOf(element);
                if (current is not null && current == typeId)
                {
                    continue;
                }

                try
                {
                    // Duct.SetSystemType: since Revit 2017. Pipe.SetSystemType: since Revit 2015.
                    if (element is Duct duct)
                    {
                        duct.SetSystemType(typeId);
                    }
                    else
                    {
                        ((Pipe)element).SetSystemType(typeId);
                    }
                }
                catch (Autodesk.Revit.Exceptions.ArgumentException ex)
                {
                    throw Refused(RevitMessage.Of(ex), "Elements that are connected to equipment may keep the type of the system they belong to.");
                }
                catch (Autodesk.Revit.Exceptions.InvalidOperationException ex)
                {
                    throw Refused(RevitMessage.Of(ex), "Elements that are connected to equipment may keep the type of the system they belong to.");
                }
            }

            foreach (KeyValuePair<long, (Element Element, ElementId? Type)> entry in before.OrderBy(p => p.Key))
            {
                long id = entry.Key;
                Element element = entry.Value.Element;
                ElementId? previous = entry.Value.Type;
                ElementId? now = TypeOf(element);
                if (now is not null && previous is not null && now == previous)
                {
                    continue;
                }

                if (previous is null || previous == ElementId.InvalidElementId)
                {
                    LimitUndo(context, "The previous system type of element " + id.ToString(CultureInfo.InvariantCulture) + " is not known.");
                }
                else
                {
                    context.RecordUndoOperation(new UndoOperation(
                        id,
                        element.UniqueId,
                        UndoOperationKind.RestoreMepConnectivity,
                        ParameterKey: MepSupport.KeySystemType,
                        ElementIdValue: RevitElements.ToInt64(previous)));
                }

                changed.Add(element);
            }

            // Systems created by the call are deleted on undo; systems that vanished cannot be brought back.
            HashSet<long> systemsAfter = SystemIds(document);
            foreach (long id in systemsAfter.Where(i => !systemsBefore.Contains(i)).OrderBy(i => i))
            {
                if (document.GetElement(new ElementId(id)) is { } created)
                {
                    context.RecordCreated(created);
                }
            }

            if (systemsBefore.Any(i => !systemsAfter.Contains(i)))
            {
                LimitUndo(context, "Revit removed a system that became empty.");
            }
        });

        foreach (Element element in changed)
        {
            context.RecordModified(element);
        }

        return new SetSystemClassificationResult(request.Operation, null, null, changed.Select(RevitElements.ToRef).ToList());
    }

    private SetSystemClassificationResult CreateSystem(WriteContext<SetSystemClassificationRequest> context, Document document, SetSystemClassificationRequest request)
    {
        (ElementType type, string? name, List<Connector> connectors) = ValidateCreate(document, request);
        MEPSystem system = context.Transaction("BIMproxy: create MEP system", () =>
        {
            MEPSystem created;
            try
            {
                // MechanicalSystem.Create and PipingSystem.Create (Document, ElementId, string): since Revit 2011.
                created = type is MechanicalSystemType
                    ? (name is null ? MechanicalSystem.Create(document, type.Id) : MechanicalSystem.Create(document, type.Id, name))
                    : (name is null ? PipingSystem.Create(document, type.Id) : PipingSystem.Create(document, type.Id, name));
                var set = new ConnectorSet();
                foreach (Connector connector in connectors)
                {
                    _ = set.Insert(connector);
                }

                // MEPSystem.Add(ConnectorSet): no since tag (old).
                created.Add(set);
            }
            catch (Exception ex) when (ex is Autodesk.Revit.Exceptions.ArgumentException or Autodesk.Revit.Exceptions.InvalidOperationException)
            {
                throw Refused(RevitMessage.Of(ex), "Pick equipment or terminals whose free connectors match the system classification.");
            }

            return created;
        });

        context.RecordCreated(system);
        return new SetSystemClassificationResult(
            request.Operation,
            RevitElements.ToRef(system),
            _text.Create(system.Name, DataClass.FreeText),
            connectors.Select(c => RevitElements.ToRef(c.Owner)).ToList());
    }

    private SetSystemClassificationResult Rename(WriteContext<SetSystemClassificationRequest> context, Document document, SetSystemClassificationRequest request)
    {
        (MEPSystem system, string name) = ValidateRename(document, request);
        context.Transaction("BIMproxy: rename MEP system", () =>
        {
            Parameter? parameter = system.get_Parameter(BuiltInParameter.RBS_SYSTEM_NAME_PARAM);
            try
            {
                if (parameter is { IsReadOnly: false })
                {
                    context.RecordUndoParameter(system, parameter, BuiltInParameter.RBS_SYSTEM_NAME_PARAM.ToString(), isTypeParameter: false);
                    ParameterWrites.SetParameterOrThrow(parameter, name, "the name of the system");
                }
                else
                {
                    context.RecordUndoElementName(system);
                    system.Name = name;
                }
            }
            catch (Exception ex) when (ex is Autodesk.Revit.Exceptions.ArgumentException or Autodesk.Revit.Exceptions.InvalidOperationException)
            {
                throw Refused(RevitMessage.Of(ex), "System names must be unique.");
            }
        });

        context.RecordModified(system);
        return new SetSystemClassificationResult(request.Operation, RevitElements.ToRef(system), _text.Create(system.Name, DataClass.FreeText), []);
    }

    private SetSystemClassificationResult Membership(WriteContext<SetSystemClassificationRequest> context, Document document, SetSystemClassificationRequest request)
    {
        (MEPSystem system, Domain domain, List<Element> elements, bool add) = ValidateMembership(document, request);
        context.Transaction(add ? "BIMproxy: add to MEP system" : "BIMproxy: remove from MEP system", () =>
        {
            try
            {
                if (add)
                {
                    var set = new ConnectorSet();
                    foreach (Element element in elements)
                    {
                        _ = set.Insert(ConnectorFor(element, domain)!);
                    }

                    context.RecordUndoOperation(new UndoOperation(
                        RevitElements.ToInt64(system.Id),
                        system.UniqueId,
                        UndoOperationKind.RestoreMepConnectivity,
                        ParameterKey: MepSupport.KeySystemAdd,
                        StringValue: string.Join(",", elements.Select(e => RevitElements.ToInt64(e.Id).ToString(CultureInfo.InvariantCulture)))));

                    // MEPSystem.Add(ConnectorSet): no since tag (old).
                    system.Add(set);
                }
                else
                {
                    IEnumerable<string> pairs = elements.SelectMany(e => MepSupport.ConnectorsOf(e)
                        .Where(c => c.MEPSystem?.Id == system.Id)
                        .Select(c => RevitElements.ToInt64(e.Id).ToString(CultureInfo.InvariantCulture) + ":" + c.Id.ToString(CultureInfo.InvariantCulture)));
                    context.RecordUndoOperation(new UndoOperation(
                        RevitElements.ToInt64(system.Id),
                        system.UniqueId,
                        UndoOperationKind.RestoreMepConnectivity,
                        ParameterKey: MepSupport.KeySystemRemove,
                        StringValue: string.Join(",", pairs)));

                    // MEPSystem.Remove(ICollection<ElementId>): no since tag (old).
                    system.Remove(elements.Select(e => e.Id).ToList());
                }
            }
            catch (Exception ex) when (ex is Autodesk.Revit.Exceptions.ArgumentException or Autodesk.Revit.Exceptions.InvalidOperationException)
            {
                throw Refused(RevitMessage.Of(ex), "A system keeps at least one terminal, and elements connected to the base equipment cannot be removed.");
            }
        });

        context.RecordModified(system);
        foreach (Element element in elements)
        {
            context.RecordModified(element);
        }

        return new SetSystemClassificationResult(
            request.Operation,
            RevitElements.ToRef(system),
            _text.Create(system.Name, DataClass.FreeText),
            elements.Select(RevitElements.ToRef).ToList());
    }
}
