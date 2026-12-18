// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using System.ComponentModel;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Requests;

namespace BIMproxy.Contracts.Tools.Mep;

/// <summary>Domains of MEP systems.</summary>
public static class MepDomains
{
    /// <summary>Ducts (HVAC).</summary>
    public const string Duct = "duct";

    /// <summary>Pipes (piping).</summary>
    public const string Piping = "piping";

    /// <summary>Electrical circuits.</summary>
    public const string Electrical = "electrical";
}

/// <summary>Checks of <c>find_mep_issues</c>.</summary>
public static class MepIssueKinds
{
    /// <summary>A curve or fitting end that is not connected.</summary>
    public const string OpenConnector = "open_connector";

    /// <summary>An element that belongs to no system.</summary>
    public const string Unassigned = "unassigned";

    /// <summary>Two connected elements that belong to different systems.</summary>
    public const string SystemMismatch = "system_mismatch";
}

/// <summary>Arguments of <c>list_mep_systems</c>.</summary>
public sealed record ListMepSystemsRequest : PagedDocumentRequest
{
    /// <summary>Gets the domain filter.</summary>
    [Description("Optional filter: 'duct', 'piping' or 'electrical'.")]
    [AllowedStringValues(MepDomains.Duct, MepDomains.Piping, MepDomains.Electrical)]
    public string? Domain { get; init; }

    /// <summary>Gets the curve type whose routing preferences are returned.</summary>
    [Description("64-bit ElementId of a duct or pipe type: returns its routing rules.")]
    public long? RoutingTypeId { get; init; }
}

/// <summary>An MEP system (duct system, piping system or electrical circuit).</summary>
/// <param name="SystemType">The system type, or null (electrical circuits have none)</param>
/// <param name="SystemTypeName">System type name (untrusted), or null</param>
/// <param name="IsWellConnected">Whether the system is well connected, or null when not known</param>
/// <param name="FlowM3PerHour">Flow in cubic metres per hour when Revit holds one, or null</param>
/// <param name="StaticPressurePa">Static pressure in pascals when Revit holds one, or null</param>
/// <param name="BaseEquipment">The base equipment, or null</param>
/// <param name="PanelName">Electrical: panel name (untrusted), or null</param>
/// <param name="CircuitNumber">Electrical: circuit number (untrusted), or null</param>
/// <param name="ApparentLoadVa">Electrical: apparent load in volt-amperes, or null</param>
/// <param name="System">The system element</param>
/// <param name="Name">System name (untrusted)</param>
/// <param name="Domain">'duct', 'piping' or 'electrical'</param>
/// <param name="Classification">System classification</param>
/// <param name="ElementCount">Number of elements of the system</param>
[Description("An MEP system with its element count.")]
public sealed record MepSystemInfo(
    ElementRef System,
    ModelText Name,
    string Domain,
    ElementRef? SystemType,
    ModelText? SystemTypeName,
    string Classification,
    int ElementCount,
    bool? IsWellConnected,
    double? FlowM3PerHour,
    double? StaticPressurePa,
    ElementRef? BaseEquipment,
    ModelText? PanelName,
    ModelText? CircuitNumber,
    double? ApparentLoadVa);

/// <summary>Totals of the systems of one classification.</summary>
[Description("Systems and elements of one classification.")]
public sealed record MepClassificationTotal(string Domain, string Classification, int Systems, int Elements);

/// <summary>A system type or a curve type usable by the creation tools.</summary>
/// <param name="Shape">Curve types: 'rectangular', 'round' or 'oval' when known, else null</param>
/// <param name="Classification">System types: the classification, else null</param>
/// <param name="Type">The type element</param>
/// <param name="Name">Type name (untrusted)</param>
/// <param name="Kind">'duct', 'pipe', 'cable_tray', 'conduit', 'flex_duct', 'flex_pipe', 'duct_insulation', 'pipe_insulation', 'duct_lining', 'wire', 'zone' or a system kind</param>
[Description("An MEP type: system type or curve type.")]
public sealed record MepTypeInfo(ElementRef Type, ModelText Name, string Kind, string? Shape, string? Classification);

/// <summary>One rule of the routing preferences of a duct or pipe type.</summary>
/// <param name="Group">Rule group ('elbows', 'segments'...)</param>
/// <param name="Index">Index of the rule in its group (the first applicable rule wins)</param>
/// <param name="Part">The fitting type or pipe segment, or null when none</param>
/// <param name="PartName">Its name (untrusted), or null</param>
/// <param name="Description">Description of the rule (untrusted)</param>
/// <param name="MinSizeM">Smallest size in metres, or null for no lower bound</param>
/// <param name="MaxSizeM">Largest size in metres, or null for no upper bound</param>
[Description("A routing preference rule.")]
public sealed record MepRoutingRule(string Group, int Index, ElementRef? Part, ModelText? PartName, ModelText Description, double? MinSizeM, double? MaxSizeM);

/// <summary>A button of a fabrication service.</summary>
/// <param name="Palette">Palette index</param>
/// <param name="Index">Button index in the palette</param>
/// <param name="Name">Button name (untrusted)</param>
/// <param name="Conditions">Number of conditions</param>
/// <param name="IsStraight">Whether the button makes straight parts</param>
[Description("A fabrication service button.")]
public sealed record FabricationButtonInfo(int Palette, int Index, ModelText Name, int Conditions, bool IsStraight);

/// <summary>A loaded fabrication service.</summary>
/// <param name="ServiceId">Service id</param>
/// <param name="Name">Service name (untrusted)</param>
/// <param name="Buttons">Its buttons (at most 100)</param>
[Description("A loaded fabrication service.")]
public sealed record FabricationServiceInfo(int ServiceId, ModelText Name, IReadOnlyList<FabricationButtonInfo> Buttons);

/// <summary>Result of <c>list_mep_systems</c>.</summary>
/// <param name="NextCursor">Cursor of the next page, or null</param>
/// <param name="Items">Systems of this page</param>
/// <param name="TotalCount">Total number of systems</param>
/// <param name="ByClassification">Totals by classification over all systems</param>
/// <param name="SystemTypes">Mechanical and piping system types (always returned in full)</param>
/// <param name="CurveTypes">Duct, pipe, cable tray, conduit, flex, insulation, lining, wire and zone types</param>
/// <param name="RoutingRules">With 'routingTypeId': the routing preference rules of that type, else null</param>
/// <param name="FabricationServices">Fabrication services loaded in the model (empty without a fabrication configuration)</param>
[Description("MEP systems, classifications and types.")]
public sealed record ListMepSystemsResult(
    IReadOnlyList<MepSystemInfo> Items,
    int TotalCount,
    string? NextCursor,
    IReadOnlyList<MepClassificationTotal> ByClassification,
    IReadOnlyList<MepTypeInfo> SystemTypes,
    IReadOnlyList<MepTypeInfo> CurveTypes,
    IReadOnlyList<MepRoutingRule>? RoutingRules,
    IReadOnlyList<FabricationServiceInfo> FabricationServices);

/// <summary>Arguments of <c>analyze_mep_network</c>.</summary>
public sealed record AnalyzeMepNetworkRequest : PagedDocumentRequest
{
    /// <summary>Gets the system.</summary>
    [Description("64-bit ElementId of a system (from list_mep_systems). Give this or 'elementId'.")]
    public long? SystemId { get; init; }

    /// <summary>Gets the start element.</summary>
    [Description("64-bit ElementId of an MEP element: the network connected to it is walked. Give this or 'systemId'.")]
    public long? ElementId { get; init; }

    /// <summary>Gets the cap.</summary>
    [Description("Maximum number of elements walked, 1 to 5000. Default 2000. The result says when the walk was cut.")]
    public int? MaxElements { get; init; }
}

/// <summary>One element of a network.</summary>
/// <param name="Size">Size text in metres: 'd0.2' (diameter) or '0.4x0.2' (width x height), or null</param>
/// <param name="LengthM">Length in metres for curves, or null</param>
/// <param name="Element">The element</param>
/// <param name="Category">Built-in category (for example OST_DuctCurves)</param>
/// <param name="Role">'curve', 'fitting', 'equipment' or 'other'</param>
/// <param name="OpenConnectors">Number of connectors that are not connected</param>
/// <param name="ConnectedTo">Ids of the connected elements</param>
[Description("An element of an MEP network with its neighbours.")]
public sealed record MepNode(
    ElementRef Element,
    string Category,
    string Role,
    string? Size,
    double? LengthM,
    int OpenConnectors,
    IReadOnlyList<long> ConnectedTo);

/// <summary>An open end of a network.</summary>
/// <param name="Position">Position [x, y, z] in metres, project coordinates</param>
/// <param name="Size">Size text, or null</param>
/// <param name="Element">The element</param>
/// <param name="ConnectorId">The connector id</param>
[Description("A connector that is not connected.")]
public sealed record MepOpenEnd(ElementRef Element, int ConnectorId, IReadOnlyList<double> Position, string? Size);

/// <summary>Length of the curves of one size.</summary>
/// <param name="LengthM">Total length in metres</param>
/// <param name="Size">Size text</param>
/// <param name="Count">Number of curves</param>
[Description("Curves of one size.")]
public sealed record MepSizeTotal(string Size, int Count, double LengthM);

/// <summary>Result of <c>analyze_mep_network</c>.</summary>
/// <param name="NextCursor">Cursor of the next page, or null</param>
/// <param name="EdgeCount">Number of connections between nodes</param>
/// <param name="OpenEnds">The first 100 open ends</param>
/// <param name="TotalLengthM">Total length of the curves in metres</param>
/// <param name="Items">Nodes of this page</param>
/// <param name="TotalCount">Number of nodes walked</param>
/// <param name="OpenEndCount">Number of connectors that are not connected, over the whole walk</param>
/// <param name="LengthBySize">Curves grouped by size</param>
/// <param name="Truncated">True when the walk stopped at 'maxElements'</param>
[Description("Graph summary of an MEP network.")]
public sealed record AnalyzeMepNetworkResult(
    IReadOnlyList<MepNode> Items,
    int TotalCount,
    string? NextCursor,
    int EdgeCount,
    int OpenEndCount,
    IReadOnlyList<MepOpenEnd> OpenEnds,
    double TotalLengthM,
    IReadOnlyList<MepSizeTotal> LengthBySize,
    bool Truncated);

/// <summary>Arguments of <c>find_mep_issues</c>.</summary>
public sealed record FindMepIssuesRequest : PagedDocumentRequest
{
    /// <summary>Gets the view.</summary>
    [Description("Optional 64-bit ElementId of a view: only the elements visible in it. Not with 'levelId'.")]
    public long? ViewId { get; init; }

    /// <summary>Gets the level.</summary>
    [Description("Optional 64-bit ElementId of a level: only the elements of that level. Not with 'viewId'.")]
    public long? LevelId { get; init; }

    /// <summary>Gets the checks.</summary>
    [Description("Checks to run: 'open_connector', 'unassigned', 'system_mismatch'. Default all three.")]
    public IReadOnlyList<string>? Checks { get; init; }
}

/// <summary>An MEP issue.</summary>
/// <param name="ConnectorId">The connector id, or null</param>
/// <param name="Position">Position [x, y, z] in metres, or null</param>
/// <param name="Other">The other element of a mismatch, or null</param>
/// <param name="Kind">'open_connector', 'unassigned' or 'system_mismatch'</param>
/// <param name="Element">The element</param>
/// <param name="Category">Built-in category</param>
/// <param name="Detail">Short fixed description</param>
[Description("An MEP issue.")]
public sealed record MepIssue(
    string Kind,
    ElementRef Element,
    string Category,
    int? ConnectorId,
    IReadOnlyList<double>? Position,
    ElementRef? Other,
    string Detail);

/// <summary>Issue count of one kind.</summary>
[Description("Number of issues of one kind.")]
public sealed record MepIssueCount(string Kind, int Count);

/// <summary>Result of <c>find_mep_issues</c>.</summary>
/// <param name="NextCursor">Cursor of the next page, or null</param>
/// <param name="Items">Issues of this page</param>
/// <param name="TotalCount">Total number of issues</param>
/// <param name="ByKind">Issue counts by kind</param>
/// <param name="Examined">Number of elements examined</param>
[Description("MEP issues found.")]
public sealed record FindMepIssuesResult(
    IReadOnlyList<MepIssue> Items,
    int TotalCount,
    string? NextCursor,
    IReadOnlyList<MepIssueCount> ByKind,
    int Examined);

/// <summary>Arguments of <c>get_connectors</c>.</summary>
public sealed record GetConnectorsRequest : DocumentRequest
{
    /// <summary>Gets the ids.</summary>
    [Description("1 to 50 64-bit ElementIds of MEP elements (curves, fittings, equipment, terminals, fixtures).")]
    [ItemCount(1, 50)]
    public required IReadOnlyList<long> Ids { get; init; }
}

/// <summary>The element a connector is connected to.</summary>
[Description("A connector reached through a connection.")]
public sealed record MepConnectedTo(ElementRef Element, int ConnectorId);

/// <summary>A connector.</summary>
/// <param name="Shape">'round', 'rectangular', 'oval' or null</param>
/// <param name="DiameterM">Diameter in metres for round connectors</param>
/// <param name="WidthM">Width in metres for rectangular or oval connectors</param>
/// <param name="HeightM">Height in metres for rectangular or oval connectors</param>
/// <param name="FlowDirection">'in', 'out', 'bidirectional', 'undefined' or null</param>
/// <param name="SystemType">Duct, pipe or electrical system type of the connector, or null</param>
/// <param name="Position">Position [x, y, z] in metres, project coordinates</param>
/// <param name="System">The system the connector belongs to, or null</param>
/// <param name="Id">Connector id within its element</param>
/// <param name="Type">Connector type (End, Curve, Physical, Logical...)</param>
/// <param name="Domain">Domain (DomainHvac, DomainPiping, DomainElectrical, DomainCableTrayConduit)</param>
/// <param name="IsConnected">Whether it is connected</param>
/// <param name="ConnectedTo">Connectors it is connected to</param>
[Description("A connector of an MEP element.")]
public sealed record MepConnectorInfo(
    int Id,
    string Type,
    string Domain,
    string? Shape,
    double? DiameterM,
    double? WidthM,
    double? HeightM,
    string? FlowDirection,
    string? SystemType,
    IReadOnlyList<double> Position,
    bool IsConnected,
    IReadOnlyList<MepConnectedTo> ConnectedTo,
    ElementRef? System);

/// <summary>The connectors of one element.</summary>
[Description("An element with its connectors.")]
public sealed record MepElementConnectors(ElementRef Element, string Category, IReadOnlyList<MepConnectorInfo> Connectors);

/// <summary>Result of <c>get_connectors</c>.</summary>
/// <param name="Elements">One entry per element, in the order requested</param>
[Description("Connectors of MEP elements.")]
public sealed record GetConnectorsResult(IReadOnlyList<MepElementConnectors> Elements);

/// <summary>Arguments of <c>get_panel_schedule</c>.</summary>
public sealed record GetPanelScheduleRequest : DocumentRequest
{
    /// <summary>Gets the panel.</summary>
    [Description("64-bit ElementId of an electrical panel (equipment): returns its panel schedule. Give this or 'scheduleId'; with neither, the panel schedules are listed.")]
    public long? PanelId { get; init; }

    /// <summary>Gets the schedule.</summary>
    [Description("64-bit ElementId of a panel schedule view (from the list).")]
    public long? ScheduleId { get; init; }

    /// <summary>Gets the row cap.</summary>
    [Description("Maximum number of rows returned per section, 1 to 200. Default 80.")]
    public int? MaxRows { get; init; }
}

/// <summary>A panel schedule in the list.</summary>
/// <param name="Panel">The panel, or null for a template</param>
/// <param name="PanelName">Panel name (untrusted), or null</param>
/// <param name="Schedule">The panel schedule view</param>
/// <param name="Name">View name (untrusted)</param>
[Description("A panel schedule view.")]
public sealed record PanelScheduleSummary(ElementRef Schedule, ModelText Name, ElementRef? Panel, ModelText? PanelName);

/// <summary>One section of a panel schedule table.</summary>
[Description("A section of a panel schedule table.")]
public sealed record PanelScheduleSection(string Section, int RowCount, int ColumnCount, IReadOnlyList<ModelText> Rows);

/// <summary>A circuit of a panel.</summary>
[Description("An electrical circuit of a panel.")]
public sealed record PanelCircuit(
    ElementRef Circuit,
    ModelText CircuitNumber,
    ModelText LoadName,
    int Poles,
    double ApparentLoadVa,
    double VoltageV,
    int StartSlot,
    IReadOnlyList<long> ElementIds);

/// <summary>Result of <c>get_panel_schedule</c>.</summary>
/// <param name="Selected">The schedule read, or null when only listing</param>
/// <param name="Panel">Its panel, or null</param>
/// <param name="PanelName">Panel name (untrusted), or null</param>
/// <param name="Schedules">All panel schedules of the document (instances, not templates)</param>
/// <param name="Sections">Table sections of the selected schedule</param>
/// <param name="Circuits">Circuits of the panel</param>
[Description("Panel schedules and the data of one of them.")]
public sealed record GetPanelScheduleResult(
    IReadOnlyList<PanelScheduleSummary> Schedules,
    ElementRef? Selected,
    ElementRef? Panel,
    ModelText? PanelName,
    IReadOnlyList<PanelScheduleSection> Sections,
    IReadOnlyList<PanelCircuit> Circuits);

/// <summary>Descriptors of the MEP analysis tools.</summary>
public static class MepAnalysisTools
{
    /// <summary>MCP name of <c>list_mep_systems</c>.</summary>
    public const string ListMepSystemsName = "list_mep_systems";

    /// <summary>MCP name of <c>analyze_mep_network</c>.</summary>
    public const string AnalyzeMepNetworkName = "analyze_mep_network";

    /// <summary>MCP name of <c>find_mep_issues</c>.</summary>
    public const string FindMepIssuesName = "find_mep_issues";

    /// <summary>MCP name of <c>get_connectors</c>.</summary>
    public const string GetConnectorsName = "get_connectors";

    /// <summary>MCP name of <c>get_panel_schedule</c>.</summary>
    public const string GetPanelScheduleName = "get_panel_schedule";

    /// <summary>Maximum number of elements of <c>get_connectors</c>.</summary>
    public const int MaxConnectorElements = 50;

    private const string DataTail =
        DescriptionText.ReadOnly + " " + DescriptionText.NamesAreData + " " +
        DescriptionText.AliasesProject;

    /// <summary>Gets the descriptor of <c>list_mep_systems</c>.</summary>
    public static ToolDescriptor ListMepSystems { get; } = new(
        name: ListMepSystemsName,
        version: 1,
        toolset: Toolsets.Mep,
        risk: RiskLevel.Read,
        title: "List MEP systems",
        description:
            "Lists the duct systems, piping systems and electrical circuits ('domain' filter) with name, system type, classification, " +
            "element count, flow in m3/h and static pressure in Pa when Revit holds them, base equipment, and for circuits the panel, " +
            "circuit number and apparent load. Systems are paginated (100 per page by default); the totals by classification, the system " +
            "types, the curve, insulation, lining, wire and zone types and the fabrication services are returned in full. " + DataTail,
        requestType: typeof(ListMepSystemsRequest),
        resultType: typeof(ListMepSystemsResult),
        modelFields:
        [
            new("document.title", DataClass.FilePath),
            new("data.items[].name", DataClass.FreeText),
            new("data.items[].systemTypeName", DataClass.Technical),
            new("data.items[].panelName", DataClass.FreeText),
            new("data.items[].circuitNumber", DataClass.Technical),
            new("data.systemTypes[].name", DataClass.Technical),
            new("data.curveTypes[].name", DataClass.Technical),
            new("data.routingRules[].partName", DataClass.Technical),
            new("data.routingRules[].description", DataClass.FreeText),
            new("data.fabricationServices[].name", DataClass.Technical),
            new("data.fabricationServices[].buttons[].name", DataClass.Technical),
        ],
        typicalResponseSize: "about 250 bytes per system");

    /// <summary>Gets the descriptor of <c>analyze_mep_network</c>.</summary>
    public static ToolDescriptor AnalyzeMepNetwork { get; } = new(
        name: AnalyzeMepNetworkName,
        version: 1,
        toolset: Toolsets.Mep,
        risk: RiskLevel.Read,
        title: "Analyze MEP network",
        description:
            "Walks the connected elements of a system ('systemId') or from an element ('elementId') through their connectors and returns the " +
            "graph: nodes (element, category, role, size in metres, length, open connectors, neighbours; paginated), the edge count, the open " +
            "ends with their position [x, y, z] in metres, the total curve length and the length by size. The walk stops at 'maxElements' " +
            "(default 2000) and then says so. " + DataTail,
        requestType: typeof(AnalyzeMepNetworkRequest),
        resultType: typeof(AnalyzeMepNetworkResult),
        modelFields: [new("document.title", DataClass.FilePath)],
        typicalResponseSize: "about 150 bytes per node");

    /// <summary>Gets the descriptor of <c>find_mep_issues</c>.</summary>
    public static ToolDescriptor FindMepIssues { get; } = new(
        name: FindMepIssuesName,
        version: 1,
        toolset: Toolsets.Mep,
        risk: RiskLevel.Read,
        title: "Find MEP issues",
        description:
            "Checks the MEP elements of the model, a level ('levelId') or a view ('viewId'): 'open_connector' (curve or fitting end not " +
            "connected, with its position), 'unassigned' (element with no system), 'system_mismatch' (two connected elements in different " +
            "systems). Choose with 'checks'. Returns paginated issues, counts by kind and the number of elements examined. " + DataTail,
        requestType: typeof(FindMepIssuesRequest),
        resultType: typeof(FindMepIssuesResult),
        modelFields: [new("document.title", DataClass.FilePath)],
        typicalResponseSize: "about 200 bytes per issue");

    /// <summary>Gets the descriptor of <c>get_connectors</c>.</summary>
    public static ToolDescriptor GetConnectors { get; } = new(
        name: GetConnectorsName,
        version: 1,
        toolset: Toolsets.Mep,
        risk: RiskLevel.Read,
        title: "Get connectors",
        description:
            "Returns the connectors of 1 to 50 MEP elements: id, type, domain, shape, size in metres (diameter, or width and height), " +
            "flow direction, system type, position [x, y, z] in metres (project coordinates), whether connected, the connectors they " +
            "are connected to, and the system. Logical (system) connectors are listed too. " + DataTail,
        requestType: typeof(GetConnectorsRequest),
        resultType: typeof(GetConnectorsResult),
        modelFields: [new("document.title", DataClass.FilePath)],
        typicalResponseSize: "about 300 bytes per connector");

    /// <summary>Gets the descriptor of <c>get_panel_schedule</c>.</summary>
    public static ToolDescriptor GetPanelSchedule { get; } = new(
        name: GetPanelScheduleName,
        version: 1,
        toolset: Toolsets.Mep,
        risk: RiskLevel.Read,
        title: "Get panel schedule",
        description:
            "Lists the panel schedules of the document and, with 'panelId' or 'scheduleId', returns the table of that schedule (header, " +
            "summary, body and footer rows as text, capped by 'maxRows') and the circuits of its panel: number, load name, poles, apparent " +
            "load in VA, voltage in V, start slot and the element ids. Fails clearly when the document has no panel schedule or the panel " +
            "has none. " + DataTail,
        requestType: typeof(GetPanelScheduleRequest),
        resultType: typeof(GetPanelScheduleResult),
        modelFields:
        [
            new("document.title", DataClass.FilePath),
            new("data.schedules[].name", DataClass.FreeText),
            new("data.schedules[].panelName", DataClass.FreeText),
            new("data.panelName", DataClass.FreeText),
            new("data.sections[].rows[]", DataClass.FreeText),
            new("data.circuits[].circuitNumber", DataClass.Technical),
            new("data.circuits[].loadName", DataClass.FreeText),
        ],
        typicalResponseSize: "about 3 KB");
}
