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

/// <summary>Values of the <c>kind</c> argument of <c>create_foundation</c>.</summary>
public static class FoundationKinds
{
    /// <summary>Isolated footings (family instances).</summary>
    public const string Isolated = "isolated";

    /// <summary>Continuous footings under walls.</summary>
    public const string Wall = "wall";
}

/// <summary>Arguments of <c>create_foundation</c>.</summary>
public sealed record CreateFoundationRequest : WriteRequest
{
    /// <summary>Gets the kind.</summary>
    [Description("'isolated': one footing (family instance) under each column of 'columnIds' or at each of 'points'; 'wall': one continuous footing under each wall of 'wallIds'.")]
    [AllowedStringValues(FoundationKinds.Isolated, FoundationKinds.Wall)]
    public required string Kind { get; init; }

    /// <summary>Gets the type id.</summary>
    [Description("64-bit ElementId of the footing type: a structural foundation family type (list_types 'OST_StructuralFoundation') for 'isolated', a wall foundation type for 'wall'. Omit for the first one of the model.")]
    public long? TypeId { get; init; }

    /// <summary>Gets the column ids.</summary>
    [Description("isolated: 1-200 structural columns (vertical, from query_elements); each footing is placed at the column base. Pass either 'columnIds' or 'points'.")]
    [ItemCount(1, 200)]
    public IReadOnlyList<long>? ColumnIds { get; init; }

    /// <summary>Gets the points.</summary>
    [Description("isolated: 1-200 footing positions [x, y] in metres in project coordinates, with 'levelId'. Pass either 'columnIds' or 'points'.")]
    public IReadOnlyList<PlanPoint>? Points { get; init; }

    /// <summary>Gets the level id.</summary>
    [Description("isolated with 'points': 64-bit ElementId of the level the footings belong to (from list_levels).")]
    public long? LevelId { get; init; }

    /// <summary>Gets the offset.</summary>
    [Description("isolated with 'points': elevation of the footings above the level in metres (negative is below). Default 0.")]
    public double? Offset { get; init; }

    /// <summary>Gets the wall ids.</summary>
    [Description("wall: 1-200 walls (from query_elements) that receive a continuous footing.")]
    [ItemCount(1, 200)]
    public IReadOnlyList<long>? WallIds { get; init; }
}

/// <summary>One foundation created.</summary>
/// <param name="Support">The column or wall it sits under, or null for a free point</param>
/// <param name="X">X in metres (project coordinates) of an isolated footing, else null</param>
/// <param name="Y">Y in metres (project coordinates) of an isolated footing, else null</param>
/// <param name="Element">The foundation</param>
[Description("A foundation created by create_foundation.")]
public sealed record CreatedFoundation(ElementRef Element, ElementRef? Support, double? X, double? Y);

/// <summary>Result of <c>create_foundation</c>.</summary>
[Description("Foundations created by create_foundation.")]
public sealed record CreateFoundationResult(string Kind, ElementRef Type, ModelText TypeName, IReadOnlyList<CreatedFoundation> Foundations);

/// <summary>Values of the <c>kind</c> argument of <c>create_rebar</c>.</summary>
public static class RebarKinds
{
    /// <summary>Straight bars.</summary>
    public const string Set = "set";

    /// <summary>Stirrups around the section of a beam or column.</summary>
    public const string Stirrups = "stirrups";

    /// <summary>A bar of a shape of the project's rebar shape library.</summary>
    public const string Shape = "shape";
}

/// <summary>Arguments of <c>create_rebar</c>.</summary>
public sealed record CreateRebarRequest : WriteRequest
{
    /// <summary>Gets the kind.</summary>
    [Description("'set': straight bars between 'start' and 'end', repeated along 'direction'; 'stirrups': closed rectangular stirrups around the section of a beam or column, repeated along its axis; 'shape': a bar of rebar shape 'shapeId' (hooks, bends, U, L) placed at 'origin'.")]
    [AllowedStringValues(RebarKinds.Set, RebarKinds.Stirrups, RebarKinds.Shape)]
    public required string Kind { get; init; }

    /// <summary>Gets the host id.</summary>
    [Description("64-bit ElementId of the concrete host (beam, column, wall, floor, foundation) that accepts rebar.")]
    public required long HostId { get; init; }

    /// <summary>Gets the bar type id.</summary>
    [Description("64-bit ElementId of a rebar bar type (list_types 'OST_Rebar'). Omit for the first one of the model.")]
    public long? BarTypeId { get; init; }

    /// <summary>Gets the start point.</summary>
    [Description("set: first end of the bar, [x, y, z] in metres (x, y project coordinates, z elevation relative to the project base point).")]
    public IReadOnlyList<double>? Start { get; init; }

    /// <summary>Gets the end point.</summary>
    [Description("set: second end of the bar, [x, y, z] in metres.")]
    public IReadOnlyList<double>? End { get; init; }

    /// <summary>Gets the direction.</summary>
    [Description("set: [dx, dy, dz] direction in which the bars are repeated; must be perpendicular to the bar. Required with 'spacing' or 'count'.")]
    public IReadOnlyList<double>? Direction { get; init; }

    /// <summary>Gets the spacing.</summary>
    [Description("Spacing between bars in metres. set: with 'count' or 'width'; stirrups: required.")]
    public double? Spacing { get; init; }

    /// <summary>Gets the bar count.</summary>
    [Description("set: number of bars (with 'spacing' and 'direction'). Omit for a single bar or when 'width' is given.")]
    public int? Count { get; init; }

    /// <summary>Gets the width.</summary>
    [Description("set: width in metres over which the bars are distributed at most 'spacing' apart (with 'direction').")]
    public double? Width { get; init; }

    /// <summary>Gets the cover.</summary>
    [Description("stirrups: concrete cover in metres between the host faces and the stirrups. Default 0.03.")]
    public double? Cover { get; init; }

    /// <summary>Gets the shape id.</summary>
    [Description("shape: ElementId of a rebar shape; without it the refusal lists the available shapes.")]
    public long? ShapeId { get; init; }

    /// <summary>Gets the origin.</summary>
    [Description("shape: [x, y, z] in metres of the lower-left corner of the shape box.")]
    public IReadOnlyList<double>? Origin { get; init; }

    /// <summary>Gets the x direction.</summary>
    [Description("shape: direction of the shape's x axis. Default [1, 0, 0].")]
    public IReadOnlyList<double>? XDirection { get; init; }

    /// <summary>Gets the y direction.</summary>
    [Description("shape: direction of the shape's y axis, perpendicular to x. Default [0, 1, 0]. Bars repeat along the plane normal.")]
    public IReadOnlyList<double>? YDirection { get; init; }
}

/// <summary>Result of <c>create_rebar</c>.</summary>
/// <param name="Spacing">Spacing in metres, or null for a single bar</param>
/// <param name="TotalLength">Total length of the bars in metres</param>
/// <param name="Kind">Kind created</param>
/// <param name="Rebar">The rebar set</param>
/// <param name="Host">The host</param>
/// <param name="BarType">Bar type</param>
/// <param name="BarTypeName">Bar type name (untrusted)</param>
/// <param name="Quantity">Number of bars in the set</param>
[Description("Rebar created by create_rebar.")]
public sealed record CreateRebarResult(
    string Kind,
    ElementRef Rebar,
    ElementRef Host,
    ElementRef BarType,
    ModelText BarTypeName,
    int Quantity,
    double? Spacing,
    double TotalLength);

/// <summary>Arguments of <c>list_rebar</c>.</summary>
public sealed record ListRebarRequest : PagedDocumentRequest
{
    /// <summary>Gets the host ids.</summary>
    [Description("Only the rebar of these hosts (1-200 element ids). Omit for all rebar.")]
    [ItemCount(1, 200)]
    public IReadOnlyList<long>? HostIds { get; init; }

    /// <summary>Gets the view id.</summary>
    [Description("Only the rebar visible in this view (64-bit ElementId from list_views).")]
    public long? ViewId { get; init; }
}

/// <summary>One rebar set.</summary>
/// <param name="Host">The host, or null</param>
/// <param name="BarType">Bar type, or null</param>
/// <param name="Layout">Layout rule: single, fixed_number, maximum_spacing, number_with_spacing, minimum_clear_spacing</param>
/// <param name="Spacing">Spacing in metres, or null when the layout has none</param>
/// <param name="TotalLength">Total length of the bars in metres</param>
/// <param name="Element">The rebar set</param>
/// <param name="BarTypeName">Bar type name (untrusted)</param>
/// <param name="Quantity">Number of bars</param>
[Description("A rebar set with its host, bar type, count, spacing and total length.")]
public sealed record RebarInfo(
    ElementRef Element,
    ElementRef? Host,
    ElementRef? BarType,
    ModelText BarTypeName,
    int Quantity,
    string Layout,
    double? Spacing,
    double TotalLength);

/// <summary>Values of the <c>operation</c> argument of <c>structural_loads</c>.</summary>
public static class LoadOperations
{
    /// <summary>Creates a point load.</summary>
    public const string CreatePoint = "create_point";

    /// <summary>Creates a line load.</summary>
    public const string CreateLine = "create_line";

    /// <summary>Creates an area load.</summary>
    public const string CreateArea = "create_area";

    /// <summary>Sets the force and moment vectors of existing loads.</summary>
    public const string Set = "set";

    /// <summary>Creates a load case.</summary>
    public const string CreateLoadCase = "create_load_case";

    /// <summary>Creates a load combination.</summary>
    public const string CreateLoadCombination = "create_load_combination";

    /// <summary>Replaces the components, type or state of a load combination.</summary>
    public const string SetLoadCombination = "set_load_combination";
}

/// <summary>Values of the <c>combinationType</c> argument of <c>structural_loads</c>.</summary>
public static class LoadCombinationTypes
{
    /// <summary>Sum of the weighted components.</summary>
    public const string Combination = "combination";

    /// <summary>Envelope of the components.</summary>
    public const string Envelope = "envelope";
}

/// <summary>Values of the <c>state</c> argument of <c>structural_loads</c>.</summary>
public static class LoadCombinationStates
{
    /// <summary>Ultimate.</summary>
    public const string Ultimate = "ultimate";

    /// <summary>Serviceability.</summary>
    public const string Serviceability = "serviceability";

    /// <summary>Serviceability, rare.</summary>
    public const string ServiceabilityRare = "serviceability_rare";

    /// <summary>Serviceability, frequent.</summary>
    public const string ServiceabilityFrequent = "serviceability_frequent";

    /// <summary>Serviceability, quasi-permanent.</summary>
    public const string ServiceabilityQuasiPermanent = "serviceability_quasi_permanent";

    /// <summary>Accidental.</summary>
    public const string Accidental = "accidental";

    /// <summary>Special.</summary>
    public const string Special = "special";
}

/// <summary>One weighted load case or combination of a load combination.</summary>
public sealed record LoadComponentInput
{
    /// <summary>Gets the id.</summary>
    [Description("64-bit ElementId of a load case or of another load combination (from list_structural_loads).")]
    public required long Id { get; init; }

    /// <summary>Gets the factor.</summary>
    [Description("Factor applied to it, for example 1.35.")]
    public required double Factor { get; init; }
}

/// <summary>Values of the <c>category</c> argument of <c>structural_loads</c>.</summary>
public static class LoadCaseCategories
{
    /// <summary>Dead loads.</summary>
    public const string Dead = "dead";

    /// <summary>Live loads.</summary>
    public const string Live = "live";

    /// <summary>Roof live loads.</summary>
    public const string RoofLive = "roof_live";

    /// <summary>Snow loads.</summary>
    public const string Snow = "snow";

    /// <summary>Wind loads.</summary>
    public const string Wind = "wind";

    /// <summary>Seismic loads.</summary>
    public const string Seismic = "seismic";

    /// <summary>Temperature loads.</summary>
    public const string Temperature = "temperature";

    /// <summary>Accidental loads.</summary>
    public const string Accidental = "accidental";
}

/// <summary>Arguments of <c>list_structural_loads</c>.</summary>
public sealed record ListStructuralLoadsRequest : PagedDocumentRequest;

/// <summary>Arguments of <c>structural_loads</c>.</summary>
public sealed record StructuralLoadsRequest : WriteRequest
{
    /// <summary>Gets the operation.</summary>
    [Description("'create_point', 'create_line', 'create_area' a load on 'hostId'; 'set' new 'force'/'moment' on loads 'ids'; 'create_load_case' named 'name' with 'natureId' and 'category'; 'create_load_combination' and 'set_load_combination' (see 'components').")]
    [AllowedStringValues(
        LoadOperations.CreatePoint,
        LoadOperations.CreateLine,
        LoadOperations.CreateArea,
        LoadOperations.Set,
        LoadOperations.CreateLoadCase,
        LoadOperations.CreateLoadCombination,
        LoadOperations.SetLoadCombination)]
    public required string Operation { get; init; }

    /// <summary>Gets the host id.</summary>
    [Description("create_*: 64-bit ElementId of the host, an analytical member or panel or the structural element (beam, column, wall, floor) that owns it. Loads are always hosted: Revit has no free loads.")]
    public long? HostId { get; init; }

    /// <summary>Gets the load case id.</summary>
    [Description("create_*: 64-bit ElementId of the load case (from list_structural_loads). Omit for the default one of Revit.")]
    public long? LoadCaseId { get; init; }

    /// <summary>Gets the ids.</summary>
    [Description("set: 1-200 loads (from list_structural_loads) to change.")]
    [ItemCount(1, 200)]
    public IReadOnlyList<long>? Ids { get; init; }

    /// <summary>Gets the force.</summary>
    [Description("Force vector [fx, fy, fz] in the project axes: kN for point loads, kN/m for line loads, kN/m2 for area loads. create_*: needs a force or a moment.")]
    public IReadOnlyList<double>? Force { get; init; }

    /// <summary>Gets the moment.</summary>
    [Description("Moment vector [mx, my, mz]: kN.m for point loads, kN.m/m for line loads. Not for area loads.")]
    public IReadOnlyList<double>? Moment { get; init; }

    /// <summary>Gets the point.</summary>
    [Description("create_point: [x, y, z] in metres on the host (x, y project coordinates, z elevation relative to the project base point). Default: the middle of the member or the centre of the panel.")]
    public IReadOnlyList<double>? Point { get; init; }

    /// <summary>Gets the start point.</summary>
    [Description("create_line: start [x, y, z] in metres of the loaded segment on a member. Pass 'start' and 'end', or neither for the whole member.")]
    public IReadOnlyList<double>? Start { get; init; }

    /// <summary>Gets the end point.</summary>
    [Description("create_line: end [x, y, z] in metres of the loaded segment on a member.")]
    public IReadOnlyList<double>? End { get; init; }

    /// <summary>Gets the name.</summary>
    [Description("create_load_case, create_load_combination: unique name. Aliases are restored.")]
    [ModelTextInput]
    public string? Name { get; init; }

    /// <summary>Gets the nature id.</summary>
    [Description("create_load_case: 64-bit ElementId of the load nature (from list_structural_loads).")]
    public long? NatureId { get; init; }

    /// <summary>Gets the category.</summary>
    [Description("create_load_case: category of the case.")]
    [AllowedStringValues(
        LoadCaseCategories.Dead,
        LoadCaseCategories.Live,
        LoadCaseCategories.RoofLive,
        LoadCaseCategories.Snow,
        LoadCaseCategories.Wind,
        LoadCaseCategories.Seismic,
        LoadCaseCategories.Temperature,
        LoadCaseCategories.Accidental)]
    public string? Category { get; init; }

    /// <summary>Gets the combination id.</summary>
    [Description("set_load_combination: the combination to change (from list_structural_loads).")]
    public long? CombinationId { get; init; }

    /// <summary>Gets the components.</summary>
    [Description("create/set_load_combination: 1-50 weighted load cases or combinations; set replaces them all.")]
    [ItemCount(1, 50)]
    public IReadOnlyList<LoadComponentInput>? Components { get; init; }

    /// <summary>Gets the combination type.</summary>
    [Description("create/set_load_combination: default 'combination'.")]
    [AllowedStringValues(LoadCombinationTypes.Combination, LoadCombinationTypes.Envelope)]
    public string? CombinationType { get; init; }

    /// <summary>Gets the combination state.</summary>
    [Description("create/set_load_combination: default 'ultimate'.")]
    [AllowedStringValues(
        LoadCombinationStates.Ultimate,
        LoadCombinationStates.Serviceability,
        LoadCombinationStates.ServiceabilityRare,
        LoadCombinationStates.ServiceabilityFrequent,
        LoadCombinationStates.ServiceabilityQuasiPermanent,
        LoadCombinationStates.Accidental,
        LoadCombinationStates.Special)]
    public string? State { get; init; }
}

/// <summary>A structural load.</summary>
/// <param name="Host">The analytical element that hosts it, or null</param>
/// <param name="LoadCase">Its load case, or null</param>
/// <param name="Moment">Moment vector in kN.m or kN.m/m, or null for area loads</param>
/// <param name="Point">Position [x, y, z] in metres of a point load, else null</param>
/// <param name="Element">The load</param>
/// <param name="Kind">'point', 'line' or 'area'</param>
/// <param name="LoadCaseName">Load case name (untrusted)</param>
/// <param name="Force">Force vector (first reference point for line and area loads) in kN</param>
[Description("A point, line or area load.")]
public sealed record LoadInfo(
    ElementRef Element,
    string Kind,
    ElementRef? Host,
    ElementRef? LoadCase,
    ModelText LoadCaseName,
    IReadOnlyList<double> Force,
    IReadOnlyList<double>? Moment,
    IReadOnlyList<double>? Point);

/// <summary>A load nature.</summary>
[Description("A load nature (dead, live...).")]
public sealed record LoadNatureInfo(ElementRef Element, ModelText Name);

/// <summary>A load case.</summary>
/// <param name="Nature">Its nature, or null</param>
/// <param name="Element">The load case</param>
/// <param name="Name">Case name (untrusted)</param>
/// <param name="Number">Unique case number</param>
/// <param name="NatureName">Nature name (untrusted)</param>
[Description("A load case.")]
public sealed record LoadCaseInfo(ElementRef Element, ModelText Name, int Number, ElementRef? Nature, ModelText NatureName);

/// <summary>A weighted component of a load combination.</summary>
[Description("A load case or combination with its factor.")]
public sealed record LoadComponentInfo(ElementRef Source, double Factor);

/// <summary>A load combination.</summary>
/// <param name="Element">The combination</param>
/// <param name="Name">Name (untrusted)</param>
/// <param name="Type">'Combination' or 'Envelope'</param>
/// <param name="State">State of the combination</param>
/// <param name="Components">Number of components</param>
/// <param name="Factors">The components with their factors; only after create or set</param>
[Description("A load combination.")]
public sealed record LoadCombinationInfo(ElementRef Element, ModelText Name, string Type, string State, int Components, IReadOnlyList<LoadComponentInfo>? Factors = null);

/// <summary>Result of <c>structural_loads</c> and <c>list_structural_loads</c>.</summary>
/// <param name="Truncated">True when the load cases, natures or combinations were cut to 500 entries</param>
/// <param name="NextCursor">list_structural_loads: cursor of the next page of loads; null on the last page</param>
/// <param name="Operation">Operation done ('list' for list_structural_loads)</param>
/// <param name="Loads">Loads listed (one page), created or changed (up to 500)</param>
/// <param name="LoadCases">Load cases (list, create_load_case)</param>
/// <param name="Natures">Load natures (list)</param>
/// <param name="Combinations">Load combinations (list)</param>
/// <param name="TotalLoads">list_structural_loads: number of loads in the model, across all pages</param>
[Description("Result of structural_loads and list_structural_loads.")]
public sealed record StructuralLoadsResult(
    string Operation,
    IReadOnlyList<LoadInfo> Loads,
    IReadOnlyList<LoadCaseInfo> LoadCases,
    IReadOnlyList<LoadNatureInfo> Natures,
    IReadOnlyList<LoadCombinationInfo> Combinations,
    bool Truncated,
    string? NextCursor = null,
    int? TotalLoads = null);

/// <summary>Arguments of <c>analyze_structural_connections</c>.</summary>
public sealed record AnalyzeStructuralConnectionsRequest : PagedDocumentRequest
{
    /// <summary>Gets the level id.</summary>
    [Description("Only the elements of this level (64-bit ElementId from list_levels): columns by base level, beams and braces by reference level.")]
    public long? LevelId { get; init; }

    /// <summary>Gets the kinds.</summary>
    [Description("Kinds to analyze: 'column', 'beam', 'brace'. Default all three.")]
    public IReadOnlyList<string>? Kinds { get; init; }

    /// <summary>Gets a value indicating whether only elements with an issue are returned.</summary>
    [Description("When true, only elements with an issue (no foundation, unsupported end) are returned. Default false.")]
    public bool? OnlyIssues { get; init; }

    /// <summary>Gets the tolerance.</summary>
    [Description("Distance in metres under which an element counts as touching an end point. Default 0.05.")]
    public double? Tolerance { get; init; }
}

/// <summary>One end of a column, beam or brace.</summary>
[Description("The elements joined to, or touching, one end of a structural element.")]
public sealed record ConnectionEnd(IReadOnlyList<ElementRef> Joined, IReadOnlyList<ElementRef> Supports, bool Supported);

/// <summary>Connection analysis of one structural element.</summary>
/// <param name="Foundation">Columns: the foundation below the base, or null</param>
/// <param name="Element">The element</param>
/// <param name="Kind">'column', 'beam' or 'brace'</param>
/// <param name="TypeName">Type name (untrusted)</param>
/// <param name="Start">Start of a beam or brace, base of a column</param>
/// <param name="End">End of a beam or brace, top of a column</param>
/// <param name="Issues">Issues: 'no_foundation', 'start_unsupported', 'end_unsupported'</param>
[Description("Joined and supporting elements at each end of a column, beam or brace, with its issues.")]
public sealed record StructuralConnectionInfo(
    ElementRef Element,
    string Kind,
    ModelText TypeName,
    ConnectionEnd Start,
    ConnectionEnd End,
    ElementRef? Foundation,
    IReadOnlyList<string> Issues);

/// <summary>Arguments of <c>create_line_based</c>.</summary>
public sealed record CreateLineBasedRequest : WriteRequest
{
    /// <summary>Gets the type id.</summary>
    [Description("64-bit ElementId of a family type of a line-based family (lintel, gutter, railing support...): a family placed along a line. Other families are refused.")]
    public required long TypeId { get; init; }

    /// <summary>Gets the points.</summary>
    [Description("2-51 points [x, y] in metres in project coordinates: one instance per consecutive pair.")]
    public required IReadOnlyList<PlanPoint> Points { get; init; }

    /// <summary>Gets the level id.</summary>
    [Description("64-bit ElementId of the level (from list_levels).")]
    public required long LevelId { get; init; }

    /// <summary>Gets the elevation.</summary>
    [Description("Elevation of the line above the level in metres (negative is below). Default 0.")]
    public double? Elevation { get; init; }
}

/// <summary>Result of <c>create_line_based</c>.</summary>
/// <param name="TotalLength">Total length in metres</param>
/// <param name="Type">The family type</param>
/// <param name="TypeName">Type name (untrusted)</param>
/// <param name="Instances">Instances created</param>
[Description("Line-based instances created by create_line_based.")]
public sealed record CreateLineBasedResult(ElementRef Type, ModelText TypeName, IReadOnlyList<ElementRef> Instances, double TotalLength);

/// <summary>Values of the <c>shape</c> argument of <c>create_direct_shape</c>.</summary>
public static class DirectShapeKinds
{
    /// <summary>Box from two opposite corners.</summary>
    public const string Box = "box";

    /// <summary>Extrusion of a polygon.</summary>
    public const string Extrusion = "extrusion";

    /// <summary>Triangle mesh (vertices and triangles).</summary>
    public const string Mesh = "mesh";

    /// <summary>Largest number of triangles of a mesh.</summary>
    public const int MaxTriangles = 20000;
}

/// <summary>Arguments of <c>create_direct_shape</c>.</summary>
public sealed record CreateDirectShapeRequest : WriteRequest
{
    /// <summary>Gets the shape.</summary>
    [Description("'box': 'points' are two opposite corners; 'extrusion': 'points' are the 3 to 100 vertices of a simple closed polygon, extruded upward by 'height'; 'mesh': 'vertices' and 'triangles' (at most 20000), a solid when the mesh is closed.")]
    [AllowedStringValues(DirectShapeKinds.Box, DirectShapeKinds.Extrusion, DirectShapeKinds.Mesh)]
    public required string Shape { get; init; }

    /// <summary>Gets the points.</summary>
    [Description("Box and extrusion: plan points [x, y] in metres in project coordinates.")]
    public IReadOnlyList<PlanPoint>? Points { get; init; }

    /// <summary>Gets the height.</summary>
    [Description("Box and extrusion: height of the shape in metres, strictly positive.")]
    public double? Height { get; init; }

    /// <summary>Gets the level id.</summary>
    [Description("Box and extrusion: 64-bit ElementId of the level where the shape starts (from list_levels).")]
    public long? LevelId { get; init; }

    /// <summary>Gets the mesh vertices.</summary>
    [Description("Mesh only: vertices [x, y, z] in metres in project coordinates (3 to 60000).")]
    public IReadOnlyList<IReadOnlyList<double>>? Vertices { get; init; }

    /// <summary>Gets the mesh triangles.</summary>
    [Description("Mesh only: triangles as three zero-based indices into 'vertices' [i, j, k], counter-clockwise seen from outside (1 to 20000).")]
    public IReadOnlyList<IReadOnlyList<int>>? Triangles { get; init; }

    /// <summary>Gets the offset.</summary>
    [Description("Box and extrusion: elevation of the base above the level in metres (negative is below). Default 0.")]
    public double? Offset { get; init; }

    /// <summary>Gets the category.</summary>
    [Description("Built-in category of the shape, for example 'OST_GenericModel' (default), 'OST_StructuralFoundation', 'OST_Furniture'. Refused if Revit does not allow it for a DirectShape.")]
    public string? Category { get; init; }

    /// <summary>Gets the name.</summary>
    [Description("Optional name of the shape. Aliases are restored.")]
    [ModelTextInput]
    public string? Name { get; init; }
}

/// <summary>Result of <c>create_direct_shape</c>.</summary>
/// <param name="Name">Name given, or null (untrusted)</param>
/// <param name="Volume">Volume in cubic metres (0 for an open mesh)</param>
/// <param name="Triangles">Number of triangles of a mesh, or null</param>
/// <param name="Element">The DirectShape</param>
/// <param name="Category">Built-in category id</param>
/// <param name="Shape">Shape kind that was built</param>
/// <param name="IsSolid">True when the geometry is a solid</param>
[Description("DirectShape created by create_direct_shape.")]
public sealed record CreateDirectShapeResult(ElementRef Element, string Category, ModelText? Name, double Volume, string Shape = DirectShapeKinds.Extrusion, int? Triangles = null, bool IsSolid = true);

/// <summary>
/// Descriptors of the structural element tools (foundations, rebar, loads, connections, line-based elements, DirectShape).
/// </summary>
public static class StructuralElementTools
{
    /// <summary>MCP name of <c>create_foundation</c>.</summary>
    public const string CreateFoundationName = "create_foundation";

    /// <summary>MCP name of <c>create_rebar</c>.</summary>
    public const string CreateRebarName = "create_rebar";

    /// <summary>MCP name of <c>list_rebar</c>.</summary>
    public const string ListRebarName = "list_rebar";

    /// <summary>MCP name of <c>list_structural_loads</c>.</summary>
    public const string ListStructuralLoadsName = "list_structural_loads";

    /// <summary>MCP name of <c>structural_loads</c>.</summary>
    public const string StructuralLoadsName = "structural_loads";

    /// <summary>MCP name of <c>analyze_structural_connections</c>.</summary>
    public const string AnalyzeConnectionsName = "analyze_structural_connections";

    /// <summary>MCP name of <c>create_line_based</c>.</summary>
    public const string CreateLineBasedName = "create_line_based";

    /// <summary>MCP name of <c>create_direct_shape</c>.</summary>
    public const string CreateDirectShapeName = "create_direct_shape";

    private const string WriteHelp = DescriptionText.WriteTail + " " + DescriptionText.NamesAreData;

    /// <summary>Gets the descriptor of <c>create_foundation</c>.</summary>
    public static ToolDescriptor CreateFoundation { get; } = new(
        name: CreateFoundationName,
        version: 1,
        toolset: Toolsets.Structure,
        risk: RiskLevel.Write,
        title: "Create foundations",
        description:
            "Creates foundations: kind 'isolated' places one footing (structural foundation family type) at the base of each given column or at " +
            "given points of a level; kind 'wall' adds a continuous footing (wall foundation type) under each given wall. Lengths in metres, " +
            "project coordinates. Default type: the first of the model. Refuses slanted columns and families that are not footings. " +
            WriteHelp,
        requestType: typeof(CreateFoundationRequest),
        resultType: typeof(WriteResult<CreateFoundationResult>),
        modelFields: WriteModelFields.With(new ModelField("data.data.typeName", DataClass.Technical)),
        typicalResponseSize: "about 150 bytes per foundation");

    /// <summary>Gets the descriptor of <c>create_rebar</c>.</summary>
    public static ToolDescriptor CreateRebar { get; } = new(
        name: CreateRebarName,
        version: 1,
        toolset: Toolsets.Structure,
        risk: RiskLevel.Write,
        title: "Create rebar",
        description:
            "Creates reinforcement in a concrete host that accepts rebar: kind 'set' makes straight bars between two points, repeated along a " +
            "direction by spacing and count or width; kind 'stirrups' makes rectangular stirrups around the section of a beam or column, " +
            "repeated along its axis by spacing, with a cover; kind 'shape' places a bar of a shape of the project. Points [x, y, z] in metres. Refuses hosts that cannot hold rebar and models " +
            "without bar types. Returns the set with its count, spacing and total length. " + WriteHelp,
        requestType: typeof(CreateRebarRequest),
        resultType: typeof(WriteResult<CreateRebarResult>),
        modelFields: WriteModelFields.With(new ModelField("data.data.barTypeName", DataClass.Technical)),
        typicalResponseSize: "about 500 bytes");

    /// <summary>Gets the descriptor of <c>list_rebar</c>.</summary>
    public static ToolDescriptor ListRebar { get; } = new(
        name: ListRebarName,
        version: 1,
        toolset: Toolsets.Structure,
        risk: RiskLevel.Read,
        title: "List rebar",
        description:
            "Lists rebar sets of the model, of given hosts or visible in a view: host, bar type, number of bars, layout rule, spacing in metres " +
            "and total length in metres. Paginated: 100 per page by default, 500 maximum. " + DescriptionText.ReadOnly + " " +
            DescriptionText.NamesAreData,
        requestType: typeof(ListRebarRequest),
        resultType: typeof(Page<RebarInfo>),
        modelFields: [new("document.title", DataClass.FilePath), new("data.items[].barTypeName", DataClass.Technical)],
        typicalResponseSize: "about 200 bytes per set");

    /// <summary>Gets the descriptor of <c>list_structural_loads</c>.</summary>
    public static ToolDescriptor ListStructuralLoads { get; } = new(
        name: ListStructuralLoadsName,
        version: 1,
        toolset: Toolsets.Structure,
        risk: RiskLevel.Read,
        title: "List structural loads",
        description:
            "Lists point, line and area loads (host, load case, force and moment vectors in kN, kN/m or kN/m2 and kN.m or kN.m/m, project axes), " +
            "load cases, load natures and load combinations. Loads are paged ('limit', 'nextCursor'); the load cases, natures and combinations (up to 500 of each) come with the first page only. " + DescriptionText.ReadOnly + " " +
            DescriptionText.NamesAreData,
        requestType: typeof(ListStructuralLoadsRequest),
        resultType: typeof(StructuralLoadsResult),
        modelFields:
        [
            new("document.title", DataClass.FilePath),
            new("data.loads[].loadCaseName", DataClass.Technical),
            new("data.loadCases[].name", DataClass.Technical),
            new("data.loadCases[].natureName", DataClass.Technical),
            new("data.natures[].name", DataClass.Technical),
            new("data.combinations[].name", DataClass.Technical),
        ],
        typicalResponseSize: "about 250 bytes per load");

    /// <summary>Gets the descriptor of <c>structural_loads</c>.</summary>
    public static ToolDescriptor StructuralLoads { get; } = new(
        name: StructuralLoadsName,
        version: 1,
        toolset: Toolsets.Structure,
        risk: RiskLevel.Write,
        title: "Structural loads",
        description:
            "Creates a point, line or area load on a host analytical element or its structural element, changes force and moment vectors of loads ('set'), creates a load case, or creates and edits load combinations. Forces in kN, " +
            "kN/m or kN/m2, moments in kN.m or kN.m/m, project axes. Loads are always hosted. Create is undone by deleting, sets by restoring. " +
            WriteHelp,
        requestType: typeof(StructuralLoadsRequest),
        resultType: typeof(WriteResult<StructuralLoadsResult>),
        modelFields: WriteModelFields.With(
            new ModelField("data.data.loads[].loadCaseName", DataClass.Technical),
            new ModelField("data.data.loadCases[].name", DataClass.Technical),
            new ModelField("data.data.loadCases[].natureName", DataClass.Technical),
            new ModelField("data.data.natures[].name", DataClass.Technical),
            new ModelField("data.data.combinations[].name", DataClass.Technical)),
        typicalResponseSize: "about 250 bytes per load");

    /// <summary>Gets the descriptor of <c>analyze_structural_connections</c>.</summary>
    public static ToolDescriptor AnalyzeConnections { get; } = new(
        name: AnalyzeConnectionsName,
        version: 1,
        toolset: Toolsets.Structure,
        risk: RiskLevel.Read,
        title: "Analyze structural connections",
        description:
            "Analyzes columns, beams and braces: for each, the elements joined and touching at each end, the foundation below a column, and issues " +
            "(column without foundation, beam or brace end not supported). Filters by level and kind; 'onlyIssues' keeps the elements with an issue. " +
            "Paginated: 100 per page by default, 500 maximum. Read-only. " + DescriptionText.NamesAreData,
        requestType: typeof(AnalyzeStructuralConnectionsRequest),
        resultType: typeof(Page<StructuralConnectionInfo>),
        modelFields: [new("document.title", DataClass.FilePath), new("data.items[].typeName", DataClass.Technical)],
        typicalResponseSize: "about 400 bytes per element");

    /// <summary>Gets the descriptor of <c>create_line_based</c>.</summary>
    public static ToolDescriptor CreateLineBased { get; } = new(
        name: CreateLineBasedName,
        version: 1,
        toolset: Toolsets.Architecture,
        risk: RiskLevel.Write,
        title: "Create line-based instances",
        description:
            "Places line-based family instances (lintels, gutters, brackets...) along a polyline: one instance per consecutive pair of points " +
            "[x, y] in metres, at an elevation above a level. Refuses families that are not line-based (use place_instance). Returns the " +
            "instances and the total length. " + WriteHelp,
        requestType: typeof(CreateLineBasedRequest),
        resultType: typeof(WriteResult<CreateLineBasedResult>),
        modelFields: WriteModelFields.With(new ModelField("data.data.typeName", DataClass.Technical)),
        typicalResponseSize: "about 300 bytes");

    /// <summary>Gets the descriptor of <c>create_direct_shape</c>.</summary>
    public static ToolDescriptor CreateDirectShape { get; } = new(
        name: CreateDirectShapeName,
        version: 1,
        toolset: Toolsets.Architecture,
        risk: RiskLevel.Write,
        title: "Create DirectShape",
        description:
            "Creates a DirectShape (fixed geometry, no family) in a built-in category chosen by the caller: a box from two opposite corners, " +
            "the extrusion of a closed polygon (points + height, upward from a level) or a triangle mesh ('vertices' [x, y, z] and " +
            "'triangles' of indices, at most 20000, a solid when closed). Lengths in metres, project coordinates. Useful for volumes, " +
            "placeholders, context and imported shapes. Refuses categories Revit does not allow and invalid meshes. Returns the element, " +
            "its volume in cubic metres and whether it is a solid. " + WriteHelp,
        requestType: typeof(CreateDirectShapeRequest),
        resultType: typeof(WriteResult<CreateDirectShapeResult>),
        modelFields: WriteModelFields.With(new ModelField("data.data.name", DataClass.Technical)),
        typicalResponseSize: "about 300 bytes");
}
