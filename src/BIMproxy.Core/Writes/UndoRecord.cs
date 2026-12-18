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
    /// Restore one piece of a view's graphics (a filter, element or category overrides, view range, crop region),
    /// captured as JSON in <see cref="UndoOperation.StringValue"/> under the key <see
    /// cref="UndoOperation.ParameterKey"/>.
    /// </summary>
    RestoreViewGraphics,

    /// <summary>
    /// Undo a move, rotation or mirror of a set of elements, applied once to the whole set (hosted elements follow
    /// their host): <see cref="UndoOperation.ParameterKey"/> is <c>move</c> (<see cref="UndoOperation.PointA"/> is
    /// the inverse translation), <c>rotate</c> (PointA is a point of the vertical axis, <see
    /// cref="UndoOperation.DoubleValue"/> the inverse angle in radians) or <c>mirror</c> (PointA and PointB define
    /// the vertical plane); <see cref="UndoOperation.StringValue"/> lists the element ids, comma separated.
    /// </summary>
    TransformElements,

    /// <summary>Restore <c>Element.Pinned</c> (<see cref="UndoOperation.IntValue"/> 1 or 0).</summary>
    SetPinned,

    /// <summary>
    /// Restore the join between two elements: <see cref="UndoOperation.ElementId"/> and <see
    /// cref="UndoOperation.ElementIdValue"/> are the pair, <see cref="UndoOperation.IntValue"/> the inverse action to
    /// apply.
    /// </summary>
    JoinGeometry,

    /// <summary>
    /// Restore one value of a revision or of a sheet's revisions: <see cref="UndoOperation.ParameterKey"/> is
    /// <c>description</c>, <c>date</c>, <c>issuedBy</c> or <c>issuedTo</c> (value in <see
    /// cref="UndoOperation.StringValue"/>), <c>issued</c> (<see cref="UndoOperation.IntValue"/> 1 or 0), or
    /// <c>sheet</c>.
    /// </summary>
    RestoreRevisions,

    /// <summary>
    /// Restore one aspect of a material, of a material asset or of a material assignment, named by <see
    /// cref="UndoOperation.ParameterKey"/>: <c>color</c> (<see cref="UndoOperation.IntValue"/> packed 0xRRGGBB, -1
    /// for none), <c>transparency</c>, <c>shininess</c>, <c>smoothness</c>, <c>useRender</c> (IntValue), <c>class</c>
    /// (StringValue), <c>surfacePattern</c>, <c>cutPattern</c>, <c>appearanceAsset</c>, <c>thermalAsset</c>,
    /// <c>structuralAsset</c> (<see cref="UndoOperation.ElementIdValue"/>, -1 for none), <c>thermal.conductivity</c>,
    /// <c>thermal.specificHeat</c>, <c>thermal.density</c>, <c>thermal.emissivity</c>, <c>structural.density</c>
    /// (<see cref="UndoOperation.DoubleValue"/>, internal units, on the property set element), <c>layer:N</c>
    /// (material of layer N of the compound structure of a type, ElementIdValue) or <c>paint:N</c>.
    /// </summary>
    RestoreMaterial,
    /// <summary>
    /// Restore a parameter definition, selected by <see cref="UndoOperation.ParameterKey"/>: <c>binding</c> (the
    /// element is the project parameter; <see cref="UndoOperation.StringValue"/> is <c>instance|type</c>, then
    /// <c>;</c>, the group id, <c>;</c> and the bound category ids comma separated; restored with <c>ReInsert</c>),
    /// <c>globalValue</c> (the element is a global parameter; the value is in the typed fields, ignored while a
    /// formula drives it), <c>globalFormula</c> (formula in <see cref="UndoOperation.StringValue"/>, empty for none)
    /// or <c>association</c>.
    /// </summary>
    RestoreParameterDefinition,

    /// <summary>
    /// Restore the definition of a schedule (fields with their headings, visibility, widths, alignment and totals,
    /// filters, sort keys, itemize and grand totals): the element is the schedule view and <see
    /// cref="UndoOperation.StringValue"/> holds the state captured before the change, as JSON.
    /// </summary>
    RestoreScheduleDefinition,

    /// <summary>
    /// Dissolve a group or an assembly created by the original action (its members stay in the model): <see
    /// cref="UndoOperation.ParameterKey"/> is <c>group</c> (<c>Group.UngroupMembers</c>) or <c>assembly</c>.
    /// </summary>
    DissolveContainer,

    /// <summary>
    /// Restore the connectivity of MEP elements, selected by <see cref="UndoOperation.ParameterKey"/>:
    /// <c>disconnect</c> (the element and <see cref="UndoOperation.ElementIdValue"/> were connected by the call; <see
    /// cref="UndoOperation.StringValue"/> is <c>connectorId;connectorId</c>, first connector on the element, second
    /// on the other element), <c>systemType</c> (the element is a duct or a pipe; <see
    /// cref="UndoOperation.ElementIdValue"/> is its previous system type), <c>systemAdd</c> (the element is a system;
    /// StringValue lists the element ids added by the call, comma separated, to be removed again) or
    /// <c>systemRemove</c> (the element is a system; StringValue lists <c>elementId:connectorId</c> pairs, comma
    /// separated, that the call removed and that are added again), <c>deleteFitting</c>, and the keys of the MEP editing tools
    /// (breaks, insulation, routing rules, zones, circuits, panel slots; listed in <c>MepEditUndo</c>).
    /// </summary>
    RestoreMepConnectivity,

    /// <summary>
    /// Restore the force and moment vectors of a structural load (point, line or area load): the element is the load
    /// and <see cref="UndoOperation.StringValue"/> holds the vectors captured before the change, as JSON.
    /// </summary>
    RestoreStructuralLoad,

    /// <summary>
    /// Restore a line style (a subcategory of Lines) or a line pattern, selected by <see
    /// cref="UndoOperation.ParameterKey"/>: <c>color</c> (<see cref="UndoOperation.IntValue"/> packed 0xRRGGBB),
    /// <c>weight</c> (IntValue, projection line weight), <c>pattern</c> (<see cref="UndoOperation.ElementIdValue"/>,
    /// the projection line pattern id), <c>name</c> (<see cref="UndoOperation.StringValue"/>), <c>create</c> (the
    /// line style was created by the call: the subcategory is deleted) on the graphics style of the line style, or
    /// <c>segments</c> on a line pattern.
    /// </summary>
    RestoreLineStyle,

    /// <summary>
    /// Restore the location curve or the attachments of a wall, selected by <see cref="UndoOperation.ParameterKey"/>:
    /// <c>curve</c> (<see cref="UndoOperation.PointA"/> and <see cref="UndoOperation.PointB"/> are the ends, <see
    /// cref="UndoOperation.StringValue"/> is a point <c>x;y;z</c> an arc passes through, empty for a line; internal
    /// feet), <c>attachTop</c> or <c>attachBase</c> (<see cref="UndoOperation.StringValue"/> lists, comma separated, the
    /// ids the wall was attached to before; the others are detached and these are attached again), or
    /// <c>joinStart</c> or <c>joinEnd</c> (<see cref="UndoOperation.IntValue"/> 1 when joins were allowed at that end before).
    /// </summary>
    RestoreWallState,

    /// <summary>
    /// Restore the points of a toposolid: <see cref="UndoOperation.StringValue"/> holds the vertices of the top before the
    /// change as <c>x,y,z;x,y,z</c> in internal feet, or nothing when the shape was not editable yet (the shape is reset).
    /// </summary>
    RestoreToposolidPoints,

    /// <summary>
    /// Put back grid lines, mullions and panel types a curtain wall edit removed: the element is the curtain wall and
    /// <see cref="UndoOperation.StringValue"/> holds a <c>CurtainRemovalSnapshot</c> (positions, mullion types, panel types).
    /// </summary>
    RestoreCurtainGrid,

    /// <summary>
    /// Restore a cut between two elements: <see cref="UndoOperation.ElementId"/> is the element cut, <see
    /// cref="UndoOperation.ElementIdValue"/> the cutter and <see cref="UndoOperation.IntValue"/> the inverse action
    /// (remove or add a solid cut, a void instance cut or an excavation of a toposolid).
    /// </summary>
    CutGeometry,

    /// <summary>
    /// Draw the loops of a sketch again (floor, ceiling, footprint roof or wall profile) in a sketch edit: <see
    /// cref="UndoOperation.StringValue"/> holds the curves of each loop, with the slope of each roof edge, as JSON (internal
    /// feet).
    /// </summary>
    RestoreSketch,

    /// <summary>
    /// Make a footprint roof again after <c>edit_sketch</c> replaced it: <see cref="UndoOperation.ElementId"/> is the roof that
    /// replaced it (deleted with the created elements), <see cref="UndoOperation.StringValue"/> a JSON snapshot of the old roof
    /// (type, level, offset, loops with slopes, parameters, attached walls).
    /// </summary>
    RecreateRoof,

    /// <summary>
    /// Restore the layers of a wall, floor, roof or ceiling type: the element is the type and <see
    /// cref="UndoOperation.StringValue"/> holds the <c>LayerAssembly</c> before the change.
    /// </summary>
    RestoreLayers,

    /// <summary>
    /// Restore what a phase filter shows: <see cref="UndoOperation.StringValue"/> holds the presentation of each phase
    /// status before the change, as written by <c>PhaseFilterPlanner.Encode</c>.
    /// </summary>
    RestorePhaseFilter,

    /// <summary>
    /// Restore the format of one measurable quantity of the project units: the element is the project information, <see
    /// cref="UndoOperation.ParameterKey"/> the full spec type id and <see cref="UndoOperation.StringValue"/> the format
    /// before the change, as written by <c>UnitFormatState.Encode</c>.
    /// </summary>
    RestoreUnits,

    /// <summary>
    /// Restore a fill pattern, selected by <see cref="UndoOperation.ParameterKey"/>: <c>name</c> (<see
    /// cref="UndoOperation.StringValue"/> is the previous name) or <c>definition</c> (StringValue is the previous target,
    /// orientation and grids, as written by <c>FillPatternSupport.Encode</c>).
    /// </summary>
    RestoreFillPattern,

    /// <summary>
    /// Undo an alignment of <c>align_face</c>: <see cref="UndoOperation.ElementIdValue"/> is the alignment dimension the call made
    /// (-1 when none, deleted first), <see cref="UndoOperation.PointA"/> the translation that moves the element back (internal feet).
    /// </summary>
    RestoreAlignment,

    /// <summary>
    /// Restore the shape of a floor, roof or toposolid: <see cref="UndoOperation.IntValue"/> is 1 when its shape was editable,
    /// <see cref="UndoOperation.StringValue"/> holds the points and the drawn creases as written by <c>SlabShapeSupport.Capture</c>.
    /// </summary>
    RestoreSlabShape,

    /// <summary>
    /// Restore a grid, selected by <see cref="UndoOperation.ParameterKey"/>: <c>extents</c> (<see cref="UndoOperation.PointA"/> holds
    /// bottom and top, internal feet) or <c>view</c> (<see cref="UndoOperation.StringValue"/> holds the extent types, 2D curve and
    /// bubbles in one view, as written by <c>GridUndo.CaptureView</c>).
    /// </summary>
    RestoreGrid,

    /// <summary>
    /// Restore one energy setting of the project: the element is the energy data settings, <see
    /// cref="UndoOperation.ParameterKey"/> the setting name and <see cref="UndoOperation.StringValue"/> its value before the
    /// change, in the text form the setting is read in.
    /// </summary>
    RestoreEnergySettings,

    /// <summary>
    /// Restore a setting of the document, selected by <see cref="UndoOperation.ParameterKey"/>: <c>areaVolume</c> and
    /// <c>revisionNumbering</c> (the element is the project information, <see cref="UndoOperation.StringValue"/> the settings
    /// before the change) or <c>colorFill</c> (the element is the color fill scheme, StringValue its state as JSON).
    /// </summary>
    RestoreDocumentSettings,

    /// <summary>
    /// Restore a family parameter, a family type or an association in a family document: <see cref="UndoOperation.StringValue"/>
    /// holds a <c>FamilyUndoStep</c> (by names: family parameters and types are not elements); the element is the family of
    /// the document, or the element whose parameter was associated.
    /// </summary>
    RestoreFamily,

    /// <summary>
    /// Restore the properties of an analytical member or panel: the element is the analytical element and <see
    /// cref="UndoOperation.StringValue"/> holds the state before the change, as written by <c>AnalyticalState.Encode</c>.
    /// </summary>
    RestoreAnalytical,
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
public sealed record UndoCreatedElement(long ElementId, string UniqueId);

/// <summary>One inverse operation capturing the before-state of an element prior to modification.</summary>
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
/// Persisted inverse operations of one committed write call (ADR 0008, ADR 0020 §7).
/// Recorded before the write modifies an element; an undo is refused when the elements changed since.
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
    /// Gets the open generation of the document when the write committed (a closed and reopened document is another
    /// generation); null for records saved before generations existed.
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

    /// <summary>Whether this call has already been undone.</summary>
    public bool IsUndone { get; init; }

    /// <summary>Gets the UTC timestamp when this call was undone, or null.</summary>
    public DateTimeOffset? UndoneAtUtc { get; init; }

    /// <summary>Gets the call id of the undo action that reversed this call, or null.</summary>
    public string? UndoneByCallId { get; init; }

    /// <summary>Whether automatic undo is available for this record.</summary>
    public bool CanUndo =>
        !IsUndone
        && DeletedElementIds.Count == 0
        && (CreatedElements.Count > 0 || Operations.Count > 0);

    /// <summary>Returns all distinct 64-bit element ids touched by this record, sorted ascending.</summary>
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
public sealed record UndoConflictCheck(
    bool CanUndo,
    string? ReasonCode,
    string? Message,
    IReadOnlyList<long> ConflictingElementIds);

/// <summary>Pure conflict detection rules for undo after the fact (docs/adr/0008-undo-strategy.md, ADR 0020 §7).</summary>
public static class UndoConflictEvaluator
{
    /// <summary>Standard hint attached to every <c>undo_conflict</c> refusal.</summary>
    public const string CtrlZHint = "Use native Ctrl+Z in Revit to undo this change safely if needed.";

    /// <summary>Evaluates whether <paramref name="record"/> can be safely undone on <paramref name="targetDocumentId"/>.</summary>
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
/// Pure rule that tells the change entries of BIMproxy itself from the changes of the user, for the conflict check of
/// an undo.
/// </summary>
public static class UndoEntryRules
{
    /// <summary>Name prefix of the transaction group of an undo by call id.</summary>
    public const string UndoPrefix = "BIMproxy: undo #";

    /// <summary>Name prefix of the transaction group of an undo of the whole pending set.</summary>
    public const string UndoPendingPrefix = "BIMproxy: undo pending #";

    /// <summary>Returns true for the name of a BIMproxy undo group, in both forms.</summary>
    public static bool IsUndoGroupName(string transactionName) =>
        transactionName.StartsWith(UndoPrefix, StringComparison.Ordinal)
        || transactionName.StartsWith(UndoPendingPrefix, StringComparison.Ordinal);

    /// <summary>
    /// Returns true when every transaction of a change entry is a BIMproxy undo group, a BIMproxy action that was
    /// undone, or a BIMproxy action whose call id is in <paramref name="ignoredCallIds"/>.
    /// </summary>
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
    void Save(UndoRecord record);

    /// <summary>Looks up a stored undo record by its original <paramref name="callId"/>.</summary>
    UndoRecord? TryGet(string callId);

    /// <summary>Marks <paramref name="callId"/> as undone if not already undone.</summary>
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
public sealed record UndoUiOutcome(bool Succeeded, string? ErrorCode = null, string? Message = null);

/// <summary>Dispatches a user-initiated undo from the BIMproxy History detail pane onto Revit.</summary>
public interface IUndoActionRunner
{
    /// <summary>Undoes the committed write call identified by <paramref name="callId"/>.</summary>
    Task<UndoUiOutcome> UndoAsync(string callId, CancellationToken cancellationToken);

    /// <summary>Undoes every pending write of the AI on <paramref name="documentId"/> together.</summary>
    Task<UndoUiOutcome> UndoPendingAsync(string documentId, CancellationToken cancellationToken);
}
