// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using System.ComponentModel;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Requests;
using BIMproxy.Contracts.Responses;

namespace BIMproxy.Contracts.Tools.Mep;

/// <summary>Operations of <c>modify_mep</c>.</summary>
public static class ModifyMepOperations
{
    /// <summary>Breaks a duct or pipe in two at a point.</summary>
    public const string Break = "break";

    /// <summary>Adds insulation (or duct lining) to ducts, pipes, fittings or accessories.</summary>
    public const string AddInsulation = "add_insulation";

    /// <summary>Changes the type or thickness of insulation (or duct lining).</summary>
    public const string SetInsulation = "set_insulation";

    /// <summary>Removes insulation (or duct lining).</summary>
    public const string RemoveInsulation = "remove_insulation";

    /// <summary>Adds a rule to the routing preferences of a duct or pipe type.</summary>
    public const string AddRoutingRule = "add_routing_rule";

    /// <summary>Removes a rule from the routing preferences of a duct or pipe type.</summary>
    public const string RemoveRoutingRule = "remove_routing_rule";

    /// <summary>Creates an HVAC zone, optionally with spaces.</summary>
    public const string CreateZone = "create_zone";

    /// <summary>Adds spaces to an HVAC zone.</summary>
    public const string AddSpaces = "add_spaces";

    /// <summary>Removes spaces from an HVAC zone.</summary>
    public const string RemoveSpaces = "remove_spaces";

    /// <summary>Converts ducts, pipes and fittings into fabrication parts of a service.</summary>
    public const string ConvertToFabrication = "convert_to_fabrication";

    /// <summary>Places a fabrication part from a button of a service.</summary>
    public const string PlaceFabrication = "place_fabrication";

    /// <summary>Gets every operation.</summary>
    public static IReadOnlyList<string> All { get; } =
    [
        Break, AddInsulation, SetInsulation, RemoveInsulation, AddRoutingRule, RemoveRoutingRule, CreateZone, AddSpaces, RemoveSpaces,
        ConvertToFabrication, PlaceFabrication,
    ];
}

/// <summary>Rule groups of the routing preferences.</summary>
public static class RoutingGroups
{
    /// <summary>Pipe segments.</summary>
    public const string Segments = "segments";

    /// <summary>Elbows.</summary>
    public const string Elbows = "elbows";

    /// <summary>Tees and taps.</summary>
    public const string Junctions = "junctions";

    /// <summary>Crosses.</summary>
    public const string Crosses = "crosses";

    /// <summary>Transitions.</summary>
    public const string Transitions = "transitions";

    /// <summary>Unions.</summary>
    public const string Unions = "unions";

    /// <summary>Mechanical joints.</summary>
    public const string MechanicalJoints = "mechanical_joints";

    /// <summary>Caps.</summary>
    public const string Caps = "caps";

    /// <summary>Rectangular to round transitions.</summary>
    public const string RectangularToRound = "transitions_rectangular_to_round";

    /// <summary>Rectangular to oval transitions.</summary>
    public const string RectangularToOval = "transitions_rectangular_to_oval";

    /// <summary>Oval to round transitions.</summary>
    public const string OvalToRound = "transitions_oval_to_round";

    /// <summary>Gets every group.</summary>
    public static IReadOnlyList<string> All { get; } =
        [Segments, Elbows, Junctions, Crosses, Transitions, Unions, MechanicalJoints, Caps, RectangularToRound, RectangularToOval, OvalToRound];
}

/// <summary>Arguments of <c>modify_mep</c>.</summary>
public sealed record ModifyMepRequest : WriteRequest
{
    /// <summary>Gets the operation.</summary>
    [Description("'break', 'add_insulation', 'set_insulation', 'remove_insulation', 'add_routing_rule', 'remove_routing_rule', 'create_zone', 'add_spaces', 'remove_spaces', 'convert_to_fabrication' or 'place_fabrication'.")]
    [AllowedStringValues(
        ModifyMepOperations.Break, ModifyMepOperations.AddInsulation, ModifyMepOperations.SetInsulation, ModifyMepOperations.RemoveInsulation,
        ModifyMepOperations.AddRoutingRule, ModifyMepOperations.RemoveRoutingRule, ModifyMepOperations.CreateZone, ModifyMepOperations.AddSpaces,
        ModifyMepOperations.RemoveSpaces, ModifyMepOperations.ConvertToFabrication, ModifyMepOperations.PlaceFabrication)]
    public required string Operation { get; init; }

    /// <summary>Gets the elements.</summary>
    [Description("1 to 200 64-bit ElementIds. break: one duct or pipe. *_insulation: ducts, pipes, fittings, accessories (set and remove also take the insulation or lining itself). Zones: MEP spaces. convert_to_fabrication: ducts, pipes, fittings.")]
    [ItemCount(1, 200)]
    public IReadOnlyList<long>? ElementIds { get; init; }

    /// <summary>Gets the point.</summary>
    [Description("break: [x, y, z] in metres, project coordinates, projected onto the curve. place_fabrication: where the part goes.")]
    public IReadOnlyList<double>? Point { get; init; }

    /// <summary>Gets whether a union joins the two parts.</summary>
    [Description("break: true joins the two parts with a union (routing preferences of the type).")]
    public bool? Union { get; init; }

    /// <summary>Gets whether duct lining is targeted.</summary>
    [Description("*_insulation: true for duct lining instead of insulation.")]
    public bool? Lining { get; init; }

    /// <summary>Gets the type.</summary>
    [Description("add_/set_insulation: insulation or lining type (list_mep_systems 'curveTypes'; omit for the default). *_routing_rule: the duct or pipe type. create_zone: zone type (Revit 2026 and later; omit for the first).")]
    public long? TypeId { get; init; }

    /// <summary>Gets the thickness.</summary>
    [Description("add_/set_insulation: thickness in metres. Example: 0.025.")]
    public double? Thickness { get; init; }

    /// <summary>Gets the routing group.</summary>
    [Description("*_routing_rule: 'segments', 'elbows', 'junctions', 'crosses', 'transitions', 'unions', 'mechanical_joints', 'caps' or a 'transitions_*_to_*' group.")]
    [AllowedStringValues(
        RoutingGroups.Segments, RoutingGroups.Elbows, RoutingGroups.Junctions, RoutingGroups.Crosses, RoutingGroups.Transitions, RoutingGroups.Unions,
        RoutingGroups.MechanicalJoints, RoutingGroups.Caps, RoutingGroups.RectangularToRound, RoutingGroups.RectangularToOval, RoutingGroups.OvalToRound)]
    public string? Group { get; init; }

    /// <summary>Gets the part.</summary>
    [Description("add_routing_rule: 64-bit ElementId of a fitting type, or of a pipe segment for 'segments'.")]
    public long? PartId { get; init; }

    /// <summary>Gets the rule index.</summary>
    [Description("remove_routing_rule: index of the rule in its group (list_mep_systems 'routingTypeId'). add_routing_rule: position, default last.")]
    public int? Index { get; init; }

    /// <summary>Gets the smallest size of the rule.</summary>
    [Description("add_routing_rule: smallest size in metres the rule applies to. Omit with 'maxSize' for all sizes.")]
    [DescribeOnly]
    public double? MinSize { get; init; }

    /// <summary>Gets the largest size of the rule.</summary>
    [Description("add_routing_rule: largest size in metres the rule applies to.")]
    [DescribeOnly]
    public double? MaxSize { get; init; }

    /// <summary>Gets the zone.</summary>
    [Description("add_spaces, remove_spaces: 64-bit ElementId of the zone.")]
    public long? ZoneId { get; init; }

    /// <summary>Gets the level.</summary>
    [Description("create_zone: level (default: that of the spaces). place_fabrication: level of the part.")]
    public long? LevelId { get; init; }

    /// <summary>Gets the zone name.</summary>
    [Description("create_zone: optional name. Aliases are restored to real values in Revit.")]
    [ModelTextInput]
    public string? Name { get; init; }

    /// <summary>Gets the fabrication service.</summary>
    [Description("convert_to_fabrication, place_fabrication: service id (list_mep_systems 'fabricationServices').")]
    public int? ServiceId { get; init; }

    /// <summary>Gets the fabrication button.</summary>
    [Description("place_fabrication: [palette, button] of the service.")]
    [ItemCount(2, 2)]
    public IReadOnlyList<int>? Button { get; init; }

    /// <summary>Gets the button condition.</summary>
    [Description("place_fabrication: condition index of the button, default 0.")]
    [DescribeOnly]
    public int? Condition { get; init; }
}

/// <summary>Result of <c>modify_mep</c>.</summary>
/// <param name="Operation">Operation done</param>
/// <param name="Created">Elements created (new curve, fitting, insulation, zone, parts)</param>
/// <param name="Modified">Elements changed</param>
/// <param name="Deleted">Ids of the elements deleted</param>
/// <param name="RuleCount">*_routing_rule: number of rules of the group after the change, else null</param>
[Description("Result of modify_mep.")]
public sealed record ModifyMepResult(
    string Operation,
    IReadOnlyList<ElementRef> Created,
    IReadOnlyList<ElementRef> Modified,
    IReadOnlyList<long> Deleted,
    int? RuleCount);

/// <summary>Operations of <c>manage_electrical</c>.</summary>
public static class ElectricalOperations
{
    /// <summary>Creates a circuit from devices, fixtures or equipment.</summary>
    public const string CreateCircuit = "create_circuit";

    /// <summary>Adds elements to a circuit.</summary>
    public const string AddToCircuit = "add_to_circuit";

    /// <summary>Removes elements from a circuit.</summary>
    public const string RemoveFromCircuit = "remove_from_circuit";

    /// <summary>Connects a circuit to a panel.</summary>
    public const string SelectPanel = "select_panel";

    /// <summary>Disconnects a circuit from its panel.</summary>
    public const string DisconnectPanel = "disconnect_panel";

    /// <summary>Draws a wire in a plan view.</summary>
    public const string CreateWire = "create_wire";

    /// <summary>Creates the panel schedule of a panel.</summary>
    public const string CreatePanelSchedule = "create_panel_schedule";

    /// <summary>Moves the circuit of a slot to another slot.</summary>
    public const string MoveSlot = "move_slot";

    /// <summary>Adds a spare at a slot.</summary>
    public const string AddSpare = "add_spare";

    /// <summary>Adds a space at a slot.</summary>
    public const string AddSpace = "add_space";

    /// <summary>Removes the spare or space of a slot.</summary>
    public const string RemoveSlot = "remove_slot";

    /// <summary>Locks or unlocks a slot.</summary>
    public const string LockSlot = "lock_slot";

    /// <summary>Gets every operation.</summary>
    public static IReadOnlyList<string> All { get; } =
    [
        CreateCircuit, AddToCircuit, RemoveFromCircuit, SelectPanel, DisconnectPanel, CreateWire, CreatePanelSchedule, MoveSlot, AddSpare, AddSpace,
        RemoveSlot, LockSlot,
    ];
}

/// <summary>Circuit types of <c>manage_electrical</c>.</summary>
public static class CircuitTypes
{
    /// <summary>Power.</summary>
    public const string Power = "power";

    /// <summary>Data.</summary>
    public const string Data = "data";

    /// <summary>Telephone.</summary>
    public const string Telephone = "telephone";

    /// <summary>Security.</summary>
    public const string Security = "security";

    /// <summary>Fire alarm.</summary>
    public const string FireAlarm = "fire_alarm";

    /// <summary>Nurse call.</summary>
    public const string NurseCall = "nurse_call";

    /// <summary>Controls.</summary>
    public const string Controls = "controls";

    /// <summary>Communication.</summary>
    public const string Communication = "communication";

    /// <summary>Gets every circuit type.</summary>
    public static IReadOnlyList<string> All { get; } = [Power, Data, Telephone, Security, FireAlarm, NurseCall, Controls, Communication];
}

/// <summary>Arguments of <c>manage_electrical</c>.</summary>
public sealed record ManageElectricalRequest : WriteRequest
{
    /// <summary>Gets the operation.</summary>
    [Description("'create_circuit', 'add_to_circuit', 'remove_from_circuit', 'select_panel', 'disconnect_panel', 'create_wire', 'create_panel_schedule', 'move_slot', 'add_spare', 'add_space', 'remove_slot' or 'lock_slot'.")]
    [AllowedStringValues(
        ElectricalOperations.CreateCircuit, ElectricalOperations.AddToCircuit, ElectricalOperations.RemoveFromCircuit, ElectricalOperations.SelectPanel,
        ElectricalOperations.DisconnectPanel, ElectricalOperations.CreateWire, ElectricalOperations.CreatePanelSchedule, ElectricalOperations.MoveSlot,
        ElectricalOperations.AddSpare, ElectricalOperations.AddSpace, ElectricalOperations.RemoveSlot, ElectricalOperations.LockSlot)]
    public required string Operation { get; init; }

    /// <summary>Gets the elements.</summary>
    [Description("create_circuit, add_to_circuit, remove_from_circuit: 1 to 200 64-bit ElementIds of devices, fixtures or equipment.")]
    [ItemCount(1, 200)]
    public IReadOnlyList<long>? ElementIds { get; init; }

    /// <summary>Gets the circuit.</summary>
    [Description("add_to_circuit, remove_from_circuit, select_panel, disconnect_panel: 64-bit ElementId of the circuit (list_mep_systems 'electrical').")]
    public long? CircuitId { get; init; }

    /// <summary>Gets the panel.</summary>
    [Description("select_panel, create_panel_schedule and the slot operations: 64-bit ElementId of the panel (electrical equipment).")]
    public long? PanelId { get; init; }

    /// <summary>Gets the circuit type.</summary>
    [Description("create_circuit: 'power' (default), 'data', 'telephone', 'security', 'fire_alarm', 'nurse_call', 'controls' or 'communication'.")]
    [AllowedStringValues(
        CircuitTypes.Power, CircuitTypes.Data, CircuitTypes.Telephone, CircuitTypes.Security, CircuitTypes.FireAlarm, CircuitTypes.NurseCall,
        CircuitTypes.Controls, CircuitTypes.Communication)]
    public string? CircuitType { get; init; }

    /// <summary>Gets the view.</summary>
    [Description("create_wire: 64-bit ElementId of a floor or ceiling plan.")]
    public long? ViewId { get; init; }

    /// <summary>Gets the wire type.</summary>
    [Description("create_wire: wire type (list_mep_systems 'curveTypes' kind 'wire'). Omit for the first.")]
    public long? TypeId { get; init; }

    /// <summary>Gets the points.</summary>
    [Description("create_wire: 0 to 50 vertices [x, y] in metres, project coordinates, between the ends. With no 'startId' or 'endId' the first and last points are the ends.")]
    [ItemCount(0, 50)]
    public IReadOnlyList<IReadOnlyList<double>>? Points { get; init; }

    /// <summary>Gets the start element.</summary>
    [Description("create_wire: element whose free electrical connector starts the wire.")]
    public long? StartId { get; init; }

    /// <summary>Gets the end element.</summary>
    [Description("create_wire: element whose free electrical connector ends the wire.")]
    public long? EndId { get; init; }

    /// <summary>Gets the wiring shape.</summary>
    [Description("create_wire: 'arc' (default) or 'chamfer'.")]
    [AllowedStringValues("arc", "chamfer")]
    [DescribeOnly]
    public string? Wiring { get; init; }

    /// <summary>Gets the slot.</summary>
    [Description("Slot operations: slot number in the panel schedule (get_panel_schedule 'circuits' startSlot).")]
    public int? Slot { get; init; }

    /// <summary>Gets the target slot.</summary>
    [Description("move_slot: slot to move the circuit to.")]
    public int? ToSlot { get; init; }

    /// <summary>Gets the lock state.</summary>
    [Description("lock_slot: true to lock, false to unlock.")]
    public bool? Locked { get; init; }
}

/// <summary>Result of <c>manage_electrical</c>.</summary>
/// <param name="Operation">Operation done</param>
/// <param name="Element">The circuit, wire or panel schedule created or changed, or null</param>
/// <param name="CircuitNumber">Circuits: circuit number (untrusted), or null</param>
/// <param name="Panel">The panel of the circuit or schedule, or null</param>
/// <param name="Elements">Elements added, removed or connected</param>
/// <param name="Slot">Slot operations: the slot after the change, or null</param>
[Description("Result of manage_electrical.")]
public sealed record ManageElectricalResult(
    string Operation,
    ElementRef? Element,
    ModelText? CircuitNumber,
    ElementRef? Panel,
    IReadOnlyList<ElementRef> Elements,
    int? Slot);

/// <summary>Descriptors of the MEP editing tools.</summary>
public static class MepEditingTools
{
    /// <summary>MCP name of <c>modify_mep</c>.</summary>
    public const string ModifyMepName = "modify_mep";

    /// <summary>MCP name of <c>manage_electrical</c>.</summary>
    public const string ManageElectricalName = "manage_electrical";

    /// <summary>Maximum number of elements of one call.</summary>
    public const int MaxElements = 200;

    private const string WriteTail = DescriptionText.WriteTail + " " + DescriptionText.NamesAreData;

    /// <summary>Gets the descriptor of <c>modify_mep</c>.</summary>
    public static ToolDescriptor ModifyMep { get; } = new(
        name: ModifyMepName,
        version: 1,
        toolset: Toolsets.Mep,
        risk: RiskLevel.Write,
        title: "Modify MEP elements",
        description:
            "MEP edits by 'operation': 'break' a duct or pipe at a 'point' (optional 'union'); 'add_insulation', 'set_insulation' (type, " +
            "'thickness' in metres) and 'remove_insulation' on ducts, pipes, fittings and accessories ('lining': true for duct lining); " +
            "'add_routing_rule' and 'remove_routing_rule' in a 'group' of the routing preferences of a duct or pipe type (read them with " +
            "list_mep_systems 'routingTypeId'); 'create_zone' (HVAC zone, optional spaces), 'add_spaces', 'remove_spaces'; " +
            "'convert_to_fabrication' (design elements become parts of a service; the design elements are deleted) and 'place_fabrication' " +
            "(a part from a service button). A conversion cannot be undone by undo_action. " + WriteTail,
        requestType: typeof(ModifyMepRequest),
        resultType: typeof(WriteResult<ModifyMepResult>),
        modelFields: WriteModelFields.Base,
        typicalResponseSize: "about 100 bytes per element",
        annotations: new ToolAnnotations(ReadOnly: false, Destructive: true, Idempotent: false, OpenWorld: false));

    /// <summary>Gets the descriptor of <c>manage_electrical</c>.</summary>
    public static ToolDescriptor ManageElectrical { get; } = new(
        name: ManageElectricalName,
        version: 1,
        toolset: Toolsets.Mep,
        risk: RiskLevel.Write,
        title: "Manage electrical circuits",
        description:
            "Electrical edits by 'operation': 'create_circuit' from devices, fixtures or equipment ('circuitType'), 'add_to_circuit', " +
            "'remove_from_circuit', 'select_panel' and 'disconnect_panel' of a 'circuitId'; 'create_wire' in a plan view between connectors " +
            "('startId', 'endId') or points; 'create_panel_schedule' for a panel; and in the panel schedule of a 'panelId': 'move_slot' " +
            "('slot' to 'toSlot'), 'add_spare', 'add_space', 'remove_slot' (spare or space) and 'lock_slot'. Read circuits with " +
            "list_mep_systems and slots with get_panel_schedule. Changing the panel of a circuit renumbers it: undo is then left to Revit. " +
            WriteTail,
        requestType: typeof(ManageElectricalRequest),
        resultType: typeof(WriteResult<ManageElectricalResult>),
        modelFields: WriteModelFields.With(new ModelField("data.data.circuitNumber", DataClass.Technical)),
        typicalResponseSize: "about 200 bytes");
}
