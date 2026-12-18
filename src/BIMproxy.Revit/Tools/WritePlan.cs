// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;

namespace BIMproxy.Revit.Tools;

/// <summary>Sensitive element kinds whose deletion triggers user confirmation.</summary>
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
/// Validated impact estimate computed before opening a Revit transaction. <paramref name="OwnModifyCount"/> and
/// <paramref name="OwnDeleteCount"/> are the parts of the modified and deleted elements that this session created; a
/// handler that does not fill them is counted in full.
/// </summary>
public sealed record WritePlan(
    int CreateCount,
    int ModifyCount,
    int DeleteCount,
    DeletedElementKinds DeletedKinds,
    string Summary,
    bool AlwaysConfirm = false,
    string? OffCharterTypeName = null,
    int OwnModifyCount = 0,
    int OwnDeleteCount = 0);
