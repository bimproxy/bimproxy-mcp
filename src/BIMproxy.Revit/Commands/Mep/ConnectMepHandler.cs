// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Mep;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.Commands.Analysis;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Mep;

/// <summary>Handler for <c>connect_mep</c> (mep, Write): connects two elements directly or through a fitting.</summary>
public sealed class ConnectMepHandler : RevitWriteHandler<ConnectMepRequest, ConnectMepResult>
{
    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    public ConnectMepHandler(ToolHandlerServices services)
        : base(services)
    {
    }

    // Set by Apply of the current call (calls run one at a time on the Revit thread): undo cannot restore the geometry exactly.
    private bool _notExactlyUndoable;

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => MepCreationTools.ConnectMep;

    /// <inheritdoc />
    protected override bool ShouldSaveUndoRecord => !_notExactlyUndoable;

    /// <inheritdoc />
    protected override JsonTypeInfo<ConnectMepRequest> RequestTypeInfo => ContractsJsonContext.Default.ConnectMepRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<WriteResult<ConnectMepResult>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseWriteResultConnectMepResult;

    /// <inheritdoc />
    protected override UnitsInfo? Units => UnitsInfo.MetresProject;

    /// <inheritdoc />
    protected override WritePlan Plan(WriteContext<ConnectMepRequest> context)
    {
        Validated v = Validate(context.Document.Document, context.Request);
        return v.Fitting is null
            ? new WritePlan(0, 2, 0, DeletedElementKinds.None, "Connect two elements by their nearest free connectors.")
            : new WritePlan(1, 2, 0, DeletedElementKinds.None, "Insert one " + v.Fitting + " fitting.");
    }

    /// <inheritdoc />
    protected override UndoAvailability BuildUndoHook(WriteContext<ConnectMepRequest> context, WriteChangeSnapshot changes) =>
        _notExactlyUndoable && !context.IsDryRun
            ? UndoAvailability.Unavailable("not_exactly_undoable")
            : base.BuildUndoHook(context, changes);

    /// <inheritdoc />
    protected override ConnectMepResult Apply(WriteContext<ConnectMepRequest> context)
    {
        _notExactlyUndoable = false;
        Document document = context.Document.Document;
        Validated v = Validate(document, context.Request);
        if (v.Fitting is null)
        {
            context.Transaction("BIMproxy: connect MEP elements", () =>
            {
                try
                {
                    // Connector.ConnectTo: no since tag (old).
                    v.Pairs[0].First.ConnectTo(v.Pairs[0].Second);
                }
                catch (Exception ex) when (ex is Autodesk.Revit.Exceptions.ArgumentException or Autodesk.Revit.Exceptions.InvalidOperationException)
                {
                    throw Refused(RevitMessage.Of(ex));
                }
            });
            MepSupport.RecordConnection(context, v.Pairs[0].First, v.Pairs[0].Second);
            return new ConnectMepResult(
                "direct",
                [new MepConnection(RevitElements.ToRef(v.First), v.Pairs[0].First.Id, RevitElements.ToRef(v.Second), v.Pairs[0].Second.Id)],
                null);
        }

        // A fitting trims or extends the curves it joins: record the line of each one before, so that undo restores them exactly.
        var expected = new HashSet<long>();
        foreach (Element? affected in new[] { v.First, v.Second, v.Branch })
        {
            if (affected is null)
            {
                continue;
            }

            _ = expected.Add(RevitElements.ToInt64(affected.Id));
            if (affected is MEPCurve)
            {
                if (affected.Location is LocationCurve { Curve: Line })
                {
                    context.RecordUndoLocationLine(affected);
                }
                else
                {
                    LimitUndo(context, "Element " + RevitElements.ToInt64(affected.Id).ToString(System.Globalization.CultureInfo.InvariantCulture) + " is not a straight curve: its geometry cannot be restored exactly.");
                }
            }
        }

        Element fitting = context.Transaction("BIMproxy: insert MEP fitting", () => CreateFitting(document, v));
        context.RecordCreated(fitting);

        // The fitting is deleted first on undo (before the lines are restored).
        context.RecordUndoOperation(new UndoOperation(
            RevitElements.ToInt64(fitting.Id),
            fitting.UniqueId,
            UndoOperationKind.RestoreMepConnectivity,
            ParameterKey: MepSupport.KeyDeleteFitting));

        // An element the fitting is connected to that was not named in the call (a curve split to place the fitting) was changed
        // before it could be recorded.
        foreach (Connector connector in MepSupport.ConnectorsOf(fitting).Where(MepSupport.IsPhysical))
        {
            foreach (Connector peer in MepSupport.Peers(connector))
            {
                if (expected.Add(RevitElements.ToInt64(peer.Owner.Id)))
                {
                    LimitUndo(context, "The fitting is connected to element " + RevitElements.ToInt64(peer.Owner.Id).ToString(System.Globalization.CultureInfo.InvariantCulture) + ", which Revit changed on its own: the geometry cannot be restored exactly.");
                }
            }
        }

        context.RecordModified(v.First);
        context.RecordModified(v.Second);
        if (v.Branch is not null)
        {
            context.RecordModified(v.Branch);
        }

        return new ConnectMepResult(v.Fitting, [], RevitElements.ToRef(fitting));
    }

    private void LimitUndo(WriteContext<ConnectMepRequest> context, string detail)
    {
        _notExactlyUndoable = true;
        context.Warn("not_exactly_undoable", detail + " Undo is not offered: use Ctrl+Z in Revit.");
    }

    private static BimproxyException Refused(string detail) => new(
        ErrorCodes.InvalidArguments,
        "Revit refused the connection: " + detail,
        "Check that the two connectors are in the same domain, of compatible size and shape and close together; use a 'fitting' (transition, elbow, union, tee) otherwise.");

    private static FamilyInstance CreateFitting(Document document, Validated v)
    {
        (Connector first, Connector second) = v.Pairs[0];
        try
        {
            return v.Fitting switch
            {
                // Creation.Document.NewElbowFitting, NewTransitionFitting, NewUnionFitting and NewTeeFitting: no since tag (old).
                MepFittingKinds.Elbow => document.Create.NewElbowFitting(first, second),
                MepFittingKinds.Transition => document.Create.NewTransitionFitting(first, second),
                MepFittingKinds.Union => document.Create.NewUnionFitting(first, second),
                _ => document.Create.NewTeeFitting(first, second, v.BranchConnector!),
            };
        }
        catch (Exception ex) when (ex is Autodesk.Revit.Exceptions.ArgumentException or Autodesk.Revit.Exceptions.InvalidOperationException)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Revit could not insert the " + v.Fitting + ": " + RevitMessage.Of(ex),
                "Check the routing preferences of the curve type (fitting families), the angle between the connectors and that the ends are close together.");
        }
    }

    private static Validated Validate(Document document, ConnectMepRequest request)
    {
        Element first = MepSupport.RequireMep(document, request.FirstId, "firstId");
        Element second = MepSupport.RequireMep(document, request.SecondId, "secondId");
        if (first.Id == second.Id)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'firstId' and 'secondId' are the same element.", "Pass two different elements.");
        }

        string? fitting = request.Fitting;
        if (fitting is not (null or MepFittingKinds.Elbow or MepFittingKinds.Tee or MepFittingKinds.Transition or MepFittingKinds.Union))
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'fitting' must be 'elbow', 'tee', 'transition' or 'union'.", "Omit 'fitting' to connect directly.");
        }

        if ((fitting == MepFittingKinds.Tee) != (request.BranchId is not null))
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'branchId' goes with the 'tee' fitting only.", "For a tee pass \"fitting\": \"tee\" and the branch curve in \"branchId\".");
        }

        (Connector First, Connector Second)? pair = MepSupport.NearestPair(first, second)
            ?? throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "The two elements have no free connectors of the same domain to connect.",
                "Use get_connectors to see which connectors are already connected.");

        Element? branch = null;
        Connector? branchConnector = null;
        if (request.BranchId is { } branchId)
        {
            branch = MepSupport.RequireMep(document, branchId, "branchId");
            if (branch.Id == first.Id || branch.Id == second.Id)
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "'branchId' must be a third element.", "Pass the branch curve.");
            }

            XYZ middle = (pair.Value.First.Origin + pair.Value.Second.Origin) / 2;
            branchConnector = MepSupport.NearestFree(branch, middle)
                ?? throw new BimproxyException(ErrorCodes.InvalidArguments, "The branch has no free connector.", "Use get_connectors to see which connectors are free.");
        }

        if (fitting is null)
        {
            // Document.Application.ShortCurveTolerance is not a connection tolerance: use a fixed 5 mm.
            double distance = pair.Value.First.Origin.DistanceTo(pair.Value.Second.Origin);
            if (distance > AnalysisFeet(MepSupport.TouchMetres))
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "The nearest free connectors are " + MepSupport.Format(AnalysisSupport.Metres(distance)) + " m apart.",
                    "Move one element so that the ends touch, or pass a 'fitting' (transition, elbow, union) to bridge them.");
            }
        }

        return new Validated(first, second, branch, [pair.Value], branchConnector, fitting);
    }

    private static double AnalysisFeet(double metres) => AnalysisSupport.Feet(metres);

    private sealed record Validated(
        Element First,
        Element Second,
        Element? Branch,
        IReadOnlyList<(Connector First, Connector Second)> Pairs,
        Connector? BranchConnector,
        string? Fitting);
}
