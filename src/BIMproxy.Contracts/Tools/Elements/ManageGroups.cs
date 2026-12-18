// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using System.ComponentModel;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Requests;
using BIMproxy.Contracts.Responses;

namespace BIMproxy.Contracts.Tools.Elements;

/// <summary>Values of the <c>target</c> argument of <c>manage_groups</c>.</summary>
public static class GroupTargets
{
    /// <summary>Model groups.</summary>
    public const string Group = "group";

    /// <summary>Assemblies.</summary>
    public const string Assembly = "assembly";
}

/// <summary>Values of the <c>operation</c> argument of <c>manage_groups</c>.</summary>
public static class GroupOperations
{
    /// <summary>Lists groups (and group types) or assemblies with their member counts.</summary>
    public const string List = "list";

    /// <summary>Lists the members of one group or assembly.</summary>
    public const string Members = "members";

    /// <summary>Creates a group or an assembly from element ids.</summary>
    public const string Create = "create";

    /// <summary>Dissolves a group (its members stay).</summary>
    public const string Ungroup = "ungroup";

    /// <summary>Places a new instance of a group type.</summary>
    public const string Place = "place";

    /// <summary>Creates views, schedules and a sheet of an assembly.</summary>
    public const string AssemblyViews = "assembly_views";
}

/// <summary>Values of <c>views</c> of <c>manage_groups</c> with <c>assembly_views</c>.</summary>
public static class AssemblyViewKinds
{
    /// <summary>Kinds, in the order the views are made; the sheet comes last.</summary>
    public static readonly string[] All =
    [
        "3d", "elevation_front", "elevation_back", "elevation_left", "elevation_right", "elevation_top", "elevation_bottom",
        "section_a", "section_b", "horizontal", "material_takeoff", "part_list", "schedule", "sheet",
    ];
}

/// <summary>Arguments of <c>manage_groups</c>.</summary>
public sealed record ManageGroupsRequest : WriteRequest
{
    /// <summary>Gets the operation.</summary>
    [Description("'list' groups (with their types) or assemblies and their member counts; 'members' of the group or assembly 'id'; 'create' a group or assembly from 'ids'; 'ungroup' the group 'id' (its members stay in the model; groups only); 'place' a new instance of the group type 'typeId' at 'point'; 'assembly_views' makes the 'views' of the assembly 'id'.")]
    [AllowedStringValues(GroupOperations.List, GroupOperations.Members, GroupOperations.Create, GroupOperations.Ungroup, GroupOperations.Place, GroupOperations.AssemblyViews)]
    public required string Operation { get; init; }

    /// <summary>Gets the target kind.</summary>
    [Description("'group' (default) for model groups, 'assembly' for assemblies.")]
    [AllowedStringValues(GroupTargets.Group, GroupTargets.Assembly)]
    public string? Target { get; init; }

    /// <summary>Gets the group or assembly id.</summary>
    [Description("64-bit ElementId of the group or assembly (members, ungroup), from 'list'.")]
    public long? Id { get; init; }

    /// <summary>Gets the member ids.</summary>
    [Description("64-bit ElementIds (1-500) of the elements to group or assemble (create). Elements already in a group or assembly are refused.")]
    [ItemCount(1, 500)]
    public IReadOnlyList<long>? Ids { get; init; }

    /// <summary>Gets the name.</summary>
    [Description("create: name of the new group type or assembly type (unique). Optional: Revit names it 'Group 1'... Aliases are restored.")]
    [ModelTextInput]
    public string? Name { get; init; }

    /// <summary>Gets the group type to place.</summary>
    [DescribeOnly]
    [Description("place: 64-bit ElementId of the group type (from 'list' types).")]
    public long? TypeId { get; init; }

    /// <summary>Gets the placement point.</summary>
    [DescribeOnly]
    [Description("place: [x, y] or [x, y, z] in project metres (z default 0).")]
    public IReadOnlyList<double>? Point { get; init; }

    /// <summary>Gets the assembly views.</summary>
    [DescribeOnly]
    [Description("assembly_views: kinds (1-14): 3d, elevation_front, elevation_back, elevation_left, elevation_right, elevation_top, elevation_bottom, section_a, section_b, horizontal, material_takeoff, part_list, schedule (of 'namingCategory'), sheet (made last).")]
    [ItemCount(1, 14)]
    public IReadOnlyList<string>? Views { get; init; }

    /// <summary>Gets the title block.</summary>
    [DescribeOnly]
    [Description("assembly_views with 'sheet': title block type id (list_titleblocks). Omit for none.")]
    public long? TitleBlockId { get; init; }

    /// <summary>Gets the naming category.</summary>
    [Description("create with target 'assembly': category (built-in id such as 'OST_Walls', or its name) that names the assembly; it must be the category of at least one member. Default: the category with the most members.")]
    public string? NamingCategory { get; init; }
}

/// <summary>A group or an assembly.</summary>
[Description("A model group or an assembly with its member count.")]
public sealed record GroupInfo(ElementRef Element, ModelText Name, long TypeId, int MemberCount);

/// <summary>A group type.</summary>
[Description("A group type with the number of groups placed.")]
public sealed record GroupTypeInfo(ElementRef Type, ModelText Name, int Instances);

/// <summary>Tool-specific payload of <c>manage_groups</c>.</summary>
/// <param name="Types">Group types (list of groups), else empty</param>
/// <param name="Truncated">True when the lists were cut to 500 entries</param>
/// <param name="Operation">Operation done</param>
/// <param name="Target">Target kind</param>
/// <param name="Containers">Groups or assemblies</param>
/// <param name="Members">Member references (members, create, ungroup)</param>
/// <param name="Created">Views, schedules and sheet made by assembly_views</param>
[Description("Result of manage_groups.")]
public sealed record ManageGroupsResult(
    string Operation,
    string Target,
    IReadOnlyList<GroupInfo> Containers,
    IReadOnlyList<GroupTypeInfo> Types,
    IReadOnlyList<ElementRef> Members,
    bool Truncated,
    IReadOnlyList<ElementRef>? Created = null);

/// <summary>Descriptor of <c>manage_groups</c> (toolset <c>elements</c>).</summary>
public static class ManageGroupsTool
{
    /// <summary>MCP name of <c>manage_groups</c>.</summary>
    public const string Name = "manage_groups";

    /// <summary>Maximum number of members per call, and of entries listed.</summary>
    public const int MaxItems = 500;

    /// <summary>Gets the descriptor of <c>manage_groups</c>.</summary>
    public static ToolDescriptor Descriptor { get; } = new(
        name: Name,
        version: 1,
        toolset: Toolsets.Elements,
        risk: RiskLevel.Write,
        title: "Manage groups and assemblies",
        description:
            "Lists model groups (with their types) or assemblies and their member counts, lists the members of one, creates a group or an assembly from up to 500 element ids, and ungroups a group (its members stay), places a group type at a point ('place'), and makes the views, schedules and sheet of an assembly ('assembly_views'). " +
            "Use 'target': 'assembly' for assemblies (create needs a naming category, default the most frequent member category); 'name' names the new type. " +
            "Members already grouped or assembled, and elements that cannot be grouped, are refused with the reason. " +
            "Write operation; a group or assembly created is undoable via undo_action (it is dissolved, its members stay, and the new type is removed); an ungroup is not (Ctrl+Z in Revit). " +
            "Pass dryRun: true first, 'modelVersion' and 'idempotencyKey'. " + DescriptionText.NamesAreData,
        requestType: typeof(ManageGroupsRequest),
        resultType: typeof(WriteResult<ManageGroupsResult>),
        modelFields: WriteModelFields.With(
            new ModelField("data.data.containers[].name", DataClass.Technical),
            new ModelField("data.data.types[].name", DataClass.Technical)),
        typicalResponseSize: "about 100 bytes per group");
}
