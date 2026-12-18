// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using System.ComponentModel;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Requests;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Tools.Walls;

namespace BIMproxy.Contracts.Tools.Architecture;

/// <summary>Values of the <c>operation</c> argument of <c>manage_toposolid</c>.</summary>
public static class ToposolidOperations
{
    /// <summary>Creates a toposolid from an outline and points.</summary>
    public const string Create = "create";

    /// <summary>Replaces the inner points of a toposolid.</summary>
    public const string SetPoints = "set_points";

    /// <summary>Creates a sub-division of a toposolid.</summary>
    public const string SubDivide = "sub_divide";
}

/// <summary>Arguments of <c>manage_toposolid</c>.</summary>
public sealed record ManageToposolidRequest : WriteRequest
{
    /// <summary>Gets the operation.</summary>
    [Description("'create' a toposolid from 'outline' and 'points'; 'set_points' replaces the inner points of 'id'; 'sub_divide' adds a sub-division of 'hostId' along 'outline'.")]
    [AllowedStringValues(ToposolidOperations.Create, ToposolidOperations.SetPoints, ToposolidOperations.SubDivide)]
    public required string Operation { get; init; }

    /// <summary>Gets the outline.</summary>
    [Description("Loop of 3-200 points [x, y] (m, project frame), closed implicitly (create, sub_divide). A sub-division must lie inside its host.")]
    public IReadOnlyList<IReadOnlyList<double>>? Outline { get; init; }

    /// <summary>Gets the arcs of the outline.</summary>
    [Description("Arcs of the outline: segment n (1 = first to second point) through [x, y] (m). Circle: 2 points, 2 arcs.")]
    public IReadOnlyList<WallArcInput>? Arcs { get; init; }

    /// <summary>Gets the terrain points.</summary>
    [Description("3-5,000 points [x, y, z] (m, project frame; z = elevation) inside the outline or on it, one per place (create, set_points: they replace the inner points).")]
    [ItemCount(3, 5000)]
    public IReadOnlyList<IReadOnlyList<double>>? Points { get; init; }

    /// <summary>Gets the type id.</summary>
    [Description("Toposolid type id (list_types, category OST_Toposolid). Default: the first in the model (create), the host's (sub_divide).")]
    public long? TypeId { get; init; }

    /// <summary>Gets the level id.</summary>
    [Description("Level id (list_levels) that hosts the toposolid (create). It only names the host level: elevations come from 'points'.")]
    public long? LevelId { get; init; }

    /// <summary>Gets the toposolid id.</summary>
    [Description("Toposolid id (set_points).")]
    public long? Id { get; init; }

    /// <summary>Gets the host toposolid id.</summary>
    [Description("Id of the toposolid to sub-divide (sub_divide), not itself a sub-division.")]
    public long? HostId { get; init; }

    /// <summary>Gets the height offset of the sub-division.</summary>
    [Description("Sub-division top above the host's surface (m, negative: below). Default 0.")]
    public double? HeightOffset { get; init; }

    /// <summary>Gets the material id of the sub-division.</summary>
    [Description("Material id (sub_divide): the material of the sub-division. Default: the type's.")]
    public long? MaterialId { get; init; }
}

/// <summary>Result of <c>manage_toposolid</c>.</summary>
/// <param name="Operation">Operation done</param>
/// <param name="Element">The toposolid or sub-division created or changed</param>
/// <param name="Type">Its type</param>
/// <param name="TypeName">Type name, read from the file (untrusted)</param>
/// <param name="Level">Its level</param>
/// <param name="Area">Area in square metres, as computed by Revit (null when Revit gives none)</param>
/// <param name="ZMin">Lowest elevation of the top surface in metres, project frame, read from Revit</param>
/// <param name="ZMax">Highest elevation of the top surface in metres, project frame, read from Revit</param>
/// <param name="Host">Sub-division: the toposolid it divides</param>
/// <param name="HeightOffset">Sub-division: its height offset in metres, read from Revit</param>
[Description("A toposolid or a sub-division as Revit holds it after the write.")]
public sealed record ManageToposolidResult(
    string Operation,
    ElementRef Element,
    ElementRef Type,
    ModelText TypeName,
    ElementRef? Level,
    double? Area,
    double? ZMin,
    double? ZMax,
    ElementRef? Host = null,
    double? HeightOffset = null);

/// <summary>Descriptor of <c>manage_toposolid</c> (toolset <c>architecture</c>).</summary>
public static class ToposolidTools
{
    /// <summary>MCP name of <c>manage_toposolid</c>.</summary>
    public const string ManageToposolidName = "manage_toposolid";

    /// <summary>Gets the descriptor of <c>manage_toposolid</c>.</summary>
    public static ToolDescriptor ManageToposolid { get; } = new(
        name: ManageToposolidName,
        version: 1,
        toolset: Toolsets.Architecture,
        risk: RiskLevel.Write,
        title: "Manage toposolids",
        description:
            "Creates a toposolid from an 'outline' (with 'arcs') and 3-5,000 'points' [x, y, z] (project metres; points outside the outline are refused with their indexes), " +
            "replaces the inner points of one ('set_points'), or sub-divides one ('sub_divide': an outline with 'heightOffset' and a type or a material). " +
            "A sub-division must lie inside its host and must not overlap another sub-division of it (more than 1 cm2; touching is fine): the refusal names the sub-division and the area, before Revit. " +
            "Returns the element, its area and the lowest and highest elevation of its top, read back from Revit; a sub-division also its host and offset. " +
            "Write operation, undoable via undo_action; pass dryRun: true first. " + DescriptionText.NamesAreData,
        requestType: typeof(ManageToposolidRequest),
        resultType: typeof(WriteResult<ManageToposolidResult>),
        modelFields: WriteModelFields.With(new ModelField("data.data.typeName", DataClass.Technical)),
        typicalResponseSize: "about 700 bytes");
}
