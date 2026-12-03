// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using System.ComponentModel;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Requests;
using BIMproxy.Contracts.Responses;

namespace BIMproxy.Contracts.Tools.Mep;

/// <summary>Kinds of <c>create_mep_curve</c>.</summary>
public static class MepCurveKinds
{
    /// <summary>Rigid duct.</summary>
    public const string Duct = "duct";

    /// <summary>Rigid pipe.</summary>
    public const string Pipe = "pipe";

    /// <summary>Cable tray.</summary>
    public const string CableTray = "cable_tray";

    /// <summary>Conduit.</summary>
    public const string Conduit = "conduit";

    /// <summary>Flexible duct.</summary>
    public const string FlexDuct = "flex_duct";

    /// <summary>Flexible pipe.</summary>
    public const string FlexPipe = "flex_pipe";
}

/// <summary>Fitting kinds of <c>connect_mep</c>.</summary>
public static class MepFittingKinds
{
    /// <summary>Elbow between two curves.</summary>
    public const string Elbow = "elbow";

    /// <summary>Tee between two curves in line and a branch.</summary>
    public const string Tee = "tee";

    /// <summary>Transition between two curves of different size.</summary>
    public const string Transition = "transition";

    /// <summary>Union between two aligned curves.</summary>
    public const string Union = "union";
}

/// <summary>Operations of <c>set_system_classification</c>.</summary>
public static class MepSystemOperations
{
    /// <summary>Changes the system type of ducts or pipes.</summary>
    public const string SetType = "set_type";

    /// <summary>Creates a duct or piping system from the free connectors of elements.</summary>
    public const string CreateSystem = "create_system";

    /// <summary>Renames a system.</summary>
    public const string Rename = "rename";

    /// <summary>Adds elements to a system.</summary>
    public const string Add = "add_to_system";

    /// <summary>Removes elements from a system.</summary>
    public const string Remove = "remove_from_system";
}

/// <summary>Arguments of <c>create_mep_curve</c>.</summary>
public sealed record CreateMepCurveRequest : WriteRequest
{
    /// <summary>Gets the kind.</summary>
    [Description("'duct', 'pipe', 'cable_tray', 'conduit', 'flex_duct' or 'flex_pipe'.")]
    [AllowedStringValues(MepCurveKinds.Duct, MepCurveKinds.Pipe, MepCurveKinds.CableTray, MepCurveKinds.Conduit, MepCurveKinds.FlexDuct, MepCurveKinds.FlexPipe)]
    public required string Kind { get; init; }

    /// <summary>Gets the points.</summary>
    [Description("2 to 100 points [x, y, z] in metres, project coordinates (z is the absolute elevation). One straight segment per pair; a flexible curve is one element through all points.")]
    public required IReadOnlyList<IReadOnlyList<double>> Points { get; init; }

    /// <summary>Gets the level.</summary>
    [Description("64-bit ElementId of the reference level (from list_levels).")]
    public required long LevelId { get; init; }

    /// <summary>Gets the curve type.</summary>
    [Description("64-bit ElementId of the duct, pipe, cable tray, conduit or flex type (list_mep_systems returns 'curveTypes'). Omit for the first type whose shape fits the size.")]
    public long? TypeId { get; init; }

    /// <summary>Gets the system type.</summary>
    [Description("duct, pipe, flex_duct, flex_pipe: 64-bit ElementId of the system type (list_mep_systems returns 'systemTypes'). Omit for the first one of the right domain (a warning names it).")]
    public long? SystemTypeId { get; init; }

    /// <summary>Gets the diameter.</summary>
    [Description("Diameter in metres (round duct or pipe, conduit, flex). Example: 0.2 for 200 mm.")]
    public double? Diameter { get; init; }

    /// <summary>Gets the width.</summary>
    [Description("Width in metres (rectangular duct, cable tray). Example: 0.4 for 400 mm.")]
    public double? Width { get; init; }

    /// <summary>Gets the height.</summary>
    [Description("Height in metres (rectangular duct, cable tray). Example: 0.2 for 200 mm.")]
    public double? Height { get; init; }

    /// <summary>Gets whether fittings are placed.</summary>
    [Description("true: connect consecutive segments with elbows (unions when aligned) as the routing preferences of the type allow; a refusal is a warning, not a failure. Ignored for flexible curves.")]
    public bool? Fittings { get; init; }
}

/// <summary>Result of <c>create_mep_curve</c>.</summary>
/// <param name="Kind">Kind created.</param>
/// <param name="Curves">The curves created, in order.</param>
/// <param name="Fittings">The fittings created between them.</param>
/// <param name="TotalLengthM">Total length of the curves in metres.</param>
/// <param name="Type">The curve type used.</param>
/// <param name="TypeName">Type name (untrusted).</param>
/// <param name="SystemType">The system type used, or null.</param>
[Description("MEP curves created by create_mep_curve.")]
public sealed record CreateMepCurveResult(
    string Kind,
    IReadOnlyList<ElementRef> Curves,
    IReadOnlyList<ElementRef> Fittings,
    double TotalLengthM,
    ElementRef Type,
    ModelText TypeName,
    ElementRef? SystemType);

/// <summary>Arguments of <c>connect_mep</c>.</summary>
public sealed record ConnectMepRequest : WriteRequest
{
    /// <summary>Gets the first element.</summary>
    [Description("64-bit ElementId of the first MEP element (curve, fitting, equipment, terminal).")]
    public required long FirstId { get; init; }

    /// <summary>Gets the second element.</summary>
    [Description("64-bit ElementId of the second MEP element.")]
    public required long SecondId { get; init; }

    /// <summary>Gets the branch element.</summary>
    [Description("tee only: 64-bit ElementId of the branch curve.")]
    public long? BranchId { get; init; }

    /// <summary>Gets the fitting kind.</summary>
    [Description("Omit to connect the nearest free connectors directly. Otherwise insert a fitting: 'elbow', 'tee' (with 'branchId'), 'transition' or 'union'. Revit refuses when the routing preferences or the geometry do not allow it.")]
    [AllowedStringValues(MepFittingKinds.Elbow, MepFittingKinds.Tee, MepFittingKinds.Transition, MepFittingKinds.Union)]
    public string? Fitting { get; init; }
}

/// <summary>One connector pair joined by <c>connect_mep</c>.</summary>
/// <param name="First">First element.</param>
/// <param name="FirstConnectorId">Connector id on the first element.</param>
/// <param name="Second">Second element.</param>
/// <param name="SecondConnectorId">Connector id on the second element.</param>
[Description("A connection made by connect_mep.")]
public sealed record MepConnection(ElementRef First, int FirstConnectorId, ElementRef Second, int SecondConnectorId);

/// <summary>Result of <c>connect_mep</c>.</summary>
/// <param name="Mode">'direct' or the fitting kind.</param>
/// <param name="Connections">Connector pairs joined directly (empty with a fitting).</param>
/// <param name="Fitting">The fitting created, or null.</param>
[Description("Result of connect_mep.")]
public sealed record ConnectMepResult(string Mode, IReadOnlyList<MepConnection> Connections, ElementRef? Fitting);

/// <summary>Arguments of <c>place_mep_family</c>.</summary>
public sealed record PlaceMepFamilyRequest : WriteRequest
{
    /// <summary>Gets the family type.</summary>
    [Description("64-bit ElementId of a family type of an MEP category (air terminal, lighting fixture, plumbing fixture, electrical equipment or fixture, mechanical equipment, devices). Use list_types.")]
    public required long TypeId { get; init; }

    /// <summary>Gets the level.</summary>
    [Description("64-bit ElementId of the level.")]
    public required long LevelId { get; init; }

    /// <summary>Gets the point.</summary>
    [Description("Point [x, y] or [x, y, z] in metres, project coordinates. z is the absolute elevation; omit it to use the level elevation.")]
    public required IReadOnlyList<double> Point { get; init; }

    /// <summary>Gets the rotation.</summary>
    [Description("Rotation around the vertical axis in degrees, counter-clockwise. Default 0.")]
    public double? RotationDegrees { get; init; }

    /// <summary>Gets the host.</summary>
    [Description("Optional 64-bit ElementId of the host (wall, floor, ceiling) for hosted or face-based families. The nearest face of the host to the point is used.")]
    public long? HostId { get; init; }
}

/// <summary>Result of <c>place_mep_family</c>.</summary>
/// <param name="Element">The instance created.</param>
/// <param name="Type">Its family type.</param>
/// <param name="TypeName">Type name (untrusted).</param>
/// <param name="Host">The host used, or null.</param>
/// <param name="Position">Position [x, y, z] in metres, project coordinates.</param>
/// <param name="ConnectorCount">Number of MEP connectors of the instance.</param>
[Description("Family instance placed by place_mep_family.")]
public sealed record PlaceMepFamilyResult(
    ElementRef Element,
    ElementRef Type,
    ModelText TypeName,
    ElementRef? Host,
    IReadOnlyList<double> Position,
    int ConnectorCount);

/// <summary>Arguments of <c>set_system_classification</c>.</summary>
public sealed record SetSystemClassificationRequest : WriteRequest
{
    /// <summary>Gets the operation.</summary>
    [Description("'set_type' (change the system type of duct or pipe 'elementIds'), 'create_system' (new duct or piping system of 'systemTypeId' from the free connectors of 'elementIds'), 'rename' (a system), 'add_to_system' or 'remove_from_system' ('elementIds' of an existing 'systemId').")]
    [AllowedStringValues(MepSystemOperations.SetType, MepSystemOperations.CreateSystem, MepSystemOperations.Rename, MepSystemOperations.Add, MepSystemOperations.Remove)]
    public required string Operation { get; init; }

    /// <summary>Gets the elements.</summary>
    [Description("1 to 200 64-bit ElementIds of ducts, pipes, equipment or terminals.")]
    [ItemCount(1, 200)]
    public IReadOnlyList<long>? ElementIds { get; init; }

    /// <summary>Gets the system type.</summary>
    [Description("set_type, create_system: 64-bit ElementId of the system type (from list_mep_systems 'systemTypes').")]
    public long? SystemTypeId { get; init; }

    /// <summary>Gets the system.</summary>
    [Description("rename, add_to_system, remove_from_system: 64-bit ElementId of the system (from list_mep_systems).")]
    public long? SystemId { get; init; }

    /// <summary>Gets the name.</summary>
    [Description("rename: new system name. create_system: optional name. Aliases are restored to real values in Revit.")]
    [ModelTextInput]
    public string? Name { get; init; }
}

/// <summary>Result of <c>set_system_classification</c>.</summary>
/// <param name="Operation">Operation done.</param>
/// <param name="System">The system created or changed, or null.</param>
/// <param name="SystemName">Name of that system (untrusted), or null.</param>
/// <param name="Elements">Elements changed.</param>
[Description("Result of set_system_classification.")]
public sealed record SetSystemClassificationResult(
    string Operation,
    ElementRef? System,
    ModelText? SystemName,
    IReadOnlyList<ElementRef> Elements);

/// <summary>Descriptors of the MEP creation tools.</summary>
public static class MepCreationTools
{
    /// <summary>MCP name of <c>create_mep_curve</c>.</summary>
    public const string CreateMepCurveName = "create_mep_curve";

    /// <summary>MCP name of <c>connect_mep</c>.</summary>
    public const string ConnectMepName = "connect_mep";

    /// <summary>MCP name of <c>place_mep_family</c>.</summary>
    public const string PlaceMepFamilyName = "place_mep_family";

    /// <summary>MCP name of <c>set_system_classification</c>.</summary>
    public const string SetSystemClassificationName = "set_system_classification";

    /// <summary>Maximum number of points of <c>create_mep_curve</c>.</summary>
    public const int MaxPoints = 100;

    /// <summary>Maximum number of elements of <c>set_system_classification</c>.</summary>
    public const int MaxElements = 200;

    private const string WriteTail = DescriptionText.WriteTail + " " + DescriptionText.NamesAreData;

    /// <summary>Gets the descriptor of <c>create_mep_curve</c>.</summary>
    public static ToolDescriptor CreateMepCurve { get; } = new(
        name: CreateMepCurveName,
        version: 1,
        toolset: Toolsets.Mep,
        risk: RiskLevel.Write,
        title: "Create MEP curve",
        description:
            "Draws a duct, pipe, cable tray, conduit, flexible duct or flexible pipe ('kind') through 2 to 100 points [x, y, z] in metres " +
            "(project coordinates) on a level, with a type, a system type (duct, pipe) and a size in metres: 'diameter' or 'width' and 'height'. " +
            "Rigid kinds make one segment per pair of points; 'fittings': true joins them with elbows or unions when the routing preferences allow, " +
            "otherwise a warning is returned. Returns the curves and fittings created. " + WriteTail,
        requestType: typeof(CreateMepCurveRequest),
        resultType: typeof(WriteResult<CreateMepCurveResult>),
        modelFields: WriteModelFields.With(new ModelField("data.data.typeName", DataClass.Technical)),
        typicalResponseSize: "about 100 bytes per element");

    /// <summary>Gets the descriptor of <c>connect_mep</c>.</summary>
    public static ToolDescriptor ConnectMep { get; } = new(
        name: ConnectMepName,
        version: 1,
        toolset: Toolsets.Mep,
        risk: RiskLevel.Write,
        title: "Connect MEP elements",
        description:
            "Connects two MEP elements ('firstId', 'secondId') by their nearest free connectors of the same domain, or inserts a 'fitting' " +
            "between them: 'elbow', 'tee' (with a 'branchId'), 'transition' or 'union'. Refuses with a hint when Revit cannot connect or " +
            "when the elements have no free connector; nothing is changed then. Returns the connector pairs or the fitting created. " +
            WriteTail,
        requestType: typeof(ConnectMepRequest),
        resultType: typeof(WriteResult<ConnectMepResult>),
        modelFields: WriteModelFields.Base,
        typicalResponseSize: "about 200 bytes");

    /// <summary>Gets the descriptor of <c>place_mep_family</c>.</summary>
    public static ToolDescriptor PlaceMepFamily { get; } = new(
        name: PlaceMepFamilyName,
        version: 1,
        toolset: Toolsets.Mep,
        risk: RiskLevel.Write,
        title: "Place MEP family",
        description:
            "Places an MEP family instance (air terminal, lighting or plumbing fixture, electrical or mechanical equipment, device) from a " +
            "type 'typeId' on a level at a point [x, y] or [x, y, z] in metres, with an optional rotation in degrees and an optional 'hostId' " +
            "(wall, floor, ceiling) for hosted or face-based families. Activates the type when needed. Refuses other categories and " +
            "families that cannot be placed at a point. Returns the instance, its position and its connector count. " + WriteTail,
        requestType: typeof(PlaceMepFamilyRequest),
        resultType: typeof(WriteResult<PlaceMepFamilyResult>),
        modelFields: WriteModelFields.With(new ModelField("data.data.typeName", DataClass.Technical)),
        typicalResponseSize: "about 250 bytes");

    /// <summary>Gets the descriptor of <c>set_system_classification</c>.</summary>
    public static ToolDescriptor SetSystemClassification { get; } = new(
        name: SetSystemClassificationName,
        version: 1,
        toolset: Toolsets.Mep,
        risk: RiskLevel.Write,
        title: "Set MEP system classification",
        description:
            "System operations by 'operation': 'set_type' (system type of duct or pipe 'elementIds'), 'create_system' (a duct or piping " +
            "system of 'systemTypeId', optional 'name', from the free connectors of 'elementIds'), 'rename' (a 'systemId'), 'add_to_system' " +
            "and 'remove_from_system' ('elementIds' of a 'systemId'). Find systems and system types with list_mep_systems. Revit may refuse " +
            "(for example removing the last terminal): the call then fails cleanly. " + WriteTail,
        requestType: typeof(SetSystemClassificationRequest),
        resultType: typeof(WriteResult<SetSystemClassificationResult>),
        modelFields: WriteModelFields.With(new ModelField("data.data.systemName", DataClass.FreeText)),
        typicalResponseSize: "about 100 bytes per element");
}
