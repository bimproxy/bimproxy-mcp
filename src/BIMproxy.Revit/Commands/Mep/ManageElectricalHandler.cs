// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Electrical;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Mep;
using BIMproxy.Core.Content;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Mep;
using BIMproxy.Core.Privacy;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.Commands.Analysis;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Tools;
using ModelText = BIMproxy.Contracts.Model.ModelText;

namespace BIMproxy.Revit.Commands.Mep;

/// <summary>Handler for <c>manage_electrical</c> (mep, Write): circuits, wires and panel schedules.</summary>
public sealed class ManageElectricalHandler : RevitWriteHandler<ManageElectricalRequest, ManageElectricalResult>
{
    private readonly ModelTextFactory _text;

    // Set by Apply of the current call (calls run one at a time on the Revit thread)
    private bool _notExactlyUndoable;

    /// <summary>Initializes a new instance.</summary>
    public ManageElectricalHandler(ToolHandlerServices services, ModelTextFactory text)
        : base(services)
    {
        _text = text ?? throw new ArgumentNullException(nameof(text));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => MepEditingTools.ManageElectrical;

    /// <inheritdoc />
    protected override bool ShouldSaveUndoRecord => !_notExactlyUndoable;

    /// <inheritdoc />
    protected override JsonTypeInfo<ManageElectricalRequest> RequestTypeInfo => ContractsJsonContext.Default.ManageElectricalRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<WriteResult<ManageElectricalResult>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseWriteResultManageElectricalResult;

    /// <inheritdoc />
    protected override UnitsInfo? Units => UnitsInfo.MetresProject;

    /// <inheritdoc />
    protected override WritePlan Plan(WriteContext<ManageElectricalRequest> context)
    {
        Document document = context.Document.Document;
        ManageElectricalRequest request = context.Request;
        switch (request.Operation)
        {
            case ElectricalOperations.CreateCircuit:
                int members = ValidateCreateCircuit(document, request).Elements.Count;
                return new WritePlan(1, members, 0, DeletedElementKinds.None, Count("Create one circuit with {0} element(s).", members));
            case ElectricalOperations.AddToCircuit:
            case ElectricalOperations.RemoveFromCircuit:
                int moving = ValidateMembership(document, request).Elements.Count;
                return new WritePlan(0, moving + 1, 0, DeletedElementKinds.None, Count("Change the elements of one circuit ({0}).", moving));
            case ElectricalOperations.SelectPanel:
            case ElectricalOperations.DisconnectPanel:
                _ = ValidatePanelChange(document, request);
                return new WritePlan(0, 2, 0, DeletedElementKinds.None, request.Operation == ElectricalOperations.SelectPanel ? "Connect one circuit to a panel." : "Disconnect one circuit from its panel.");
            case ElectricalOperations.CreateWire:
                _ = ValidateWire(document, request);
                return new WritePlan(1, 0, 0, DeletedElementKinds.None, "Draw one wire.");
            case ElectricalOperations.CreatePanelSchedule:
                _ = ValidateCreateSchedule(document, request);
                return new WritePlan(1, 0, 0, DeletedElementKinds.None, "Create one panel schedule.");
            case ElectricalOperations.MoveSlot:
            case ElectricalOperations.AddSpare:
            case ElectricalOperations.AddSpace:
            case ElectricalOperations.RemoveSlot:
            case ElectricalOperations.LockSlot:
                _ = ValidateSlot(document, request);
                return new WritePlan(0, 1, 0, DeletedElementKinds.None, "Change one slot of a panel schedule.");
            default:
                throw UnknownOperation();
        }
    }

    /// <inheritdoc />
    protected override UndoAvailability BuildUndoHook(WriteContext<ManageElectricalRequest> context, WriteChangeSnapshot changes) =>
        _notExactlyUndoable && !context.IsDryRun
            ? UndoAvailability.Unavailable("not_exactly_undoable")
            : base.BuildUndoHook(context, changes);

    /// <inheritdoc />
    protected override ManageElectricalResult Apply(WriteContext<ManageElectricalRequest> context)
    {
        _notExactlyUndoable = false;
        Document document = context.Document.Document;
        ManageElectricalRequest request = context.Request;
        return request.Operation switch
        {
            ElectricalOperations.CreateCircuit => CreateCircuit(context, document, request),
            ElectricalOperations.AddToCircuit or ElectricalOperations.RemoveFromCircuit => Membership(context, document, request),
            ElectricalOperations.SelectPanel or ElectricalOperations.DisconnectPanel => PanelChange(context, document, request),
            ElectricalOperations.CreateWire => CreateWire(context, document, request),
            ElectricalOperations.CreatePanelSchedule => CreateSchedule(context, document, request),
            ElectricalOperations.MoveSlot or ElectricalOperations.AddSpare or ElectricalOperations.AddSpace
                or ElectricalOperations.RemoveSlot or ElectricalOperations.LockSlot => Slot(context, document, request),
            _ => throw UnknownOperation(),
        };
    }

    private static string Count(string format, int count) => string.Format(CultureInfo.InvariantCulture, format, count);

    private static string Id(Element element) => RevitElements.ToInt64(element.Id).ToString(CultureInfo.InvariantCulture);

    private static BimproxyException UnknownOperation() => new(
        ErrorCodes.InvalidArguments,
        "'operation' is not an operation of manage_electrical.",
        "Pass one of the operations listed in 'validValues'.",
        ErrorDetails.Technical(("validValues", string.Join(", ", ElectricalOperations.All))));

    private static BimproxyException Invalid(string message, string hint) => new(ErrorCodes.InvalidArguments, message, hint);

    private static BimproxyException Refused(Exception ex, string hint) => Invalid("Revit refused the change: " + RevitMessage.Of(ex), hint);

    private void LimitUndo(WriteContext<ManageElectricalRequest> context, string detail)
    {
        _notExactlyUndoable = true;
        context.Warn("not_exactly_undoable", detail + " Undo is not offered: use Ctrl+Z in Revit.");
    }

    private ModelText? NumberOf(ElectricalSystem circuit) => _text.Create(circuit.CircuitNumber ?? string.Empty, DataClass.Technical);

    private static bool HasElectricalConnector(Element element) =>
        MepSupport.ConnectorsOf(element).Any(c => c.Domain == Domain.DomainElectrical);

    private static List<FamilyInstance> Devices(Document document, ManageElectricalRequest request)
    {
        if (request.ElementIds is not { Count: > 0 and <= MepEditingTools.MaxElements } ids)
        {
            throw Invalid("'elementIds' must hold 1 to 200 ids.", "Pass the devices, fixtures or equipment.");
        }

        var devices = new List<FamilyInstance>();
        foreach (long id in ids.Distinct())
        {
            if ((id > 0 ? document.GetElement(new ElementId(id)) : null) is not FamilyInstance instance || !HasElectricalConnector(instance))
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "An element of 'elementIds' is not a device, fixture or equipment with an electrical connector.",
                    "Use get_connectors to see the connectors of the elements.",
                    ErrorDetails.Technical(("elementId", id.ToString(CultureInfo.InvariantCulture))));
            }

            devices.Add(instance);
        }

        return devices;
    }

    private static ElectricalSystem RequireCircuit(Document document, long? id) =>
        (id is { } value && value > 0 ? document.GetElement(new ElementId(value)) : null) as ElectricalSystem
            ?? throw Invalid("'circuitId' is not an electrical circuit of this document.", "list_mep_systems with 'domain': 'electrical' lists the circuits.");

    private static FamilyInstance RequirePanel(Document document, long? id) =>
        (id is { } value && value > 0 ? document.GetElement(new ElementId(value)) : null) is FamilyInstance { Category.BuiltInCategory: BuiltInCategory.OST_ElectricalEquipment } panel
            ? panel
            : throw Invalid("'panelId' is not an electrical panel (electrical equipment).", "Find panels with query_elements (category OST_ElectricalEquipment).");

    private static HashSet<long> MembersOf(ElectricalSystem circuit)
    {
        var ids = new HashSet<long>();
        if (circuit.Elements is { } members)
        {
            foreach (Element member in members)
            {
                _ = ids.Add(RevitElements.ToInt64(member.Id));
            }
        }

        return ids;
    }

    // ---- circuits ----

    private static (List<FamilyInstance> Elements, ElectricalSystemType Type) ValidateCreateCircuit(Document document, ManageElectricalRequest request)
    {
        if (MepVocabulary.CircuitTypeToRevit(request.CircuitType) is not { } name || !Enum.TryParse(name, out ElectricalSystemType type))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'circuitType' is not a circuit type.",
                "Pass one of the types listed in 'validValues'.",
                ErrorDetails.Technical(("validValues", string.Join(", ", CircuitTypes.All))));
        }

        return (Devices(document, request), type);
    }

    private ManageElectricalResult CreateCircuit(WriteContext<ManageElectricalRequest> context, Document document, ManageElectricalRequest request)
    {
        (List<FamilyInstance> devices, ElectricalSystemType type) = ValidateCreateCircuit(document, request);
        ElectricalSystem circuit = context.Transaction("BIMproxy: create circuit", () =>
        {
            try
            {
                return ElectricalSystem.Create(document, devices.Select(d => d.Id).ToList(), type)
                    ?? throw Invalid("Revit created no circuit from these elements.", "The elements need free connectors of the circuit type.");
            }
            catch (Exception ex) when (RevitRefusal.Is(ex))
            {
                throw Refused(ex, "At least one element needs a free connector of the circuit type ('circuitType').");
            }
        });

        context.RecordCreated(circuit);
        return new ManageElectricalResult(request.Operation, RevitElements.ToRef(circuit), NumberOf(circuit), null, devices.Select(RevitElements.ToRef).ToList(), null);
    }

    private static (ElectricalSystem Circuit, List<FamilyInstance> Elements, bool Add) ValidateMembership(Document document, ManageElectricalRequest request)
    {
        ElectricalSystem circuit = RequireCircuit(document, request.CircuitId);
        List<FamilyInstance> devices = Devices(document, request);
        bool add = request.Operation == ElectricalOperations.AddToCircuit;
        HashSet<long> members = MembersOf(circuit);
        foreach (FamilyInstance device in devices)
        {
            if (members.Contains(RevitElements.ToInt64(device.Id)) == add)
            {
                throw Invalid("Element " + Id(device) + (add ? " is already in the circuit." : " is not in the circuit."), "list_mep_systems gives the element count; get_panel_schedule lists the members.");
            }
        }

        if (!add && devices.Count >= members.Count)
        {
            throw Invalid("A circuit keeps at least one element.", "Delete the circuit with delete_elements instead.");
        }

        return (circuit, devices, add);
    }

    private ManageElectricalResult Membership(WriteContext<ManageElectricalRequest> context, Document document, ManageElectricalRequest request)
    {
        (ElectricalSystem circuit, List<FamilyInstance> devices, bool add) = ValidateMembership(document, request);
        context.EnsureEditable(devices.Cast<Element>().Append(circuit).ToArray());
        context.Transaction(add ? "BIMproxy: add to circuit" : "BIMproxy: remove from circuit", () =>
        {
            var set = new ElementSet();
            foreach (FamilyInstance device in devices)
            {
                _ = set.Insert(device);
            }

            context.RecordUndoOperation(new UndoOperation(
                RevitElements.ToInt64(circuit.Id),
                circuit.UniqueId,
                UndoOperationKind.RestoreMepConnectivity,
                ParameterKey: add ? MepEditUndo.KeyCircuitAdd : MepEditUndo.KeyCircuitRemove,
                StringValue: MepVocabulary.JoinIds(devices.Select(d => RevitElements.ToInt64(d.Id)))));
            try
            {
                if (add)
                {
                    if (!circuit.AddToCircuit(set))
                    {
                        throw Invalid("Revit did not add the elements to the circuit.", "The elements need a free connector of the circuit type.");
                    }
                }
                else
                {
                    circuit.RemoveFromCircuit(set);
                }
            }
            catch (Exception ex) when (RevitRefusal.Is(ex))
            {
                throw Refused(ex, "The elements need a free connector of the circuit type.");
            }
        });

        context.RecordModified(circuit);
        foreach (FamilyInstance device in devices)
        {
            context.RecordModified(device);
        }

        return new ManageElectricalResult(request.Operation, RevitElements.ToRef(circuit), NumberOf(circuit), circuit.BaseEquipment is { } panel ? RevitElements.ToRef(panel) : null, devices.Select(RevitElements.ToRef).ToList(), null);
    }

    private static (ElectricalSystem Circuit, FamilyInstance? Panel) ValidatePanelChange(Document document, ManageElectricalRequest request)
    {
        ElectricalSystem circuit = RequireCircuit(document, request.CircuitId);
        if (request.Operation == ElectricalOperations.DisconnectPanel)
        {
            return circuit.BaseEquipment is null
                ? throw Invalid("The circuit has no panel.", "Nothing to disconnect.")
                : (circuit, null);
        }

        FamilyInstance panel = RequirePanel(document, request.PanelId);
        return circuit.BaseEquipment?.Id == panel.Id
            ? throw Invalid("The circuit is already connected to this panel.", "Nothing to change.")
            : (circuit, panel);
    }

    private ManageElectricalResult PanelChange(WriteContext<ManageElectricalRequest> context, Document document, ManageElectricalRequest request)
    {
        (ElectricalSystem circuit, FamilyInstance? panel) = ValidatePanelChange(document, request);
        FamilyInstance? previous = circuit.BaseEquipment;
        context.EnsureEditable(new Element?[] { circuit, previous, panel }.OfType<Element>().ToArray());

        // Reconnecting a former panel gives the circuit a new slot and number: only a first connection is undone exactly.
        if (previous is not null)
        {
            LimitUndo(
                context,
                "The circuit was on panel " + Id(previous) + " at slot " + circuit.StartSlot.ToString(CultureInfo.InvariantCulture)
                    + ": connecting it there again on undo would give it a new slot and circuit number.");
        }
        else
        {
            context.RecordUndoOperation(new UndoOperation(RevitElements.ToInt64(circuit.Id), circuit.UniqueId, UndoOperationKind.RestoreMepConnectivity, ParameterKey: MepEditUndo.KeyCircuitDisconnect));
        }

        context.Transaction(panel is null ? "BIMproxy: disconnect circuit" : "BIMproxy: connect circuit to panel", () =>
        {
            try
            {
                if (panel is null)
                {
                    circuit.DisconnectPanel();
                }
                else
                {
                    circuit.SelectPanel(panel);
                }

                document.Regenerate();
            }
            catch (Exception ex) when (RevitRefusal.Is(ex))
            {
                throw Refused(ex, "The panel needs a free slot and a distribution system that fits the circuit.");
            }
        });

        context.RecordModified(circuit);
        return new ManageElectricalResult(request.Operation, RevitElements.ToRef(circuit), NumberOf(circuit), panel is null ? null : RevitElements.ToRef(panel), [], panel is null ? null : circuit.StartSlot);
    }

    // ---- wires ----

    private static WirePlan ValidateWire(Document document, ManageElectricalRequest request)
    {
        if ((request.ViewId is { } viewId && viewId > 0 ? document.GetElement(new ElementId(viewId)) : null) is not ViewPlan { ViewType: ViewType.FloorPlan or ViewType.CeilingPlan, IsTemplate: false } view)
        {
            throw Invalid("'viewId' is not a floor or ceiling plan.", "Wires are drawn in a floor or ceiling plan: use list_views.");
        }

        WireType? type;
        using (var collector = new FilteredElementCollector(document))
        {
            List<WireType> types = collector.OfClass(typeof(WireType)).Cast<WireType>().OrderBy(t => RevitElements.ToInt64(t.Id)).ToList();
            type = request.TypeId is { } typeId ? types.FirstOrDefault(t => RevitElements.ToInt64(t.Id) == typeId) : types.FirstOrDefault();
        }

        if (type is null)
        {
            throw Invalid(request.TypeId is null ? "The model has no wire type." : "'typeId' is not a wire type.", "list_mep_systems lists them in 'curveTypes' (kind wire).");
        }

        Transform toInternal = AnalysisSupport.ProjectToInternal(document);
        double z = view.GenLevel?.ProjectElevation ?? 0;
        var points = new List<XYZ>();
        foreach (IReadOnlyList<double> p in request.Points ?? [])
        {
            if (p.Count is not (2 or 3))
            {
                throw Invalid("Each point of 'points' is [x, y] in metres.", "Give the vertices in project coordinates.");
            }

            XYZ point = AnalysisSupport.ToInternal(toInternal, (p[0], p[1], 0));
            points.Add(new XYZ(point.X, point.Y, z));
        }

        Connector? start = request.StartId is { } startId ? ElectricalConnector(document, startId, "startId", points.FirstOrDefault()) : null;
        Connector? end = request.EndId is { } endId ? ElectricalConnector(document, endId, "endId", points.LastOrDefault()) : null;
        if (points.Count + (start is null ? 0 : 1) + (end is null ? 0 : 1) < 2)
        {
            throw Invalid("A wire needs two ends.", "Pass 'startId' and 'endId', or at least two 'points'.");
        }

        if (!Wire.AreVertexPointsValid(points, start, end))
        {
            throw Invalid("Revit does not accept these wire points: two of them are at the same place in plan.", "Give distinct points [x, y].");
        }

        string wiring = request.Wiring ?? "arc";
        if (wiring is not ("arc" or "chamfer"))
        {
            throw Invalid("'wiring' must be 'arc' or 'chamfer'.", "Omit it for 'arc'.");
        }

        return new WirePlan(view, type, points, start, end, wiring == "arc" ? WiringType.Arc : WiringType.Chamfer);
    }

    private static Connector ElectricalConnector(Document document, long id, string name, XYZ? near)
    {
        Element element = (id > 0 ? document.GetElement(new ElementId(id)) : null) is { } found && found is not ElementType
            ? found
            : throw Invalid("'" + name + "' is not an element of this document.", "Pass a device, fixture or panel.");
        List<Connector> connectors = MepSupport.ConnectorsOf(element).Where(c => c.Domain == Domain.DomainElectrical).ToList();
        if (connectors.Count == 0)
        {
            throw Invalid("'" + name + "' has no electrical connector.", "Use get_connectors to see the connectors of the element.");
        }

        return near is null ? connectors[0] : connectors.OrderBy(c => c.Origin.DistanceTo(near)).First();
    }

    private static ManageElectricalResult CreateWire(WriteContext<ManageElectricalRequest> context, Document document, ManageElectricalRequest request)
    {
        WirePlan plan = ValidateWire(document, request);
        Wire wire = context.Transaction("BIMproxy: create wire", () =>
        {
            try
            {
                return Wire.Create(document, plan.Type.Id, plan.View.Id, plan.Wiring, plan.Points, plan.Start, plan.End);
            }
            catch (Exception ex) when (RevitRefusal.Is(ex))
            {
                throw Refused(ex, "Wires join electrical connectors in a floor or ceiling plan.");
            }
        });

        context.RecordCreated(wire);
        var ends = new[] { plan.Start?.Owner, plan.End?.Owner }.OfType<Element>().Select(RevitElements.ToRef).ToList();
        return new ManageElectricalResult(request.Operation, RevitElements.ToRef(wire), null, null, ends, null);
    }

    // ---- panel schedules ----

    private static PanelScheduleView? ScheduleOf(Document document, FamilyInstance panel)
    {
        using var collector = new FilteredElementCollector(document);
        return collector.OfClass(typeof(PanelScheduleView)).Cast<PanelScheduleView>()
            .Where(v => !v.IsPanelScheduleTemplate() && v.GetPanel() == panel.Id)
            .OrderBy(v => RevitElements.ToInt64(v.Id))
            .FirstOrDefault();
    }

    private static FamilyInstance ValidateCreateSchedule(Document document, ManageElectricalRequest request)
    {
        FamilyInstance panel = RequirePanel(document, request.PanelId);
        return ScheduleOf(document, panel) is { } existing
            ? throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "This panel already has a panel schedule.",
                "Read it with get_panel_schedule.",
                ErrorDetails.Technical(("scheduleId", Id(existing))))
            : panel;
    }

    private static ManageElectricalResult CreateSchedule(WriteContext<ManageElectricalRequest> context, Document document, ManageElectricalRequest request)
    {
        FamilyInstance panel = ValidateCreateSchedule(document, request);
        PanelScheduleView view = context.Transaction("BIMproxy: create panel schedule", () =>
        {
            try
            {
                return PanelScheduleView.CreateInstanceView(document, panel.Id);
            }
            catch (Exception ex) when (RevitRefusal.Is(ex))
            {
                throw Refused(ex, "The model needs a panel schedule template for this kind of panel.");
            }
        });

        context.RecordCreated(view);
        return new ManageElectricalResult(request.Operation, RevitElements.ToRef(view), null, RevitElements.ToRef(panel), [], null);
    }

    private static SlotPlan ValidateSlot(Document document, ManageElectricalRequest request)
    {
        FamilyInstance panel = RequirePanel(document, request.PanelId);
        PanelScheduleView view = ScheduleOf(document, panel)
            ?? throw Invalid("This panel has no panel schedule.", "Create it with 'create_panel_schedule' first.");
        (int Row, int Column) cell = request.Slot is { } slot && MepEditUndo.CellOf(view, slot) is { } found
            ? found
            : throw Invalid("'slot' is not a slot of the panel schedule.", "get_panel_schedule gives the slots of the circuits ('startSlot').");
        ElementId circuit = view.GetCircuitIdByCell(cell.Row, cell.Column);
        bool hasCircuit = circuit != ElementId.InvalidElementId;
        bool spare = view.IsSpare(cell.Row, cell.Column);
        bool space = view.IsSpace(cell.Row, cell.Column);
        (int Row, int Column)? target = null;
        switch (request.Operation)
        {
            case ElectricalOperations.MoveSlot:
                if (!hasCircuit && !spare && !space)
                {
                    throw Invalid("The slot is empty.", "Pass the slot of a circuit, spare or space.");
                }

                target = request.ToSlot is { } to && MepEditUndo.CellOf(view, to) is { } toCell
                    ? toCell
                    : throw Invalid("'toSlot' is not a slot of the panel schedule.", "Pass the slot to move to.");
                if (!view.CanMoveSlotTo(cell.Row, cell.Column, target.Value.Row, target.Value.Column))
                {
                    throw Invalid("Revit cannot move this slot there.", "The target slots must be free for every pole of the circuit.");
                }

                break;
            case ElectricalOperations.AddSpare:
            case ElectricalOperations.AddSpace:
                if (hasCircuit || spare || space)
                {
                    throw Invalid("The slot is not empty.", "Pass an empty slot.");
                }

                break;
            case ElectricalOperations.RemoveSlot:
                if (!spare && !space)
                {
                    throw Invalid("The slot holds no spare or space.", "Circuits leave a panel with 'disconnect_panel'.");
                }

                break;
            case ElectricalOperations.LockSlot:
                if (request.Locked is null)
                {
                    throw Invalid("'lock_slot' needs 'locked'.", "Pass true to lock the slot, false to unlock it.");
                }

                break;
        }

        return new SlotPlan(panel, view, request.Slot!.Value, cell, target, spare, hasCircuit ? circuit : null);
    }

    private ManageElectricalResult Slot(WriteContext<ManageElectricalRequest> context, Document document, ManageElectricalRequest request)
    {
        SlotPlan plan = ValidateSlot(document, request);
        PanelScheduleView view = plan.View;
        (int row, int column) = plan.Cell;
        context.Transaction("BIMproxy: change panel schedule slot", () =>
        {
            try
            {
                switch (request.Operation)
                {
                    case ElectricalOperations.MoveSlot:
                        context.RecordUndoOperation(SlotUndo(view, MepEditUndo.KeyPanelMove, stringValue: request.ToSlot!.Value.ToString(CultureInfo.InvariantCulture) + ";" + plan.Slot.ToString(CultureInfo.InvariantCulture)));
                        view.MoveSlotTo(row, column, plan.Target!.Value.Row, plan.Target.Value.Column);
                        break;
                    case ElectricalOperations.AddSpare:
                        context.RecordUndoOperation(SlotUndo(view, MepEditUndo.KeyPanelRemoveSpare, slot: plan.Slot));
                        view.AddSpare(row, column);
                        break;
                    case ElectricalOperations.AddSpace:
                        context.RecordUndoOperation(SlotUndo(view, MepEditUndo.KeyPanelRemoveSpace, slot: plan.Slot));
                        view.AddSpace(row, column);
                        break;
                    case ElectricalOperations.RemoveSlot when plan.Spare:
                        LimitUndo(context, "The spare holds load and rating values: undo would add a spare without them.");
                        view.RemoveSpare(row, column);
                        break;
                    case ElectricalOperations.RemoveSlot:
                        context.RecordUndoOperation(SlotUndo(view, MepEditUndo.KeyPanelAddSpace, slot: plan.Slot));
                        view.RemoveSpace(row, column);
                        break;
                    default:
                        context.RecordUndoOperation(SlotUndo(view, MepEditUndo.KeyPanelLock, slot: plan.Slot, locked: view.IsSlotLocked(row, column)));
                        view.SetLockSlot(row, column, request.Locked!.Value);
                        break;
                }
            }
            catch (Exception ex) when (RevitRefusal.Is(ex) || ex is Autodesk.Revit.Exceptions.ArgumentsInconsistentException)
            {
                throw Refused(ex, "Read the slots again with get_panel_schedule.");
            }
        });

        context.RecordModified(view);
        Element? circuit = plan.Circuit is null ? null : document.GetElement(plan.Circuit);
        return new ManageElectricalResult(
            request.Operation,
            RevitElements.ToRef(view),
            circuit is ElectricalSystem system ? NumberOf(system) : null,
            RevitElements.ToRef(plan.Panel),
            circuit is null ? [] : [RevitElements.ToRef(circuit)],
            request.Operation == ElectricalOperations.MoveSlot ? request.ToSlot : plan.Slot);
    }

    private static UndoOperation SlotUndo(PanelScheduleView view, string key, int? slot = null, string? stringValue = null, bool? locked = null) => new(
        RevitElements.ToInt64(view.Id),
        view.UniqueId,
        UndoOperationKind.RestoreMepConnectivity,
        ParameterKey: key,
        StringValue: stringValue,
        IntValue: slot,
        DoubleValue: locked is null ? null : locked.Value ? 1 : 0);

    private sealed record WirePlan(ViewPlan View, WireType Type, List<XYZ> Points, Connector? Start, Connector? End, WiringType Wiring);

    private sealed record SlotPlan(FamilyInstance Panel, PanelScheduleView View, int Slot, (int Row, int Column) Cell, (int Row, int Column)? Target, bool Spare, ElementId? Circuit);
}
