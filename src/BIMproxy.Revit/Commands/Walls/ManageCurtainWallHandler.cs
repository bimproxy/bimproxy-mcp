// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Walls;
using BIMproxy.Core.Content;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Geometry;
using BIMproxy.Core.Privacy;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Walls;

/// <summary>
/// Handler for <c>manage_curtain_wall</c> (architecture, Write): the layout, grid lines, panels and mullions of one
/// curtain wall, in one transaction and one undo, answering with the grid as Revit holds it.
/// </summary>
public sealed class ManageCurtainWallHandler : RevitWriteHandler<ManageCurtainWallRequest, ManageCurtainWallResult>
{
    private const string ReplacedReason = "a panel was replaced or a mullion unlocked: use Ctrl+Z in Revit";

    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    public ManageCurtainWallHandler(ToolHandlerServices services, ModelTextFactory text)
        : base(services)
    {
        _text = text ?? throw new ArgumentNullException(nameof(text));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => CurtainWallTools.ManageCurtainWall;

    /// <inheritdoc />
    protected override JsonTypeInfo<ManageCurtainWallRequest> RequestTypeInfo => ContractsJsonContext.Default.ManageCurtainWallRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<WriteResult<ManageCurtainWallResult>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseWriteResultManageCurtainWallResult;

    /// <inheritdoc />
    protected override UnitsInfo? Units => UnitsInfo.MetresProject;

    /// <inheritdoc />
    protected override WritePlan Plan(WriteContext<ManageCurtainWallRequest> context)
    {
        CurtainPlan plan = CurtainWallPlanner.Plan(context.Document.Document, context.Request);
        long[] removedLines = [.. plan.Steps.Where(static s => s.Op == CurtainOperations.RemoveGridLines).SelectMany(static s => s.Ids)];
        return new WritePlan(
            plan.CreateCount,
            plan.ModifyCount,
            plan.DeleteCount,
            DeletedElementKinds.None,
            string.Format(CultureInfo.InvariantCulture, "Curtain wall: {0} operation(s).", plan.Steps.Count),
            OwnDeleteCount: context.CountOwn(removedLines));
    }

    /// <inheritdoc />
    protected override ManageCurtainWallResult Apply(WriteContext<ManageCurtainWallRequest> context)
    {
        Document document = context.Document.Document;
        CurtainPlan plan = CurtainWallPlanner.Plan(document, context.Request);
        var state = new ApplyState();
        context.HandlerState = state;

        return context.Transaction("BIMproxy: curtain wall", () =>
        {
            Wall wall = plan.Wall.Wall;
            var outcomes = new List<CurtainOperationOutcome>(plan.Steps.Count);
            foreach (CurtainStep step in plan.Steps)
            {
                try
                {
                    outcomes.Add(ApplyStep(context, document, wall, plan, step, state));
                }
                catch (Autodesk.Revit.Exceptions.ArgumentException ex)
                {
                    throw RevitRefusal(step, ErrorCodes.InvalidArguments, "Revit refused it", "Check the ids, positions and types. Nothing was changed.", ex);
                }
                catch (Autodesk.Revit.Exceptions.InvalidOperationException ex)
                {
                    throw RevitRefusal(step, ErrorCodes.RevitFailure, "Revit could not do it", "The wall may be in a state Revit does not allow for this change. Nothing was changed.", ex);
                }
            }

            document.Regenerate();
            CurtainWall after = CurtainWall.TryOpen(wall)
                ?? throw new BimproxyException(ErrorCodes.RevitFailure, "The wall is no longer a curtain wall after the change.", "Nothing was changed.");

            // Past 100 panels the read-back is cut to counts: the AI asks get_curtain_grid for a page.
            bool small = CurtainGridReader.PanelCount(after) <= CurtainWallTools.ReadBackPanelLimit;
            CurtainGridInfo grid = CurtainGridReader.Read(document, after, _text, small ? (0, int.MaxValue) : null, listMullions: small);
            return new ManageCurtainWallResult(outcomes, state.TypeChanged, state.Unpinned, grid);
        });
    }

    /// <inheritdoc />
    protected override UndoAvailability BuildUndoHook(WriteContext<ManageCurtainWallRequest> context, WriteChangeSnapshot changes)
    {
        if (context.IsDryRun)
        {
            return base.BuildUndoHook(context, changes);
        }

        return context.HandlerState is ApplyState { UndoRefusal: { } reason }
            ? UndoAvailability.Unavailable(reason)
            : base.BuildUndoHook(context, changes);
    }

    private static CurtainOperationOutcome ApplyStep(
        WriteContext<ManageCurtainWallRequest> context,
        Document document,
        Wall wall,
        CurtainPlan plan,
        CurtainStep step,
        ApplyState state)
    {
        // The wall is opened again for each operation: a type change or an earlier operation regenerates the grid, and Revit
        // only holds the new grid once the document is regenerated.
        document.Regenerate();
        CurtainWall current = CurtainWall.TryOpen(wall)
            ?? throw new BimproxyException(ErrorCodes.RevitFailure, "The wall is no longer a curtain wall.", "Nothing was changed.");

        switch (step.Op)
        {
            case CurtainOperations.SetLayout:
                SetLayout(context, wall, plan, state);
                return new CurtainOperationOutcome(step.Index, step.Op, 1);
            case CurtainOperations.AddGridLines:
                return AddLines(context, document, current, step, state);
            case CurtainOperations.RemoveGridLines:
                return RemoveLines(context, document, current, step, state);
            case CurtainOperations.SetPanels:
                return SetPanels(context, document, current, step, state);
            case CurtainOperations.SetMullions:
                return SetMullions(context, document, current, step, state);
            default:
                return RemoveMullions(context, document, current, step, state);
        }
    }

    // The layout lives in the wall type: the wall gets a copy that carries it, once for every set_layout of the request.
    private static void SetLayout(WriteContext<ManageCurtainWallRequest> context, Wall wall, CurtainPlan plan, ApplyState state)
    {
        if (state.LayoutApplied)
        {
            return;
        }

        state.LayoutApplied = true;
        WallType source = wall.WallType;
        CurtainLayoutSpec currentVertical = CurtainLayoutSupport.ReadOn(wall, true) ?? CurtainLayoutSpec.NoLines;
        CurtainLayoutSpec currentHorizontal = CurtainLayoutSupport.ReadOn(wall, false) ?? CurtainLayoutSpec.NoLines;
        CurtainLayoutSpec vertical = plan.Vertical ?? currentVertical;
        CurtainLayoutSpec horizontal = plan.Horizontal ?? currentHorizontal;
        if (vertical.SameAs(currentVertical) && horizontal.SameAs(currentHorizontal))
        {
            return;
        }

        // A change of the number of divisions alone is an instance parameter: the type does not change.
        bool typeChange = vertical.Kind != currentVertical.Kind
            || horizontal.Kind != currentHorizontal.Kind
            || (vertical.Kind != CurtainLayoutKind.FixedNumber && !vertical.SameAs(currentVertical))
            || (horizontal.Kind != CurtainLayoutKind.FixedNumber && !horizontal.SameAs(currentHorizontal));
        if (typeChange)
        {
            WallType target = CurtainLayoutSupport.EnsureType(context, source, vertical, horizontal);
            ElementRef before = RevitElements.ToRef(source);
            context.RecordUndoTypeId(wall);
            _ = wall.ChangeTypeId(target.Id);
            context.RecordChange(wall.Id, "wallType", ParameterData.FromElement(before), ParameterData.FromElement(RevitElements.ToRef(target)));
            state.TypeChanged = true;
        }

        wall.Document.Regenerate();
        if (!CurtainLayoutSupport.ApplyCounts(context, wall, vertical, horizontal))
        {
            throw new BimproxyException(
                ErrorCodes.RevitFailure,
                "Revit refused to set the number of divisions of this curtain wall.",
                "Edit the layout in Revit, or pick a curtain wall type that exposes its grid layout.");
        }

        context.RecordModified(wall);
    }

    private static CurtainOperationOutcome AddLines(WriteContext<ManageCurtainWallRequest> context, Document document, CurtainWall wall, CurtainStep step, ApplyState state)
    {
        bool vertical = step.Vertical == true;
        var ids = new List<long>(step.Positions.Count);
        bool uIsVertical = state.UIsVertical;
        foreach (double position in step.Positions)
        {
            CurtainGridLine line = CurtainLineWriter.Add(document, wall, vertical, position, ref uIsVertical);
            context.RecordCreated(line);
            ids.Add(RevitElements.ToInt64(line.Id));
        }

        state.UIsVertical = uIsVertical;
        return new CurtainOperationOutcome(step.Index, step.Op, ids.Count, ids);
    }

    private static CurtainOperationOutcome RemoveLines(WriteContext<ManageCurtainWallRequest> context, Document document, CurtainWall wall, CurtainStep step, ApplyState state)
    {
        List<CurtainLine> lines = TargetLines(wall, step);
        RecordRemoval(context, document, wall, lines, removesLines: true, state);
        foreach (CurtainLine line in lines.Where(static l => l.Line.Lock))
        {
            line.Line.Lock = false;
        }

        _ = document.Delete([.. lines.Select(static l => l.Line.Id)]);
        return new CurtainOperationOutcome(step.Index, step.Op, lines.Count);
    }

    private static CurtainOperationOutcome SetPanels(WriteContext<ManageCurtainWallRequest> context, Document document, CurtainWall wall, CurtainStep step, ApplyState state)
    {
        ElementType type = step.Type!;
        IEnumerable<long> ids = step.All ? wall.Grid.GetPanelIds().Select(RevitElements.ToInt64) : step.Ids.Distinct();
        int changed = 0;
        foreach (long id in ids.ToList())
        {
            // A change can replace a neighbour: what is gone is skipped, and the read-back tells what is there.
            if (document.GetElement(new ElementId(id)) is not { } panel || panel.GetTypeId() == type.Id)
            {
                continue;
            }

            Unpin(context, panel, state);
            ElementRef before = RevitElements.ToRef(document.GetElement(panel.GetTypeId()));
            context.RecordUndoTypeId(panel);
            Element result = wall.Grid.ChangePanelType(panel, type)
                ?? throw new BimproxyException(ErrorCodes.RevitFailure, "Revit did not change the panel.", "Nothing was changed.");
            if (result.Id != panel.Id)
            {
                state.UndoRefusal ??= ReplacedReason;
            }

            context.RecordChange(result.Id, "type", ParameterData.FromElement(before), ParameterData.FromElement(RevitElements.ToRef(type)));
            context.RecordModified(result);
            changed++;
        }

        return new CurtainOperationOutcome(step.Index, step.Op, changed);
    }

    private static CurtainOperationOutcome SetMullions(WriteContext<ManageCurtainWallRequest> context, Document document, CurtainWall wall, CurtainStep step, ApplyState state)
    {
        var type = (MullionType)step.Type!;
        List<CurtainLine> lines = TargetLines(wall, step);
        (Dictionary<long, List<Mullion>> byLine, _) = wall.MapMullions(wall.ReadLines());
        int count = 0;
        foreach (CurtainLine line in lines)
        {
            // Mullions that exist change type; the segments without one get a new mullion.
            foreach (Mullion mullion in byLine.TryGetValue(line.Id, out List<Mullion>? existing) ? existing : [])
            {
                if (mullion.GetTypeId() == type.Id)
                {
                    continue;
                }

                Unpin(context, mullion, state);
                ElementRef before = RevitElements.ToRef(document.GetElement(mullion.GetTypeId()));
                context.RecordUndoTypeId(mullion);
                mullion.MullionType = type;
                context.RecordChange(mullion.Id, "type", ParameterData.FromElement(before), ParameterData.FromElement(RevitElements.ToRef(type)));
                context.RecordModified(mullion);
                count++;
            }

            if (line.Line.ExistingSegmentCurves is { IsEmpty: false } segments)
            {
                foreach (ElementId id in CurtainWall.IdsOf(line.Line.AddMullions(segments.get_Item(0), type, false)))
                {
                    if (document.GetElement(id) is { } created)
                    {
                        context.RecordCreated(created);
                        count++;
                    }
                }
            }
        }

        return new CurtainOperationOutcome(step.Index, step.Op, count);
    }

    private static CurtainOperationOutcome RemoveMullions(WriteContext<ManageCurtainWallRequest> context, Document document, CurtainWall wall, CurtainStep step, ApplyState state)
    {
        List<CurtainLine> lines = TargetLines(wall, step);
        (Dictionary<long, List<Mullion>> byLine, _) = wall.MapMullions(wall.ReadLines());
        var doomed = lines.SelectMany(l => byLine.TryGetValue(l.Id, out List<Mullion>? found) ? found : []).ToList();
        RecordRemoval(context, document, wall, lines, removesLines: false, state);

        // The snapshot holds the pinned state: the mullions are about to go, so nothing is recorded for the unpinning.
        foreach (Mullion mullion in doomed)
        {
            Unpin(context, mullion, state, recordUndo: false);
        }

        if (doomed.Count > 0)
        {
            _ = document.Delete([.. doomed.Select(static m => m.Id)]);
        }

        return new CurtainOperationOutcome(step.Index, step.Op, doomed.Count);
    }

    private static List<CurtainLine> TargetLines(CurtainWall wall, CurtainStep step)
    {
        List<CurtainLine> all = wall.ReadLines();
        if (step.All)
        {
            return all;
        }

        var wanted = new HashSet<long>(step.Ids);
        List<CurtainLine> found = [.. all.Where(l => wanted.Contains(l.Id))];
        return found.Count == wanted.Count
            ? found
            : throw CurtainWallPlanner.Refuse(step.Index, step.Op, "a grid line of the request is not on the wall any more.", "Read the grid lines again with get_curtain_grid.");
    }

    // What is about to be deleted is kept in an undo operation that draws it again; when Revit cannot give it back exactly, undo is refused.
    private static void RecordRemoval(WriteContext<ManageCurtainWallRequest> context, Document document, CurtainWall wall, IReadOnlyList<CurtainLine> lines, bool removesLines, ApplyState state)
    {
        CurtainRemovalSnapshot? snapshot = CurtainUndo.Capture(document, wall, lines, removesLines, out string? refusal);
        if (snapshot is null)
        {
            state.UndoRefusal ??= refusal;
            return;
        }

        context.RecordUndoOperation(new UndoOperation(
            RevitElements.ToInt64(wall.Wall.Id),
            wall.Wall.UniqueId,
            UndoOperationKind.RestoreCurtainGrid,
            StringValue: snapshot.Encode()));
    }

    // A pinned panel or mullion refuses a change: unpin it, and say so in the response.
    private static void Unpin(WriteContext<ManageCurtainWallRequest> context, Element element, ApplyState state, bool recordUndo = true)
    {
        bool changed = false;
        if (element.Pinned)
        {
            if (recordUndo)
            {
                context.RecordUndoOperation(new UndoOperation(
                RevitElements.ToInt64(element.Id),
                element.UniqueId,
                UndoOperationKind.SetPinned,
                ValueKind: UndoValueKind.WholeNumber,
                IntValue: 1));
            }

            element.Pinned = false;
            changed = true;
        }

        if (element is Mullion { Lockable: true, Lock: true } mullion)
        {
            mullion.Lock = false;
            state.UndoRefusal ??= ReplacedReason;
            changed = true;
        }

        if (changed)
        {
            state.Unpinned++;
        }
    }

    private static BimproxyException RevitRefusal(CurtainStep step, string code, string what, string hint, Exception ex) =>
        new(
            code,
            string.Format(CultureInfo.InvariantCulture, "Operation {0} ({1}): {2} ({3}).", step.Index, step.Op, what, ex.GetType().Name),
            hint,
            ErrorDetails.Technical(
                ("operationIndex", step.Index.ToString(CultureInfo.InvariantCulture)),
                ("revitException", ex.GetType().FullName ?? ex.GetType().Name),
                ("revitMessage", RevitMessage.Of(ex))));

    private sealed class ApplyState
    {
        public bool LayoutApplied { get; set; }

        public bool TypeChanged { get; set; }

        public int Unpinned { get; set; }

        public string? UndoRefusal { get; set; }

        // Which direction Revit calls U: assumed, then learned from the first line drawn.
        public bool UIsVertical { get; set; } = true;
    }
}
