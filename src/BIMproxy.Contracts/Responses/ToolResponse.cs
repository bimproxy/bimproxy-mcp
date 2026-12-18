// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using BIMproxy.Contracts.Model;

namespace BIMproxy.Contracts.Responses;

/// <summary>Envelope of every successful tool response. Serialized as the JSON text content returned to the AI.</summary>
/// <param name="Units">Units of numeric values; null when the data has no physical quantity</param>
/// <param name="UntrustedFields">JSON paths whose strings come from the Revit file</param>
/// <param name="Warnings">Non-blocking warnings for the AI; empty when none</param>
/// <param name="Data">Tool-specific data</param>
/// <param name="Document">Document the data was read from or written to</param>
/// <param name="ModelVersion">Model version token</param>
/// <param name="Privacy">Active anonymization level</param>
public sealed record ToolResponse<T>(
    T Data,
    DocumentRef? Document,
    string? ModelVersion,
    UnitsInfo? Units,
    IReadOnlyList<string> UntrustedFields,
    IReadOnlyList<ToolWarning> Warnings,
    string? Privacy = null);

/// <summary>A non-blocking warning attached to a response.</summary>
/// <param name="Message">Message written by BIMproxy (never contains model text)</param>
/// <param name="Code">Stable machine-readable code</param>
/// <param name="FailureId">GUID of the Revit failure (<c>revit_warning</c> only); null otherwise</param>
/// <param name="FailureName">Name of the Revit failure, such as <c>RoomFailures.RoomsInSameRegionRooms</c>; null when it has none</param>
/// <param name="ElementIds">Ids of every element the Revit warning concerns; null otherwise</param>
public sealed record ToolWarning(
    string Code,
    string Message,
    string? FailureId = null,
    string? FailureName = null,
    IReadOnlyList<long>? ElementIds = null);
