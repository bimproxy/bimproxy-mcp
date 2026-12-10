// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;

namespace BIMproxy.Contracts.Tools;

/// <summary>Static metadata of a toolset.</summary>
/// <param name="Name">Stable lowercase toolset identifier.</param>
/// <param name="Description">One-line description of what the toolset covers.</param>
/// <param name="AlwaysEnabled">Whether the toolset is listed directly by tools/list (only core).</param>
public sealed record ToolsetDefinition(string Name, string Description, bool AlwaysEnabled);

/// <summary>Declares the allowed string values of a request property, emitted as JSON Schema <c>enum</c>.</summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class AllowedStringValuesAttribute : Attribute
{
    /// <summary>Initializes a new instance with the allowed string values.</summary>
    /// <param name="values">Allowed string values in schema order.</param>
    public AllowedStringValuesAttribute(params string[] values)
    {
        Values = values ?? throw new ArgumentNullException(nameof(values));
    }

    /// <summary>Gets the allowed string values.</summary>
    public IReadOnlyList<string> Values { get; }
}

/// <summary>Names and descriptions of the toolsets. Only the core toolset is listed by tools/list; the others are reached through the gateway (ADR 0022).</summary>
public static class Toolsets
{
    /// <summary>The 27 tools listed directly: overview, discovery, generic queries, parameters, selection, view and element captures, delete, undo, batch, levels, walls and hosted instances, read_chain (ADR 0030), plus the gateway (describe_capabilities, describe_tool, run_tool, run_write_tool) that reaches every other toolset.</summary>
    public const string Core = "core";

    /// <summary>Operations on existing elements: move, copy, rotate, mirror, pin, change type, rename and renumber in bulk, element geometry.</summary>
    public const string Elements = "elements";

    /// <summary>Views: create, rename and duplicate views, sections and 3D views with a section box, view templates, filters and graphic overrides.</summary>
    public const string Views = "views";

    /// <summary>Sheets: list sheets, capture a sheet, create sheets, viewports, view placement and title blocks.</summary>
    public const string Sheets = "sheets";

    /// <summary>Schedule creation, fields, filters, sorting and tabular export.</summary>
    public const string Schedules = "schedules";

    /// <summary>Architectural modeling: grids, phases, level changes, wall changes, floors, roofs, ceilings, doors, windows, rooms and stairs.</summary>
    public const string Architecture = "architecture";

    /// <summary>Structural modeling: columns, beams, framing, foundations and structural grids.</summary>
    public const string Structure = "structure";

    /// <summary>MEP systems: ducts, pipes, cable trays, equipment and connectors.</summary>
    public const string Mep = "mep";

    /// <summary>Dimensions, tags, text notes and detail annotations.</summary>
    public const string Annotation = "annotation";

    /// <summary>Quality assurance checks: warnings, rooms, duplicate marks, unused types and rule compliance.</summary>
    public const string Qa = "qa";

    /// <summary>Expert mode: free C# scripts and answers to Revit dialogs (high risk, off until the user turns it on in the BIMproxy panel).</summary>
    public const string Expert = "expert";

    /// <summary>Materials: list, create, duplicate, modify, assign, paint and material take-off.</summary>
    public const string Materials = "materials";

    /// <summary>Family files, loading families, type management and purging unused elements.</summary>
    public const string Families = "families";

    /// <summary>Export of views, sheets, schedules, rooms and the model to files in folders the user allowed.</summary>
    public const string Export = "export";
    /// <summary>Project, shared and global parameter definitions: creating, binding, unbinding and associating.</summary>
    public const string Parameters = "parameters";

    /// <summary>Analysis: changes since a model version, clashes, volume queries, measurements, model statistics and family audit.</summary>
    public const string Analysis = "analysis";
    /// <summary>Document session: list running Revit instances, saving, checkpoints, opening models from allowed folders, project information and saved selections.</summary>
    public const string Documents = "documents";

    /// <summary>Coordination: list links and worksets, Revit and CAD links, project coordinates, base and survey points, true north and worksets.</summary>
    public const string Coordination = "coordination";

    /// <summary>Gets all known toolsets in canonical order.</summary>
    public static IReadOnlyList<ToolsetDefinition> All { get; } =
    [
        new(Core, "Tools listed directly: overview, queries, parameters, selection, captures, delete, undo, batch, levels, walls and the gateway to every other toolset.", AlwaysEnabled: true),
        new(Elements, "Operations on existing elements: move, copy (arrays), rotate, mirror, pin, change type, rename and renumber in bulk, element geometry.", AlwaysEnabled: false),
        new(Views, "Views: create, rename, duplicate, sections, 3D views with section box, view templates, filters and graphic overrides.", AlwaysEnabled: false),
        new(Sheets, "Sheets: list and capture sheets, create sheets, viewports, view placement and title blocks.", AlwaysEnabled: false),
        new(Schedules, "Schedule creation, fields, filters, sorting and tabular export.", AlwaysEnabled: false),
        new(Architecture, "Architectural modeling: grids, phases, level and wall changes, floors, roofs, ceilings, doors, windows, rooms and stairs.", AlwaysEnabled: false),
        new(Structure, "Structural modeling: columns, beams, framing, foundations and structural grids.", AlwaysEnabled: false),
        new(Mep, "MEP systems: ducts, pipes, cable trays, equipment and connectors.", AlwaysEnabled: false),
        new(Annotation, "Dimensions, tags, text notes and detail annotations.", AlwaysEnabled: false),
        new(Qa, "Quality assurance checks: warnings, rooms, duplicate marks, unused types and rule compliance.", AlwaysEnabled: false),
        new(Expert, "Expert mode (the user must turn it on in the BIMproxy panel): run a free C# script in Revit and answer Revit dialogs.", AlwaysEnabled: false),
        new(Materials, "Materials: list, create, duplicate, modify graphics, identity and assets, assign to elements, layers or faces (paint), and material take-off.", AlwaysEnabled: false),
        new(Families, "Family files, loading families, type management (duplicate, rename, replace, delete) and purging unused elements.", AlwaysEnabled: false),
        new(Export, "Export of views, sheets, schedules, rooms and the model (PDF, DWG, DXF, DGN, DWF, IFC, NWC, FBX, gbXML, images, CSV) to folders the user allowed.", AlwaysEnabled: false),
        new(Parameters, "Project, shared and global parameter definitions: listing, creating, binding to categories, unbinding and associating.", AlwaysEnabled: false),
        new(Analysis, "Analysis (read-only): changes since a model version, clashes between elements, elements in a volume, measurements (distance, centroid, area, volume, ray, projection), model statistics and family audit.", AlwaysEnabled: false),
        new(Documents, "Document session: running Revit instances, saving, checkpoints, opening models from allowed folders, recent documents, project information and saved selections.", AlwaysEnabled: false),
        new(Coordination, "Coordination: list links and worksets, link or import Revit and CAD files, reload, unload and remove links, read and set project coordinates (base point, survey point, true north, acquire and publish) and assign worksets.", AlwaysEnabled: false),
    ];

    /// <summary>Gets the names of all known toolsets in canonical order.</summary>
    public static IReadOnlyList<string> KnownNames { get; } = All.Select(t => t.Name).ToArray();

    /// <summary>Gets the names of the optional toolsets that can be enabled or disabled on demand.</summary>
    public static IReadOnlyList<string> OptionalNames { get; } = All.Where(t => !t.AlwaysEnabled).Select(t => t.Name).ToArray();
}
