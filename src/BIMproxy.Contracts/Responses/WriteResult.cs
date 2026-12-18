// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using System.ComponentModel;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Tools;

namespace BIMproxy.Contracts.Responses;

/// <summary>One before/after value change recorded during a write operation.</summary>
/// <param name="Before">Value before the change; null when newly created or unset</param>
/// <param name="After">Value after the change; null when deleted or cleared</param>
/// <param name="ElementId">64-bit id of the affected element</param>
/// <param name="Field">Technical name of the changed property or parameter</param>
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
/// <param name="Reason">Machine-readable reason when <paramref name="Available"/> is false; null when available</param>
/// <param name="CallId">Call id to pass to <c>undo_action</c> when available; null otherwise</param>
/// <param name="Available">True when automatic undo is available</param>
[Description("Undo availability of a write action.")]
public sealed record UndoAvailability(bool Available, string? Reason = null, string? CallId = null)
{
    /// <summary>Creates an unavailable status with the given machine-readable reason.</summary>
    public static UndoAvailability Unavailable(string reason) => new(Available: false, Reason: reason, CallId: null);

    /// <summary>Creates an available status referencing the given committed call id.</summary>
    public static UndoAvailability ForCall(string callId) => new(Available: true, Reason: null, CallId: callId);
}

/// <summary>Standard result payload of every write tool (docs/adr/0020-write-pipeline.md §8).</summary>
/// <param name="Summary">One-line technical summary of the change (never contains model text)</param>
/// <param name="Changes">Before/after value changes, capped at 200 entries; one change (field, before, after) listed 3 times at most</param>
/// <param name="Replayed">True when this response was replayed from the idempotency store; null otherwise</param>
/// <param name="EffectiveRisk">Effective risk level when upgraded by policy</param>
/// <param name="Check">Verification of what the write touched (ADR 0031); null when no rule applied</param>
/// <param name="Data">Tool-specific result data</param>
/// <param name="DryRun">True when the call ran as a dry run and was rolled back</param>
/// <param name="Created">Elements created by this call, ordered by id</param>
/// <param name="Modified">Elements modified by this call, ordered by id</param>
/// <param name="Deleted">Elements deleted by this call, ordered by id</param>
/// <param name="TotalChanges">Total number of net value changes recorded before capping at 200</param>
/// <param name="Undo">Whether this action can be undone via <c>undo_action</c></param>
/// <param name="CreatedTotal">Number of elements created</param>
/// <param name="ModifiedTotal">Number of elements modified</param>
/// <param name="DeletedTotal">Number of elements deleted</param>
/// <param name="Resolved">Geometric references of the request</param>
/// <param name="Authorization">
/// How the write was authorized, one of <see cref="WriteAuthorization"/>; null on a dry run (nothing was applied, so nothing was
/// authorized)
/// </param>
[Description("Standard result of a write tool: tool data, dry-run flag, touched elements (lists cut at 100, with their total; get_changes_since gives the rest), value changes, undo availability and check; authorization tells how the write was allowed.")]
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
    IReadOnlyList<ResolvedReference>? Resolved = null,
    string? Authorization = null) : IAuthorizedWriteResult
{
    /// <inheritdoc />
    object IAuthorizedWriteResult.WithAuthorization(string authorization) => this with { Authorization = authorization };
}

/// <summary>The ways a write can have been authorized (value of <c>authorization</c> in a write response).</summary>
public static class WriteAuthorization
{
    /// <summary>No confirmation was needed.</summary>
    public const string Direct = "direct";

    /// <summary>The user approved the change on the card in Revit.</summary>
    public const string ApprovedInRevit = "approved_in_revit";

    /// <summary>The call carried <c>confirm: true</c> after a <c>confirmation_required</c> (the user confirmed in the chat).</summary>
    public const string ConfirmedInChat = "confirmed_in_chat";

    /// <summary>The change would have needed a confirmation, but it only deletes elements this session created.</summary>
    public const string OwnElements = "own_elements";
}

/// <summary>A write result that tells how the write was authorized, so the host can set it once the call is over.</summary>
public interface IAuthorizedWriteResult
{
    /// <summary>Gets a value indicating whether the call was a dry run.</summary>
    bool DryRun { get; }

    /// <summary>Gets the authorization already set, or null.</summary>
    string? Authorization { get; }

    /// <summary>Returns a copy of this result with the given authorization.</summary>
    object WithAuthorization(string authorization);
}

/// <summary>One geometric reference of a request and the point it was resolved to (ADR 0033).</summary>
/// <param name="X">X in metres (project frame)</param>
/// <param name="Y">Y in metres (project frame)</param>
/// <param name="Reference">The reference as sent, as JSON text (grid names are model text)</param>
[Description("A reference of the request and the point [x, y] (m) it resolved to.")]
public sealed record ResolvedReference(ModelText Reference, double X, double Y)
{
    /// <summary>Maximum number of entries listed in a response.</summary>
    public const int MaxListed = 20;
}

/// <summary>Limits of the write response.</summary>
public static class WriteResult
{
    /// <summary>
    /// Maximum entries of each of <c>created</c>, <c>modified</c> and <c>deleted</c> in a response (the existing cap
    /// on <c>changes</c> is 200).
    /// </summary>
    public const int MaxListed = 100;

    /// <summary>Maximum entries of each element list of one step of <c>execute_batch</c>: the batch lists hold the rest.</summary>
    public const int MaxListedPerStep = 20;

    /// <summary>Times one change (same field, before and after values) is listed in a response; <c>totalChanges</c> counts all.</summary>
    public const int MaxRepeatedChanges = 3;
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
    public static IReadOnlyList<ModelField> With(params ModelField[] extra)
    {
        var all = new List<ModelField>(Base.Count + extra.Length);
        all.AddRange(Base);
        all.AddRange(extra);
        return all;
    }
}
