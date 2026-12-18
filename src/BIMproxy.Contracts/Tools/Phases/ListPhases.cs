// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using System.ComponentModel;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Requests;

namespace BIMproxy.Contracts.Tools.Phases;

/// <summary>Arguments of <c>list_phases</c>.</summary>
public sealed record ListPhasesRequest : PagedDocumentRequest
{
    /// <summary>Gets whether the phase filters are returned.</summary>
    [Description("Also return 'phaseFilters' (first page).")]
    public bool? IncludePhaseFilters { get; init; }

    /// <summary>Gets whether the design options are returned.</summary>
    [Description("Also return 'designOptionSets' (first page).")]
    public bool? IncludeDesignOptions { get; init; }
}

/// <summary>One phase of the document.</summary>
[Description("A phase of the Revit document.")]
public sealed record PhaseInfo(ElementRef Element, ModelText Name, int Sequence);

/// <summary>What a phase filter shows for each phase status: one of <see cref="PhaseStatusPresentations"/>.</summary>
[Description("What a phase filter shows for each phase status.")]
public sealed record PhaseFilterPresentation(string New, string Existing, string Demolished, string Temporary);

/// <summary>One phase filter.</summary>
/// <param name="Element">Element reference of the phase filter</param>
/// <param name="Name">Phase filter name (untrusted)</param>
/// <param name="IsDefault">True for a phase filter Revit provides</param>
/// <param name="Presentation">What the filter shows for each phase status</param>
[Description("A phase filter of the Revit document.")]
public sealed record PhaseFilterInfo(ElementRef Element, ModelText Name, bool IsDefault, PhaseFilterPresentation Presentation);

/// <summary>One design option.</summary>
/// <param name="Element">Element reference of the design option</param>
/// <param name="Name">Design option name (untrusted)</param>
/// <param name="IsPrimary">True for the primary option of its set</param>
/// <param name="IsActive">True for the option being edited in Revit (new elements go into it)</param>
[Description("A design option.")]
public sealed record DesignOptionInfo(ElementRef Element, ModelText Name, bool IsPrimary, bool IsActive);

/// <summary>One design option set with its options.</summary>
/// <param name="Element">Element reference of the set, or null when Revit gives none</param>
/// <param name="Name">Set name (untrusted), or null when Revit gives none</param>
/// <param name="Options">Options of the set, by id</param>
[Description("A design option set with its options.")]
public sealed record DesignOptionSetInfo(ElementRef? Element, ModelText? Name, IReadOnlyList<DesignOptionInfo> Options);

/// <summary>Result of <c>list_phases</c>: one page of phases, plus the phase filters and design options when asked.</summary>
/// <param name="Items">One page of phases in sequence order</param>
/// <param name="TotalCount">Number of phases of the document</param>
/// <param name="NextCursor">Cursor of the next page, or null on the last</param>
/// <param name="PhaseFilters">Every phase filter, by id, on the first page when 'includePhaseFilters' is true</param>
/// <param name="DesignOptionSets">Every design option set, by id, on the first page when 'includeDesignOptions' is true; empty when the model has none</param>
[Description("Phases of the document, with the phase filters and design options when asked.")]
public sealed record ListPhasesResult(
    IReadOnlyList<PhaseInfo> Items,
    int TotalCount,
    string? NextCursor,
    IReadOnlyList<PhaseFilterInfo>? PhaseFilters = null,
    IReadOnlyList<DesignOptionSetInfo>? DesignOptionSets = null);

/// <summary>Descriptor of <c>list_phases</c>.</summary>
public static class ListPhasesTool
{
    /// <summary>MCP tool name.</summary>
    public const string Name = "list_phases";

    /// <summary>Gets the descriptor.</summary>
    public static ToolDescriptor Descriptor { get; } = new(
        name: Name,
        version: 1,
        toolset: Toolsets.Architecture,
        risk: RiskLevel.Read,
        title: "List phases",
        description:
            "Lists the phases in sequence order (1-based). 'includePhaseFilters' adds the phase filters with what each shows for " +
            "new, existing, demolished and temporary elements; 'includeDesignOptions' adds the design option sets and options (primary, active). " +
            "Paginated: 100 per page, 500 maximum. " +
            DescriptionText.ReadOnly + " " + DescriptionText.NamesAreData + " " + DescriptionText.AliasesProject,
        requestType: typeof(ListPhasesRequest),
        resultType: typeof(ListPhasesResult),
        modelFields:
        [
            new("document.title", DataClass.FilePath),
            new("data.items[].name", DataClass.Technical),
            new("data.phaseFilters[].name", DataClass.Technical),
            new("data.designOptionSets[].name", DataClass.Technical),
            new("data.designOptionSets[].options[].name", DataClass.Technical),
        ],
        typicalResponseSize: "about 110 bytes per phase, 200 per phase filter, 120 per design option");
}
