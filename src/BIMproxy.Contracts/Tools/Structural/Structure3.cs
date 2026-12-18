// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using System.ComponentModel;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Requests;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Tools.Annotation;

namespace BIMproxy.Contracts.Tools.Structural;

/// <summary>Values of the <c>kind</c> argument of <c>create_reinforcement</c>.</summary>
public static class ReinforcementKinds
{
    /// <summary>Area reinforcement in a floor or wall.</summary>
    public const string Area = "area";

    /// <summary>Path reinforcement along a polyline of a floor or wall.</summary>
    public const string Path = "path";

    /// <summary>Fabric area (welded wire mesh) in a floor or wall.</summary>
    public const string Fabric = "fabric";
}

/// <summary>Arguments of <c>create_reinforcement</c>.</summary>
public sealed record CreateReinforcementRequest : WriteRequest
{
    /// <summary>Gets the kind.</summary>
    [Description("'area': area reinforcement; 'path': path reinforcement along 'points'; 'fabric': fabric area (mesh). All in a structural floor or wall.")]
    [AllowedStringValues(ReinforcementKinds.Area, ReinforcementKinds.Path, ReinforcementKinds.Fabric)]
    public required string Kind { get; init; }

    /// <summary>Gets the host id.</summary>
    [Description("64-bit ElementId of the structural floor or wall that hosts the reinforcement.")]
    public required long HostId { get; init; }

    /// <summary>Gets the points.</summary>
    [Description("area, fabric: 3-100 vertices [x, y, z] in metres (x, y project coordinates, z relative to the project base point) of a closed polygon in one plane parallel to a face of the host. path: 2-100 points of the polyline.")]
    [ItemCount(2, 100)]
    public required IReadOnlyList<IReadOnlyList<double>> Points { get; init; }

    /// <summary>Gets the major direction.</summary>
    [Description("area, fabric: [dx, dy, dz] major direction of the bars, in the plane of 'points'. Default along the first edge.")]
    public IReadOnlyList<double>? MajorDirection { get; init; }

    /// <summary>Gets the type id.</summary>
    [Description("64-bit ElementId of the area, path or fabric area type. Omit for the first one of the model.")]
    public long? TypeId { get; init; }

    /// <summary>Gets the bar type id.</summary>
    [Description("area, path: 64-bit ElementId of a rebar bar type (list_types 'OST_Rebar'). Omit for the first one of the model.")]
    public long? BarTypeId { get; init; }

    /// <summary>Gets the sheet type id.</summary>
    [Description("fabric: 64-bit ElementId of a fabric sheet type. Omit for the first one of the model.")]
    public long? SheetTypeId { get; init; }

    /// <summary>Gets a value indicating whether the path bars are flipped.</summary>
    [Description("path: put the bars on the other side of the polyline. Default false.")]
    public bool? Flip { get; init; }
}

/// <summary>Result of <c>create_reinforcement</c>.</summary>
/// <param name="Kind">Kind created</param>
/// <param name="Element">The reinforcement</param>
/// <param name="Host">The host</param>
/// <param name="Type">Its type</param>
/// <param name="TypeName">Type name (untrusted)</param>
[Description("Reinforcement created by create_reinforcement.")]
public sealed record CreateReinforcementResult(string Kind, ElementRef Element, ElementRef Host, ElementRef Type, ModelText TypeName);

/// <summary>Values of the <c>kind</c> argument of <c>create_framing_system</c>.</summary>
public static class FramingSystemKinds
{
    /// <summary>Beam system: parallel beams over an outline.</summary>
    public const string BeamSystem = "beam_system";

    /// <summary>Truss along a line.</summary>
    public const string Truss = "truss";
}

/// <summary>Arguments of <c>create_framing_system</c>.</summary>
public sealed record CreateFramingSystemRequest : WriteRequest
{
    /// <summary>Gets the kind.</summary>
    [Description("'beam_system': parallel beams over the closed outline 'points', spaced by 'spacing' or 'count'; 'truss': a truss from 'points[0]' to 'points[1]'.")]
    [AllowedStringValues(FramingSystemKinds.BeamSystem, FramingSystemKinds.Truss)]
    public required string Kind { get; init; }

    /// <summary>Gets the level id.</summary>
    [Description("64-bit ElementId of the level the system sits on (from list_levels); it needs a plan view.")]
    public required long LevelId { get; init; }

    /// <summary>Gets the points.</summary>
    [Description("beam_system: 3-50 vertices [x, y] in metres in project coordinates of a closed outline of lines. truss: exactly 2 points, start and end.")]
    [ItemCount(2, 50)]
    public required IReadOnlyList<PlanPoint> Points { get; init; }

    /// <summary>Gets the offset.</summary>
    [Description("truss: elevation of the truss above the level in metres (negative is below). Default 0.")]
    public double? Offset { get; init; }

    /// <summary>Gets the type id.</summary>
    [Description("beam_system: 64-bit ElementId of the beam type (list_types 'OST_StructuralFraming'); truss: of the truss type. Omit for the first one of the model.")]
    public long? TypeId { get; init; }

    /// <summary>Gets the direction edge.</summary>
    [Description("beam_system: 0-based index of the outline edge the beams run parallel to. Default 0.")]
    public int? DirectionEdge { get; init; }

    /// <summary>Gets the spacing.</summary>
    [Description("beam_system: distance between the beams in metres (centred). Pass either 'spacing' or 'count'.")]
    public double? Spacing { get; init; }

    /// <summary>Gets the count.</summary>
    [Description("beam_system: number of beams (1-200). Pass either 'spacing' or 'count'.")]
    public int? Count { get; init; }
}

/// <summary>Result of <c>create_framing_system</c>.</summary>
/// <param name="Kind">Kind created</param>
/// <param name="Element">The beam system or truss</param>
/// <param name="Type">Its type</param>
/// <param name="TypeName">Type name (untrusted)</param>
/// <param name="Members">Number of beams or truss members it holds</param>
[Description("Framing system created by create_framing_system.")]
public sealed record CreateFramingSystemResult(string Kind, ElementRef Element, ElementRef Type, ModelText TypeName, int Members);

/// <summary>Values of the <c>kind</c> argument of <c>create_structural_joint</c>.</summary>
public static class StructuralJointKinds
{
    /// <summary>Structural connection between elements.</summary>
    public const string Connection = "connection";

    /// <summary>Boundary conditions (support) of an analytical element.</summary>
    public const string BoundaryConditions = "boundary_conditions";

    /// <summary>Releases, rotation, section type and other properties of an analytical member or panel.</summary>
    public const string AnalyticalProperties = "analytical_properties";
}

/// <summary>Names of the analytical structural roles of <c>create_structural_joint</c>.</summary>
public static class AnalyticalRoleNames
{
    /// <summary>All the names, in the order of the API.</summary>
    public static readonly string[] All = ["unset", "member", "beam", "girder", "column", "wall", "floor", "panel", "cladding"];
}

/// <summary>Names of the 'analyze as' values of <c>create_structural_joint</c>.</summary>
public static class AnalyzeAsNames
{
    /// <summary>All the names.</summary>
    public static readonly string[] All =
        ["not_for_analysis", "not_applicable", "gravity", "lateral", "gravity_lateral", "hanger", "slab_one_way", "slab_two_way", "slab_on_grade", "mat"];
}

/// <summary>The release at one end of an analytical member.</summary>
public sealed record AnalyticalReleaseEdit
{
    /// <summary>Gets the type.</summary>
    [Description("A standard release. Pass either this or 'released'.")]
    [AllowedStringValues("fixed", "pinned", "bending_moment")]
    public string? Type { get; init; }

    /// <summary>Gets the released degrees of freedom.</summary>
    [Description("A user-defined release: the forces and moments let free (fx, fy, fz, mx, my, mz); an empty list fixes them all.")]
    [ItemCount(0, 6)]
    public IReadOnlyList<string>? Released { get; init; }
}

/// <summary>Properties of an analytical member or panel to change.</summary>
public sealed record AnalyticalEdit
{
    /// <summary>Gets the start release.</summary>
    [Description("Member: release at the start.")]
    public AnalyticalReleaseEdit? StartRelease { get; init; }

    /// <summary>Gets the end release.</summary>
    [Description("Member: release at the end.")]
    public AnalyticalReleaseEdit? EndRelease { get; init; }

    /// <summary>Gets the rotation.</summary>
    [Description("Member: cross-section rotation in degrees.")]
    public double? Rotation { get; init; }

    /// <summary>Gets the section type.</summary>
    [Description("Member: 64-bit ElementId of a structural framing or column type for the section.")]
    public long? SectionTypeId { get; init; }

    /// <summary>Gets the structural role.</summary>
    [Description("Structural role: unset, member, beam, girder, column, wall, floor, panel or cladding.")]
    public string? StructuralRole { get; init; }

    /// <summary>Gets the analyze as value.</summary>
    [Description("Analyze as: not_for_analysis, not_applicable, gravity, lateral, gravity_lateral, hanger, slab_one_way, slab_two_way, slab_on_grade or mat.")]
    public string? AnalyzeAs { get; init; }

    /// <summary>Gets the material.</summary>
    [Description("64-bit ElementId of the material.")]
    public long? MaterialId { get; init; }

    /// <summary>Gets the thickness.</summary>
    [Description("Panel: thickness in metres.")]
    public double? Thickness { get; init; }
}

/// <summary>Values of the <c>geometry</c> argument of <c>create_structural_joint</c>.</summary>
public static class SupportGeometries
{
    /// <summary>A support at one point.</summary>
    public const string Point = "point";

    /// <summary>A support along a straight line.</summary>
    public const string Line = "line";

    /// <summary>A support over an area bounded by a closed polygon.</summary>
    public const string Area = "area";
}

/// <summary>Values of the <c>support</c> argument of <c>create_structural_joint</c>.</summary>
public static class SupportKinds
{
    /// <summary>All translations and rotations fixed.</summary>
    public const string Fixed = "fixed";

    /// <summary>Translations fixed, rotations released.</summary>
    public const string Pinned = "pinned";

    /// <summary>Vertical translation fixed, the rest released.</summary>
    public const string Roller = "roller";
}

/// <summary>Arguments of <c>create_structural_joint</c>.</summary>
public sealed record CreateStructuralJointRequest : WriteRequest
{
    /// <summary>Gets the kind.</summary>
    [Description("'connection': a structural connection joining 'ids'; 'boundary_conditions': a point, line or area support on analytical element 'hostId' (Revit 2027); 'analytical_properties': changes 'analytical' on the analytical member or panel 'hostId'.")]
    [AllowedStringValues(StructuralJointKinds.Connection, StructuralJointKinds.BoundaryConditions, StructuralJointKinds.AnalyticalProperties)]
    public required string Kind { get; init; }

    /// <summary>Gets the ids.</summary>
    [Description("connection: 1-50 columns, beams, braces, walls, floors or foundations to connect; the first is the primary one.")]
    [ItemCount(1, 50)]
    public IReadOnlyList<long>? Ids { get; init; }

    /// <summary>Gets the connection type id.</summary>
    [Description("connection: 64-bit ElementId of a structural connection type loaded in the project. Omit for a generic connection.")]
    public long? ConnectionTypeId { get; init; }

    /// <summary>Gets the host id.</summary>
    [Description("boundary_conditions, analytical_properties: 64-bit ElementId of an analytical member or panel, or of the structural element that owns it.")]
    public long? HostId { get; init; }

    /// <summary>Gets the geometry of the support.</summary>
    [Description("boundary_conditions: 'point' (default), 'line' (along 'points') or 'area' (over the polygon 'points').")]
    [AllowedStringValues(SupportGeometries.Point, SupportGeometries.Line, SupportGeometries.Area)]
    public string? Geometry { get; init; }

    /// <summary>Gets the point.</summary>
    [Description("boundary_conditions 'point': [x, y, z] in metres on the host. Default: the start of a member.")]
    public IReadOnlyList<double>? Point { get; init; }

    /// <summary>Gets the points of a line or area support.</summary>
    [Description("boundary_conditions 'line': 2 points [x, y, z] in metres; 'area': 3 to 100 points of a closed polygon in one plane, on the host (not repeated at the end).")]
    [ItemCount(2, 100)]
    public IReadOnlyList<IReadOnlyList<double>>? Points { get; init; }

    /// <summary>Gets the support.</summary>
    [Description("boundary_conditions: 'fixed', 'pinned' or 'roller'. A line also fixes or releases the rotation about its axis; an area has no rotations (fixed and pinned are the same).")]
    [AllowedStringValues(SupportKinds.Fixed, SupportKinds.Pinned, SupportKinds.Roller)]
    public string? Support { get; init; }

    /// <summary>Gets the analytical properties.</summary>
    [DescribeOnly]
    [Description("analytical_properties: the properties to change; the others stay.")]
    public AnalyticalEdit? Analytical { get; init; }
}

/// <summary>The release at one end of an analytical member.</summary>
/// <param name="Type">fixed, pinned, bending_moment or user_defined</param>
/// <param name="Released">user_defined: the forces and moments let free, else empty</param>
[Description("A release at one end of an analytical member.")]
public sealed record AnalyticalRelease(string Type, IReadOnlyList<string> Released);

/// <summary>Properties of an analytical member or panel.</summary>
/// <param name="Kind">member or panel</param>
/// <param name="StartRelease">Member: release at the start, else null</param>
/// <param name="EndRelease">Member: release at the end, else null</param>
/// <param name="Rotation">Member: cross-section rotation in degrees, else null</param>
/// <param name="SectionTypeId">Member: id of the section type, or null</param>
/// <param name="StructuralRole">Structural role name</param>
/// <param name="AnalyzeAs">Analyze as name</param>
/// <param name="MaterialId">Material id, or null</param>
/// <param name="Thickness">Panel: thickness in metres, else null</param>
[Description("Properties of an analytical member or panel.")]
public sealed record AnalyticalInfo(
    string Kind,
    AnalyticalRelease? StartRelease,
    AnalyticalRelease? EndRelease,
    double? Rotation,
    long? SectionTypeId,
    string StructuralRole,
    string AnalyzeAs,
    long? MaterialId,
    double? Thickness);

/// <summary>Result of <c>create_structural_joint</c>.</summary>
/// <param name="Kind">Kind created</param>
/// <param name="Element">The connection or boundary conditions</param>
/// <param name="Connected">connection: the elements joined</param>
/// <param name="Analytical">analytical_properties: the properties after the change, else null</param>
[Description("Joint created by create_structural_joint.")]
public sealed record CreateStructuralJointResult(string Kind, ElementRef Element, IReadOnlyList<ElementRef> Connected, AnalyticalInfo? Analytical = null);

/// <summary>Descriptors of the structure 3 tools (reinforcement, framing systems, joints).</summary>
public static class Structure3Tools
{
    /// <summary>MCP name of <c>create_reinforcement</c>.</summary>
    public const string CreateReinforcementName = "create_reinforcement";

    /// <summary>MCP name of <c>create_framing_system</c>.</summary>
    public const string CreateFramingSystemName = "create_framing_system";

    /// <summary>MCP name of <c>create_structural_joint</c>.</summary>
    public const string CreateStructuralJointName = "create_structural_joint";

    private const string WriteHelp = DescriptionText.WriteTail + " " + DescriptionText.NamesAreData;

    /// <summary>Gets the descriptor of <c>create_reinforcement</c>.</summary>
    public static ToolDescriptor CreateReinforcement { get; } = new(
        name: CreateReinforcementName,
        version: 1,
        toolset: Toolsets.Structure,
        risk: RiskLevel.Write,
        title: "Create area, path or fabric reinforcement",
        description:
            "Creates reinforcement in a structural floor or wall: 'area' reinforcement inside a closed polygon, 'path' reinforcement along a polyline, " +
            "or a 'fabric' area (welded mesh). Points [x, y, z] in metres. Types default to the first of the model. " +
            "For single bars and stirrups use create_rebar. " + WriteHelp,
        requestType: typeof(CreateReinforcementRequest),
        resultType: typeof(WriteResult<CreateReinforcementResult>),
        modelFields: WriteModelFields.With(new ModelField("data.data.typeName", DataClass.Technical)),
        typicalResponseSize: "about 300 bytes");

    /// <summary>Gets the descriptor of <c>create_framing_system</c>.</summary>
    public static ToolDescriptor CreateFramingSystem { get; } = new(
        name: CreateFramingSystemName,
        version: 1,
        toolset: Toolsets.Structure,
        risk: RiskLevel.Write,
        title: "Create beam system or truss",
        description:
            "Creates a beam system (parallel beams over a closed outline of a level, by spacing or count, along a chosen edge) or a truss (from " +
            "two points on a level, with a truss type). Points [x, y] in metres, project coordinates. Returns the system and its member count. " + WriteHelp,
        requestType: typeof(CreateFramingSystemRequest),
        resultType: typeof(WriteResult<CreateFramingSystemResult>),
        modelFields: WriteModelFields.With(new ModelField("data.data.typeName", DataClass.Technical)),
        typicalResponseSize: "about 300 bytes");

    /// <summary>Gets the descriptor of <c>create_structural_joint</c>.</summary>
    public static ToolDescriptor CreateStructuralJoint { get; } = new(
        name: CreateStructuralJointName,
        version: 1,
        toolset: Toolsets.Structure,
        risk: RiskLevel.Write,
        title: "Create structural connection or support, edit analytical properties",
        description:
            "Creates a structural connection joining columns, beams, braces, walls, floors or foundations (generic, or of a connection type " +
            "loaded in the project), or point, line or area boundary conditions (fixed, pinned or roller) on an analytical element (Revit 2027 only), " +
            "or changes the properties of an analytical member or panel (releases, rotation, section type, role, analyze as, material, thickness). " +
            "Detailed steel connections need a detailed connection type already in the project (the Steel Connections add-in loads them); fabrication elements and precast segmentation have no API. " + WriteHelp,
        requestType: typeof(CreateStructuralJointRequest),
        resultType: typeof(WriteResult<CreateStructuralJointResult>),
        modelFields: WriteModelFields.Base,
        typicalResponseSize: "about 300 bytes");
}
