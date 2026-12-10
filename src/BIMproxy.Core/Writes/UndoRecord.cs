// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BIMproxy.Core.Documents;

namespace BIMproxy.Core.Writes;

/// <summary>Kind of inverse operation recorded before a write modifies an element.</summary>
public enum UndoOperationKind
{
    /// <summary>Restore a Revit parameter value (instance or type).</summary>
    SetParameter,

    /// <summary>Restore an element's <c>Name</c> property.</summary>
    SetElementName,

    /// <summary>Restore a <c>Level.Elevation</c> value (internal Revit feet).</summary>
    SetLevelElevation,

    /// <summary>Restore a <c>LocationCurve.Curve</c> bound line (internal Revit feet).</summary>
    SetLocationLine,

    /// <summary>Restore a <c>LocationPoint.Point</c> and optional rotation (internal Revit feet / radians).</summary>
    SetLocationPoint,

    /// <summary>Restore an element's type id via <c>Element.ChangeTypeId</c>.</summary>
    SetTypeId,

    /// <summary>Restore a wall's orientation via <c>Wall.Flip()</c>.</summary>
    FlipWall,

    /// <summary>Restore a hosted family instance's facing orientation via <c>FamilyInstance.flipFacing()</c>.</summary>
    FlipInstanceFacing,

    /// <summary>Restore a hosted family instance's hand orientation via <c>FamilyInstance.flipHand()</c>.</summary>
    FlipInstanceHand,

    /// <summary>Restore a view's <c>View.ViewTemplateId</c>.</summary>
    SetViewTemplateId,

    /// <summary>Restore a view's <c>View.Scale</c>.</summary>
    SetViewScale,

    /// <summary>
    /// Restore one piece of a view's graphics (a filter, element or category overrides, view range, crop region), captured
    /// as JSON in <see cref="UndoOperation.StringValue"/> under the key <see cref="UndoOperation.ParameterKey"/>.
    /// </summary>
    RestoreViewGraphics,

    /// <summary>
    /// Undo a move, rotation or mirror of a set of elements, applied once to the whole set (hosted elements follow their
    /// host): <see cref="UndoOperation.ParameterKey"/> is <c>move</c> (<see cref="UndoOperation.PointA"/> is the inverse
    /// translation), <c>rotate</c> (PointA is a point of the vertical axis, <see cref="UndoOperation.DoubleValue"/> the
    /// inverse angle in radians) or <c>mirror</c> (PointA and PointB define the vertical plane);
    /// <see cref="UndoOperation.StringValue"/> lists the element ids, comma separated. The other elements of the set carry
    /// the same kind with no key, only so that conflicts are detected on them.
    /// </summary>
    TransformElements,

    /// <summary>Restore <c>Element.Pinned</c> (<see cref="UndoOperation.IntValue"/> 1 or 0).</summary>
    SetPinned,

    /// <summary>
    /// Restore the join between two elements: <see cref="UndoOperation.ElementId"/> and <see cref="UndoOperation.ElementIdValue"/>
    /// are the pair, <see cref="UndoOperation.IntValue"/> the inverse action to apply (0 join, 1 unjoin, 2 switch the join
    /// order, 3 join so that the first element cuts the second, 4 join so that the first is cut by the second). A marker
    /// on the other element has no <see cref="UndoOperation.ElementIdValue"/>, only so that conflicts are detected on it.
    /// </summary>
    JoinGeometry,

    /// <summary>
    /// Restore one value of a revision or of a sheet's revisions: <see cref="UndoOperation.ParameterKey"/> is <c>description</c>,
    /// <c>date</c>, <c>issuedBy</c> or <c>issuedTo</c> (value in <see cref="UndoOperation.StringValue"/>), <c>issued</c>
    /// (<see cref="UndoOperation.IntValue"/> 1 or 0), or <c>sheet</c> (the revision ids that the sheet listed by itself, comma
    /// separated in StringValue, restored with <c>ViewSheet.SetAdditionalRevisionIds</c>).
    /// </summary>
    RestoreRevisions,

    /// <summary>
    /// Restore one aspect of a material, of a material asset or of a material assignment, named by
    /// <see cref="UndoOperation.ParameterKey"/>: <c>color</c> (<see cref="UndoOperation.IntValue"/> packed 0xRRGGBB, -1 for none),
    /// <c>transparency</c>, <c>shininess</c>, <c>smoothness</c>, <c>useRender</c> (IntValue), <c>class</c> (StringValue),
    /// <c>surfacePattern</c>, <c>cutPattern</c>, <c>appearanceAsset</c>, <c>thermalAsset</c>, <c>structuralAsset</c>
    /// (<see cref="UndoOperation.ElementIdValue"/>, -1 for none), <c>thermal.conductivity</c>, <c>thermal.specificHeat</c>,
    /// <c>thermal.density</c>, <c>thermal.emissivity</c>, <c>structural.density</c> (<see cref="UndoOperation.DoubleValue"/>, internal
    /// units, on the property set element), <c>layer:N</c> (material of layer N of the compound structure of a type, ElementIdValue)
    /// or <c>paint:N</c> (material painted on face N of an element, ElementIdValue, -1 for no paint).
    /// </summary>
    RestoreMaterial,
    /// <summary>
    /// Restore a parameter definition, selected by <see cref="UndoOperation.ParameterKey"/>: <c>binding</c> (the element is the
    /// project parameter; <see cref="UndoOperation.StringValue"/> is <c>instance|type</c>, then <c>;</c>, the group id, <c>;</c> and the
    /// bound category ids comma separated; restored with <c>ReInsert</c>), <c>globalValue</c> (the element is a global parameter;
    /// the value is in the typed fields, ignored while a formula drives it), <c>globalFormula</c> (formula in
    /// <see cref="UndoOperation.StringValue"/>, empty for none) or <c>association</c> (the element owns a parameter whose key is
    /// in <see cref="UndoOperation.StringValue"/>; <see cref="UndoOperation.ElementIdValue"/> is the global parameter it was
    /// associated with before, or -1 for none).
    /// </summary>
    RestoreParameterDefinition,

    /// <summary>
    /// Restore the definition of a schedule (fields with their headings, visibility, widths, alignment and totals, filters, sort
    /// keys, itemize and grand totals): the element is the schedule view and <see cref="UndoOperation.StringValue"/> holds the state
    /// captured before the change, as JSON.
    /// </summary>
    RestoreScheduleDefinition,

    /// <summary>
    /// Dissolve a group or an assembly created by the original action (its members stay in the model):
    /// <see cref="UndoOperation.ParameterKey"/> is <c>group</c> (<c>Group.UngroupMembers</c>) or <c>assembly</c>
    /// (<c>AssemblyInstance.Disassemble</c>). The type created with it is listed among the created elements and deleted afterwards.
    /// </summary>
    DissolveContainer,

    /// <summary>
    /// Restore the connectivity of MEP elements, selected by <see cref="UndoOperation.ParameterKey"/>: <c>disconnect</c> (the element and
    /// <see cref="UndoOperation.ElementIdValue"/> were connected by the call; <see cref="UndoOperation.StringValue"/> is <c>connectorId;connectorId</c>,
    /// first connector on the element, second on the other element), <c>systemType</c> (the element is a duct or a pipe;
    /// <see cref="UndoOperation.ElementIdValue"/> is its previous system type), <c>systemAdd</c> (the element is a system;
    /// StringValue lists the element ids added by the call, comma separated, to be removed again) or <c>systemRemove</c> (the element is a
    /// system; StringValue lists <c>elementId:connectorId</c> pairs, comma separated, that the call removed and that are added again),
    /// <c>deleteFitting</c> (the element is a fitting inserted by the call: it is deleted first, before the lines of the curves recorded
    /// with <see cref="SetLocationLine"/> are restored).
    /// A marker without key only lets conflicts be detected on an element.
    /// </summary>
    RestoreMepConnectivity,

    /// <summary>
    /// Restore the force and moment vectors of a structural load (point, line or area load): the element is the load and
    /// <see cref="UndoOperation.StringValue"/> holds the vectors captured before the change, as JSON (internal Revit units).
    /// </summary>
    RestoreStructuralLoad,

    /// <summary>
    /// Restore a line style (a subcategory of Lines) or a line pattern, selected by <see cref="UndoOperation.ParameterKey"/>:
    /// <c>color</c> (<see cref="UndoOperation.IntValue"/> packed 0xRRGGBB), <c>weight</c> (IntValue, projection line weight),
    /// <c>pattern</c> (<see cref="UndoOperation.ElementIdValue"/>, the projection line pattern id), <c>name</c> (<see cref="UndoOperation.StringValue"/>),
    /// <c>create</c> (the line style was created by the call: the subcategory is deleted) on the graphics style of the line style, or
    /// <c>segments</c> on a line pattern (StringValue is <c>kind:length</c> pairs, lengths in internal feet, separated by <c>;</c>).
    /// </summary>
    RestoreLineStyle,
}

/// <summary>Typed storage kind of a captured parameter value (internal Revit representation).</summary>
public enum UndoValueKind
{
    /// <summary>No value (not applicable for this operation kind).</summary>
    None,

    /// <summary>Text value.</summary>
    Text,

    /// <summary>32-bit whole number value.</summary>
    WholeNumber,

    /// <summary>Real number value in Revit internal units.</summary>
    RealNumber,

    /// <summary>64-bit Revit ElementId value (<c>-1</c> for invalid/none).</summary>
    ElementId,

    /// <summary>The parameter had no value (<c>Parameter.HasValue</c> was false): it is cleared again when Revit allows it.</summary>
    Unset,
}

/// <summary>One element created by a write call, stored by both numeric id and stable unique id.</summary>
/// <param name="ElementId">64-bit element id at commit time.</param>
/// <param name="UniqueId">Stable Revit <c>Element.UniqueId</c>.</param>
public sealed record UndoCreatedElement(long ElementId, string UniqueId);

/// <summary>One inverse operation capturing the before-state of an element prior to modification.</summary>
/// <param name="ElementId">64-bit id of the modified element.</param>
/// <param name="UniqueId">Stable Revit <c>Element.UniqueId</c>.</param>
/// <param name="Kind">Inverse operation kind.</param>
/// <param name="ParameterKey">Built-in parameter name, shared GUID, or display name for <see cref="UndoOperationKind.SetParameter"/>.</param>
/// <param name="IsTypeParameter">True when <see cref="ParameterKey"/> targets the element's type.</param>
/// <param name="ValueKind">Storage kind of the captured value.</param>
/// <param name="StringValue">Captured string value, if any.</param>
/// <param name="IntValue">Captured integer value, if any.</param>
/// <param name="DoubleValue">Captured double value in Revit internal units, if any.</param>
/// <param name="ElementIdValue">Captured 64-bit ElementId value, if any.</param>
/// <param name="PointA">First 3D point [x, y, z] in internal feet (line start or location point).</param>
/// <param name="PointB">Second 3D point [x, y, z] in internal feet (line end).</param>
public sealed record UndoOperation(
    long ElementId,
    string UniqueId,
    UndoOperationKind Kind,
    string? ParameterKey = null,
    bool IsTypeParameter = false,
    UndoValueKind ValueKind = UndoValueKind.None,
    string? StringValue = null,
    int? IntValue = null,
    double? DoubleValue = null,
    long? ElementIdValue = null,
    double[]? PointA = null,
    double[]? PointB = null);

/// <summary>
/// Persisted record of inverse operations for one committed BIMproxy write call
/// (docs/adr/0008-undo-strategy.md, docs/adr/0020-write-pipeline.md §7).
/// </summary>
public sealed record UndoRecord
{
    /// <summary>Gets the correlation id of the original committed write call.</summary>
    public required string CallId { get; init; }

    /// <summary>Gets the MCP tool name of the original write call.</summary>
    public required string Tool { get; init; }

    /// <summary>Gets the target document id.</summary>
    public required string DocumentId { get; init; }

    /// <summary>Gets the <c>modelVersion</c> token immediately after the write committed.</summary>
    public required string PostModelVersion { get; init; }

    /// <summary>
    /// Gets the open generation of the document when the write committed (a closed and reopened document is another generation);
    /// null for records saved before generations existed.
    /// </summary>
    public string? OpenGeneration { get; init; }

    /// <summary>Gets the UTC timestamp when the write committed.</summary>
    public required DateTimeOffset CreatedAtUtc { get; init; }

    /// <summary>Gets elements created by the call (deleted when undone).</summary>
    public IReadOnlyList<UndoCreatedElement> CreatedElements { get; init; } = [];

    /// <summary>Gets inverse operations for modified values (applied in reverse order when undone).</summary>
    public IReadOnlyList<UndoOperation> Operations { get; init; } = [];

    /// <summary>Gets ids of elements deleted by the call (non-empty marks the action non-restorable).</summary>
    public IReadOnlyList<long> DeletedElementIds { get; init; } = [];

    /// <summary>Gets a value indicating whether this call has already been undone.</summary>
    public bool IsUndone { get; init; }

    /// <summary>Gets the UTC timestamp when this call was undone, or null.</summary>
    public DateTimeOffset? UndoneAtUtc { get; init; }

    /// <summary>Gets the call id of the undo action that reversed this call, or null.</summary>
    public string? UndoneByCallId { get; init; }

    /// <summary>Gets a value indicating whether automatic undo is available for this record.</summary>
    public bool CanUndo =>
        !IsUndone
        && DeletedElementIds.Count == 0
        && (CreatedElements.Count > 0 || Operations.Count > 0);

    /// <summary>Returns all distinct 64-bit element ids touched by this record, sorted ascending.</summary>
    /// <returns>Sorted distinct element ids.</returns>
    public IReadOnlyList<long> GetAllAffectedElementIds()
    {
        var ids = new HashSet<long>();
        for (int i = 0; i < CreatedElements.Count; i++)
        {
            _ = ids.Add(CreatedElements[i].ElementId);
        }

        for (int i = 0; i < Operations.Count; i++)
        {
            _ = ids.Add(Operations[i].ElementId);
        }

        for (int i = 0; i < DeletedElementIds.Count; i++)
        {
            _ = ids.Add(DeletedElementIds[i]);
        }

        long[] sorted = ids.ToArray();
        Array.Sort(sorted);
        return sorted;
    }
}

/// <summary>Result of evaluating whether an <see cref="UndoRecord"/> can safely be undone right now.</summary>
/// <param name="CanUndo">True when safe to apply inverse operations.</param>
/// <param name="ReasonCode">Machine-readable refusal reason when <paramref name="CanUndo"/> is false.</param>
/// <param name="Message">Technical explanation suitable for <c>undo_conflict</c>.</param>
/// <param name="ConflictingElementIds">Ids of elements modified after the original action, if any.</param>
public sealed record UndoConflictCheck(
    bool CanUndo,
    string? ReasonCode,
    string? Message,
    IReadOnlyList<long> ConflictingElementIds);

/// <summary>
/// Pure conflict detection rules for undo after the fact (docs/adr/0008-undo-strategy.md, ADR 0020 §7).
/// </summary>
public static class UndoConflictEvaluator
{
    /// <summary>Standard hint attached to every <c>undo_conflict</c> refusal.</summary>
    public const string CtrlZHint = "Use native Ctrl+Z in Revit to undo this change safely if needed.";

    /// <summary>Evaluates whether <paramref name="record"/> can be safely undone on <paramref name="targetDocumentId"/>.</summary>
    /// <param name="record">Stored undo record for the requested call id, or null when unknown.</param>
    /// <param name="targetDocumentId">Document id currently targeted by the undo request.</param>
    /// <param name="changesAvailable">Whether the document change log still has full history since <see cref="UndoRecord.PostModelVersion"/>.</param>
    /// <param name="changesSinceCommit">Merged document changes strictly after the original commit, when available.</param>
    /// <param name="currentOpenGeneration">Open generation of the target document now; null when unknown.</param>
    /// <returns>The conflict check outcome.</returns>
    public static UndoConflictCheck Evaluate(
        UndoRecord? record,
        string targetDocumentId,
        bool changesAvailable,
        MergedChanges? changesSinceCommit,
        string? currentOpenGeneration = null)
    {
        if (record is null)
        {
            return new UndoConflictCheck(
                CanUndo: false,
                ReasonCode: "not_found",
                Message: "No undo record exists for this call id; use native Ctrl+Z in Revit if the action is still on the undo stack.",
                ConflictingElementIds: Array.Empty<long>());
        }

        if (!string.Equals(record.DocumentId, targetDocumentId, StringComparison.Ordinal))
        {
            return new UndoConflictCheck(
                CanUndo: false,
                ReasonCode: "wrong_document",
                Message: "This call targeted a different Revit document; switch to that document or use native Ctrl+Z in Revit.",
                ConflictingElementIds: Array.Empty<long>());
        }

        if (record.OpenGeneration is not null
            && currentOpenGeneration is not null
            && !string.Equals(record.OpenGeneration, currentOpenGeneration, StringComparison.Ordinal))
        {
            return new UndoConflictCheck(
                CanUndo: false,
                ReasonCode: "document_reopened",
                Message: "The document was closed and opened again since this action, so conflicts cannot be ruled out; use native Ctrl+Z in Revit if the action is still on the undo stack.",
                ConflictingElementIds: Array.Empty<long>());
        }

        if (record.IsUndone)
        {
            return new UndoConflictCheck(
                CanUndo: false,
                ReasonCode: "already_undone",
                Message: "This action has already been undone; use native Ctrl+Z / Ctrl+Y in Revit for further stack changes.",
                ConflictingElementIds: Array.Empty<long>());
        }

        if (record.DeletedElementIds.Count > 0)
        {
            return new UndoConflictCheck(
                CanUndo: false,
                ReasonCode: "contains_deletions",
                Message: string.Format(
                    CultureInfo.InvariantCulture,
                    "This action deleted {0} element(s), which cannot be restored reliably by inverse operations; use native Ctrl+Z in Revit.",
                    record.DeletedElementIds.Count),
                ConflictingElementIds: record.DeletedElementIds);
        }

        if (record.CreatedElements.Count == 0 && record.Operations.Count == 0)
        {
            return new UndoConflictCheck(
                CanUndo: false,
                ReasonCode: "no_changes",
                Message: "This action made no reversible changes to the model.",
                ConflictingElementIds: Array.Empty<long>());
        }

        if (!changesAvailable || changesSinceCommit is null)
        {
            return new UndoConflictCheck(
                CanUndo: false,
                ReasonCode: "history_unavailable",
                Message: "Document change history since this action is no longer available in this Revit session, so conflicts cannot be ruled out; use native Ctrl+Z in Revit.",
                ConflictingElementIds: Array.Empty<long>());
        }

        var subsequentTouched = new HashSet<long>();
        for (int i = 0; i < changesSinceCommit.Added.Count; i++)
        {
            _ = subsequentTouched.Add(changesSinceCommit.Added[i]);
        }

        for (int i = 0; i < changesSinceCommit.Modified.Count; i++)
        {
            _ = subsequentTouched.Add(changesSinceCommit.Modified[i]);
        }

        for (int i = 0; i < changesSinceCommit.Deleted.Count; i++)
        {
            _ = subsequentTouched.Add(changesSinceCommit.Deleted[i]);
        }

        IReadOnlyList<long> affected = record.GetAllAffectedElementIds();
        var conflicts = new List<long>();
        for (int i = 0; i < affected.Count; i++)
        {
            if (subsequentTouched.Contains(affected[i]))
            {
                conflicts.Add(affected[i]);
            }
        }

        if (conflicts.Count > 0)
        {
            return new UndoConflictCheck(
                CanUndo: false,
                ReasonCode: "modified_after_action",
                Message: string.Format(
                    CultureInfo.InvariantCulture,
                    "{0} element(s) affected by this action were modified or deleted afterwards; automatic undo was refused to prevent data loss. Use native Ctrl+Z in Revit.",
                    conflicts.Count),
                ConflictingElementIds: conflicts);
        }

        return new UndoConflictCheck(
            CanUndo: true,
            ReasonCode: null,
            Message: null,
            ConflictingElementIds: Array.Empty<long>());
    }
}

/// <summary>
/// Pure rule that tells the change entries of BIMproxy itself from the changes of the user, for the conflict check of an undo
/// (ADR 0032, section 3). A transaction group of BIMproxy is named <c>BIMproxy: &lt;tool&gt; #&lt;callId&gt;</c>.
/// </summary>
public static class UndoEntryRules
{
    /// <summary>Name prefix of the transaction group of an undo by call id.</summary>
    public const string UndoPrefix = "BIMproxy: undo #";

    /// <summary>Name prefix of the transaction group of an undo of the whole pending set.</summary>
    public const string UndoPendingPrefix = "BIMproxy: undo pending #";

    /// <summary>Returns true for the name of a BIMproxy undo group, in both forms.</summary>
    /// <param name="transactionName">Transaction group name.</param>
    /// <returns>True for an undo group.</returns>
    public static bool IsUndoGroupName(string transactionName) =>
        transactionName.StartsWith(UndoPrefix, StringComparison.Ordinal)
        || transactionName.StartsWith(UndoPendingPrefix, StringComparison.Ordinal);

    /// <summary>
    /// Returns true when every transaction of a change entry is a BIMproxy undo group, a BIMproxy action that was undone, or a
    /// BIMproxy action whose call id is in <paramref name="ignoredCallIds"/> (the later entries of the same pending set).
    /// Anything else, including an entry without a name, is a change of the user.
    /// </summary>
    /// <param name="transactionNames">Transaction names of one change entry.</param>
    /// <param name="ignoredCallIds">Call ids whose changes do not count; may be empty.</param>
    /// <param name="isUndone">Tells whether the action of a call id was undone.</param>
    /// <returns>True when the entry is ignored by the conflict check.</returns>
    public static bool IsIgnorableEntry(
        IReadOnlyList<string> transactionNames,
        ISet<string> ignoredCallIds,
        Func<string, bool> isUndone)
    {
        if (transactionNames.Count == 0)
        {
            return false;
        }

        foreach (string name in transactionNames)
        {
            int hash = name.LastIndexOf(" #", StringComparison.Ordinal);
            if (!name.StartsWith("BIMproxy: ", StringComparison.Ordinal) || hash < 0)
            {
                return false;
            }

            if (IsUndoGroupName(name))
            {
                continue;
            }

            string callId = name.Substring(hash + 2);
            if (!ignoredCallIds.Contains(callId) && !isUndone(callId))
            {
                return false;
            }
        }

        return true;
    }
}

/// <summary>Persistence abstraction for per-call <see cref="UndoRecord"/> entries.</summary>
public interface IUndoStore
{
    /// <summary>Raised after an undo record is marked undone (carries the undone <c>callId</c>).</summary>
    event EventHandler<string>? Undone;

    /// <summary>Stores a committed write call's undo record.</summary>
    /// <param name="record">The undo record.</param>
    void Save(UndoRecord record);

    /// <summary>Looks up a stored undo record by its original <paramref name="callId"/>.</summary>
    /// <param name="callId">Original write call id.</param>
    /// <returns>The record, or null when none exists.</returns>
    UndoRecord? TryGet(string callId);

    /// <summary>Marks <paramref name="callId"/> as undone if not already undone.</summary>
    /// <param name="callId">Original write call id.</param>
    /// <param name="undoneByCallId">Call id of the undo action.</param>
    /// <param name="undoneAtUtc">UTC timestamp of the undo.</param>
    /// <returns>True when the state transitioned to undone; false when not found or already undone.</returns>
    bool TryMarkUndone(string callId, string undoneByCallId, DateTimeOffset undoneAtUtc);
}

/// <summary>Thread-safe in-memory <see cref="IUndoStore"/> for tests and in-memory fallback mode.</summary>
public sealed class InMemoryUndoStore : IUndoStore
{
    private readonly ConcurrentDictionary<string, UndoRecord> _records = new(StringComparer.Ordinal);

    /// <inheritdoc />
    public event EventHandler<string>? Undone;

    /// <inheritdoc />
    public void Save(UndoRecord record)
    {
        if (record is null)
        {
            throw new ArgumentNullException(nameof(record));
        }

        _records[record.CallId] = record;
    }

    /// <inheritdoc />
    public UndoRecord? TryGet(string callId)
    {
        if (string.IsNullOrEmpty(callId))
        {
            return null;
        }

        return _records.TryGetValue(callId, out UndoRecord? record) ? record : null;
    }

    /// <inheritdoc />
    public bool TryMarkUndone(string callId, string undoneByCallId, DateTimeOffset undoneAtUtc)
    {
        if (string.IsNullOrEmpty(callId))
        {
            return false;
        }

        while (_records.TryGetValue(callId, out UndoRecord? existing))
        {
            if (existing.IsUndone)
            {
                return false;
            }

            UndoRecord updated = existing with
            {
                IsUndone = true,
                UndoneByCallId = undoneByCallId,
                UndoneAtUtc = undoneAtUtc,
            };

            if (_records.TryUpdate(callId, updated, existing))
            {
                Undone?.Invoke(this, callId);
                return true;
            }
        }

        return false;
    }
}

/// <summary>Outcome of an undo action triggered from the BIMproxy History UI.</summary>
/// <param name="Succeeded">True when the undo committed cleanly.</param>
/// <param name="ErrorCode">Optional BIMproxy error code when failed (for example <c>undo_conflict</c>).</param>
/// <param name="Message">Optional technical failure message.</param>
public sealed record UndoUiOutcome(bool Succeeded, string? ErrorCode = null, string? Message = null);

/// <summary>Dispatches a user-initiated undo from the BIMproxy History detail pane onto Revit.</summary>
public interface IUndoActionRunner
{
    /// <summary>Undoes the committed write call identified by <paramref name="callId"/>.</summary>
    /// <param name="callId">Original write call id.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Outcome of the undo operation.</returns>
    Task<UndoUiOutcome> UndoAsync(string callId, CancellationToken cancellationToken);

    /// <summary>Undoes every pending write of the AI on <paramref name="documentId"/> together (<c>undo_action</c> with <c>scope: "pending"</c>).</summary>
    /// <param name="documentId">Document id of the pending set.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Outcome of the undo operation.</returns>
    Task<UndoUiOutcome> UndoPendingAsync(string documentId, CancellationToken cancellationToken);
}
