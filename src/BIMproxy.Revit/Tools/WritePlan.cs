// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;

namespace BIMproxy.Revit.Tools;

/// <summary>Sensitive element kinds whose deletion triggers user confirmation (docs/adr/0020-write-pipeline.md §3).</summary>
[Flags]
public enum DeletedElementKinds
{
    /// <summary>None of the sensitive element kinds.</summary>
    None = 0,

    /// <summary>One or more views.</summary>
    View = 1 << 0,

    /// <summary>One or more sheets.</summary>
    Sheet = 1 << 1,

    /// <summary>One or more levels.</summary>
    Level = 1 << 2,

    /// <summary>One or more families.</summary>
    Family = 1 << 3,
}

/// <summary>
/// Validated impact estimate computed before opening a Revit transaction (docs/adr/0020-write-pipeline.md §1.4).
/// </summary>
/// <param name="CreateCount">Number of elements expected to be created.</param>
/// <param name="ModifyCount">Number of elements expected to be modified.</param>
/// <param name="DeleteCount">Number of elements expected to be deleted.</param>
/// <param name="DeletedKinds">Sensitive element kinds among the elements to delete.</param>
/// <param name="Summary">One-line technical summary of the change (written by BIMproxy, never contains model text).</param>
/// <param name="AlwaysConfirm">True for operations that always require confirmation regardless of counts.</param>
/// <param name="OffCharterTypeName">Name of a type the write would create that the practice charter does not allow (ADR 0034); null otherwise.</param>
public sealed record WritePlan(
    int CreateCount,
    int ModifyCount,
    int DeleteCount,
    DeletedElementKinds DeletedKinds,
    string Summary,
    bool AlwaysConfirm = false,
    string? OffCharterTypeName = null);
