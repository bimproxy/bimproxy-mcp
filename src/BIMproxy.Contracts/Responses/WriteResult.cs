// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using System.ComponentModel;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Tools;

namespace BIMproxy.Contracts.Responses;

/// <summary>One before/after value change recorded during a write operation.</summary>
/// <param name="ElementId">64-bit id of the affected element.</param>
/// <param name="Field">Technical name of the changed property or parameter.</param>
/// <param name="Before">Value before the change; null when newly created or unset.</param>
/// <param name="After">Value after the change; null when deleted or cleared.</param>
[Description("Before and after value of one field changed on an element.")]
public sealed record ValueChange(
    long ElementId,
    string Field,
    ParameterData? Before,
    ParameterData? After);

/// <summary>Standard machine-readable reasons why an action cannot be undone via <c>undo_action</c>.</summary>
public static class UndoUnavailableReasons
{
    /// <summary>Undo after the fact is not yet implemented.</summary>
    public const string NotYetSupported = "not_yet_supported";

    /// <summary>Dry run did not modify the document.</summary>
    public const string DryRun = "dry_run";

    /// <summary>The action deleted elements; use Ctrl+Z in Revit for reliable restoration.</summary>
    public const string ContainsDeletions = "contains_deletions";

    /// <summary>The action made no changes to the document.</summary>
    public const string NoChanges = "no_changes";
}

/// <summary>Whether the committed write action can be undone via <c>undo_action</c> or the History Undo button.</summary>
/// <param name="Available">True when automatic undo is available.</param>
/// <param name="Reason">Machine-readable reason when <paramref name="Available"/> is false; null when available.</param>
/// <param name="CallId">Call id to pass to <c>undo_action</c> when available; null otherwise.</param>
[Description("Undo availability of a write action.")]
public sealed record UndoAvailability(bool Available, string? Reason = null, string? CallId = null)
{
    /// <summary>Creates an unavailable status with the given machine-readable reason.</summary>
    /// <param name="reason">Reason code from <see cref="UndoUnavailableReasons"/>.</param>
    /// <returns>An unavailable status.</returns>
    public static UndoAvailability Unavailable(string reason) => new(Available: false, Reason: reason, CallId: null);

    /// <summary>Creates an available status referencing the given committed call id.</summary>
    /// <param name="callId">Correlation id of the committed write call.</param>
    /// <returns>An available status.</returns>
    public static UndoAvailability ForCall(string callId) => new(Available: true, Reason: null, CallId: callId);
}

/// <summary>Standard result payload of every write tool (docs/adr/0020-write-pipeline.md §8).</summary>
/// <typeparam name="TData">Tool-specific result data.</typeparam>
/// <param name="Data">Tool-specific result data.</param>
/// <param name="DryRun">True when the call ran as a dry run and was rolled back.</param>
/// <param name="Summary">One-line technical summary of the change (never contains model text).</param>
/// <param name="Created">Elements created by this call, ordered by id.</param>
/// <param name="Modified">Elements modified by this call, ordered by id.</param>
/// <param name="Deleted">Elements deleted by this call, ordered by id.</param>
/// <param name="Changes">Before/after value changes, capped at 200 entries.</param>
/// <param name="TotalChanges">Total number of net value changes recorded before capping at 200.</param>
/// <param name="Undo">Whether this action can be undone via <c>undo_action</c>.</param>
/// <param name="Replayed">True when this response was replayed from the idempotency store; null otherwise.</param>
/// <param name="EffectiveRisk">Effective risk level when upgraded by policy (for example <c>destructive</c>); null when unchanged.</param>
[Description("Standard result of a write tool: tool data, dry-run flag, touched elements, value changes and undo availability.")]
public sealed record WriteResult<TData>(
    TData Data,
    bool DryRun,
    string Summary,
    IReadOnlyList<ElementRef> Created,
    IReadOnlyList<ElementRef> Modified,
    IReadOnlyList<DeletedElement> Deleted,
    IReadOnlyList<ValueChange> Changes,
    int TotalChanges,
    UndoAvailability Undo,
    bool? Replayed = null,
    string? EffectiveRisk = null);

/// <summary>Common untrusted model-field declarations shared by every write tool response.</summary>
public static class WriteModelFields
{
    /// <summary>Standard model fields present on every <see cref="WriteResult{TData}"/> response.</summary>
    public static IReadOnlyList<ModelField> Base { get; } =
    [
        new("document.title", DataClass.FilePath),
        new("data.changes[].before", DataClass.FreeText),
        new("data.changes[].after", DataClass.FreeText),
    ];

    /// <summary>Combines <see cref="Base"/> with additional tool-specific model fields.</summary>
    /// <param name="extra">Tool-specific fields under <c>data.data.*</c>.</param>
    /// <returns>The combined list.</returns>
    public static IReadOnlyList<ModelField> With(params ModelField[] extra)
    {
        var all = new List<ModelField>(Base.Count + extra.Length);
        all.AddRange(Base);
        all.AddRange(extra);
        return all;
    }
}
