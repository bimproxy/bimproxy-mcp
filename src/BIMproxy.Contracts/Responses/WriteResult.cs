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
/// <param name="Created">Elements created by this call, ordered by id; the first <see cref="WriteResult.MaxListed"/> when cut.</param>
/// <param name="Modified">Elements modified by this call, ordered by id; the first <see cref="WriteResult.MaxListed"/> when cut.</param>
/// <param name="Deleted">Elements deleted by this call, ordered by id; the first <see cref="WriteResult.MaxListed"/> when cut.</param>
/// <param name="Changes">Before/after value changes, capped at 200 entries.</param>
/// <param name="TotalChanges">Total number of net value changes recorded before capping at 200.</param>
/// <param name="Undo">Whether this action can be undone via <c>undo_action</c>.</param>
/// <param name="Replayed">True when this response was replayed from the idempotency store; null otherwise.</param>
/// <param name="EffectiveRisk">Effective risk level when upgraded by policy (for example <c>destructive</c>); null when unchanged.</param>
/// <param name="Check">Verification of what the write touched (ADR 0031); null when no rule applied.</param>
/// <param name="CreatedTotal">Number of elements created, present only when <paramref name="Created"/> was cut.</param>
/// <param name="ModifiedTotal">Number of elements modified, present only when <paramref name="Modified"/> was cut.</param>
/// <param name="DeletedTotal">Number of elements deleted, present only when <paramref name="Deleted"/> was cut.</param>
/// <param name="Resolved">Geometric references of the request (ADR 0033), in order, with the point used; absent when the request had none.</param>
[Description("Standard result of a write tool: tool data, dry-run flag, touched elements (lists cut at 100, with their total; get_changes_since gives the rest), value changes, undo availability and check.")]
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
    string? EffectiveRisk = null,
    WriteCheck? Check = null,
    int? CreatedTotal = null,
    int? ModifiedTotal = null,
    int? DeletedTotal = null,
    IReadOnlyList<ResolvedReference>? Resolved = null);

/// <summary>One geometric reference of a request and the point it was resolved to (ADR 0033).</summary>
/// <param name="Reference">The reference as sent, as JSON text (grid names are model text).</param>
/// <param name="X">X in metres (project frame).</param>
/// <param name="Y">Y in metres (project frame).</param>
[Description("A reference of the request and the point [x, y] (m) it resolved to.")]
public sealed record ResolvedReference(ModelText Reference, double X, double Y)
{
    /// <summary>Maximum number of entries listed in a response.</summary>
    public const int MaxListed = 20;
}

/// <summary>Limits of the write response.</summary>
public static class WriteResult
{
    /// <summary>Maximum entries of each of <c>created</c>, <c>modified</c> and <c>deleted</c> in a response (the existing cap on <c>changes</c> is 200).</summary>
    public const int MaxListed = 100;
}

/// <summary>Common untrusted model-field declarations shared by every write tool response.</summary>
public static class WriteModelFields
{
    /// <summary>Standard model fields present on every <see cref="WriteResult{TData}"/> response.</summary>
    public static IReadOnlyList<ModelField> Base { get; } =
    [
        new("document.title", DataClass.FilePath),
        new("data.changes[].before", DataClass.FreeText),
        new("data.changes[].after", DataClass.FreeText),
        new("data.check.issues[].items[].detail", DataClass.FreeText),
        new("data.resolved[].reference", DataClass.Technical),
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
