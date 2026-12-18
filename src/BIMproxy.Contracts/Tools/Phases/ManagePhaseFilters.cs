// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using System.ComponentModel;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Requests;
using BIMproxy.Contracts.Responses;

namespace BIMproxy.Contracts.Tools.Phases;

/// <summary>Operations of <c>manage_phase_filters</c>.</summary>
public static class PhaseFilterOperations
{
    /// <summary>Creates a phase filter.</summary>
    public const string Create = "create";

    /// <summary>Renames a phase filter or changes what it shows.</summary>
    public const string Update = "update";
}

/// <summary>What a phase filter shows for one phase status.</summary>
public static class PhaseStatusPresentations
{
    /// <summary>Elements are shown with their category graphics.</summary>
    public const string ByCategory = "by_category";

    /// <summary>Elements are shown with the phase graphic overrides.</summary>
    public const string Overridden = "overridden";

    /// <summary>Elements are not shown.</summary>
    public const string NotDisplayed = "not_displayed";
}

/// <summary>Presentation to set on a phase filter; a status left out keeps its value.</summary>
[Description("What the filter shows per phase status: 'by_category', 'overridden' or 'not_displayed'. A status left out keeps its value.")]
public sealed record PhaseFilterPresentationSpec
{
    /// <summary>Gets the presentation of new elements.</summary>
    [AllowedStringValues(PhaseStatusPresentations.ByCategory, PhaseStatusPresentations.Overridden, PhaseStatusPresentations.NotDisplayed)]
    public string? New { get; init; }

    /// <summary>Gets the presentation of existing elements.</summary>
    [AllowedStringValues(PhaseStatusPresentations.ByCategory, PhaseStatusPresentations.Overridden, PhaseStatusPresentations.NotDisplayed)]
    public string? Existing { get; init; }

    /// <summary>Gets the presentation of demolished elements.</summary>
    [AllowedStringValues(PhaseStatusPresentations.ByCategory, PhaseStatusPresentations.Overridden, PhaseStatusPresentations.NotDisplayed)]
    public string? Demolished { get; init; }

    /// <summary>Gets the presentation of temporary elements.</summary>
    [AllowedStringValues(PhaseStatusPresentations.ByCategory, PhaseStatusPresentations.Overridden, PhaseStatusPresentations.NotDisplayed)]
    public string? Temporary { get; init; }
}

/// <summary>One operation of <c>manage_phase_filters</c>.</summary>
[Description("One operation on a phase filter; see 'op'.")]
public sealed record PhaseFilterOperation
{
    /// <summary>Gets the operation.</summary>
    [Description("'create' (name, optional presentation) or 'update' (name, newName and/or presentation).")]
    [AllowedStringValues(PhaseFilterOperations.Create, PhaseFilterOperations.Update)]
    public required string Op { get; init; }

    /// <summary>Gets the name.</summary>
    [Description("Name of the phase filter to create or update. Aliases are restored to real values.")]
    [ModelTextInput]
    public required string Name { get; init; }

    /// <summary>Gets the new name.</summary>
    [Description("update: new name, unique among the phase filters.")]
    [ModelTextInput]
    public string? NewName { get; init; }

    /// <summary>Gets the presentation.</summary>
    [Description("Presentation per phase status. A new filter starts with new 'by_category' and the others 'overridden'.")]
    public PhaseFilterPresentationSpec? Presentation { get; init; }
}

/// <summary>Arguments of <c>manage_phase_filters</c>.</summary>
public sealed record ManagePhaseFiltersRequest : WriteRequest
{
    /// <summary>Gets the operations.</summary>
    [Description("1 to 50 operations, applied in order in one transaction (one undo). The first failing operation cancels everything and the error names its index.")]
    public required IReadOnlyList<PhaseFilterOperation> Operations { get; init; }
}

/// <summary>Outcome of one operation of <c>manage_phase_filters</c>.</summary>
/// <param name="Index">Zero-based index of the operation</param>
/// <param name="Op">The operation</param>
/// <param name="Name">Name of the phase filter after the operation (untrusted)</param>
/// <param name="Outcome">'created', 'updated' or 'unchanged'</param>
/// <param name="Element">Element reference of the phase filter, or null in a dry run of a creation</param>
[Description("Outcome of one operation.")]
public sealed record PhaseFilterOperationResult(int Index, string Op, ModelText Name, string Outcome, ElementRef? Element);

/// <summary>Tool-specific payload of <c>manage_phase_filters</c>.</summary>
/// <param name="Operations">One outcome per operation, in order</param>
/// <param name="CreatedCount">Number of phase filters created</param>
/// <param name="UpdatedCount">Number of phase filters changed</param>
[Description("Result of manage_phase_filters.")]
public sealed record ManagePhaseFiltersResult(IReadOnlyList<PhaseFilterOperationResult> Operations, int CreatedCount, int UpdatedCount);

/// <summary>Descriptor of <c>manage_phase_filters</c>.</summary>
public static class ManagePhaseFiltersTool
{
    /// <summary>MCP tool name.</summary>
    public const string Name = "manage_phase_filters";

    /// <summary>Maximum number of operations per call.</summary>
    public const int MaxOperations = 50;

    /// <summary>Gets the descriptor.</summary>
    public static ToolDescriptor Descriptor { get; } = new(
        name: Name,
        version: 1,
        toolset: Toolsets.Architecture,
        risk: RiskLevel.Write,
        title: "Manage phase filters",
        description:
            "Creates phase filters, renames them and sets what they show for new, existing, demolished and temporary elements " +
            "('by_category', 'overridden' with the phase graphic overrides, 'not_displayed'), 1 to 50 'operations' in one transaction. " +
            "The first failing operation cancels everything and the error gives its index. Read them with list_phases ('includePhaseFilters'); " +
            "give a view its phase filter with set_view_properties ('phaseFilterId'). A change applies to every view using the filter. " +
            DescriptionText.WriteTail + " " + DescriptionText.NamesAreData,
        requestType: typeof(ManagePhaseFiltersRequest),
        resultType: typeof(WriteResult<ManagePhaseFiltersResult>),
        modelFields: WriteModelFields.With(new ModelField("data.data.operations[].name", DataClass.Technical)),
        typicalResponseSize: "about 120 bytes per operation");
}
