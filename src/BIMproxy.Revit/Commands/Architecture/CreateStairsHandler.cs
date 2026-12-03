// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Architecture;
using BIMproxy.Core.Content;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Geometry;
using BIMproxy.Core.Privacy;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.Commands.Structural;
using BIMproxy.Revit.Commands.Walls;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Architecture;

/// <summary>Handler for <c>create_stairs</c> (architecture, Write): straight or L-shaped assembled stairs between two levels.</summary>
public sealed class CreateStairsHandler : RevitWriteHandler<CreateStairsRequest, CreateStairsResult>
{
    private const double DefaultWidthMetres = 1.0;
    private const double MaxWidthMetres = 10;
    private const int MaxRisers = 200;

    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    /// <param name="text">Model text factory.</param>
    public CreateStairsHandler(ToolHandlerServices services, ModelTextFactory text)
        : base(services)
    {
        _text = text ?? throw new ArgumentNullException(nameof(text));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => StairsTools.CreateStairs;

    /// <inheritdoc />
    protected override JsonTypeInfo<CreateStairsRequest> RequestTypeInfo => ContractsJsonContext.Default.CreateStairsRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<WriteResult<CreateStairsResult>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseWriteResultCreateStairsResult;

    /// <inheritdoc />
    protected override UnitsInfo? Units => UnitsInfo.MetresProject;

    /// <inheritdoc />
    protected override WritePlan Plan(WriteContext<CreateStairsRequest> context)
    {
        Prepared prepared = Prepare(context.Document.Document, context.Request);
        return new WritePlan(
            1,
            0,
            0,
            DeletedElementKinds.None,
            string.Format(
                CultureInfo.InvariantCulture,
                "Create 1 stairs with {0} run(s) and about {1} risers.",
                prepared.Layout.Count,
                prepared.Layout.Sum(r => r.Risers)));
    }

    /// <inheritdoc />
    protected override CreateStairsResult Apply(WriteContext<CreateStairsRequest> context)
    {
        Document document = context.Document.Document;
        CreateStairsRequest request = context.Request;
        Prepared prepared = Prepare(document, request);
        double widthFeet = WallSupport.MetresToFeet(prepared.Width);

        // StairsEditScope: since Revit 2014. It must start outside any transaction; the runs are created in a transaction
        // inside it, and its commit merges everything into one change.
        using var scope = new StairsEditScope(document, "BIMproxy: create stairs");
        ElementId stairsId;
        try
        {
            stairsId = scope.Start(prepared.Base.Id, prepared.Top.Id);
        }
        catch (Autodesk.Revit.Exceptions.ArgumentException ex)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "Revit refused stairs between these levels.", "Pass a top level above the base level.", ex);
        }

        int risers;
        double treadFeet;
        try
        {
            (risers, treadFeet) = context.Transaction("BIMproxy: stairs runs", () =>
            {
                var stairs = (Stairs)document.GetElement(stairsId);
                if (stairs.GetTypeId() != prepared.Type.Id)
                {
                    _ = stairs.ChangeTypeId(prepared.Type.Id);
                    document.Regenerate();
                }

                // Stairs.DesiredRisersNumber and ActualTreadDepth: since Revit 2013.
                int count = stairs.DesiredRisersNumber;
                double tread = stairs.ActualTreadDepth;
                double riserFeet = (prepared.Top.Elevation - prepared.Base.Elevation) / count;
                IReadOnlyList<StairsRunLayout> layout = StairsLayout.Layout(request.Path, count, WallSupport.FeetToRoundedMetres(tread), prepared.Width);

                var runs = new List<StairsRun>();
                double elevation = prepared.Base.Elevation;
                foreach (StairsRunLayout run in layout)
                {
                    Line line = Line.CreateBound(
                        StructureSupport.ToInternal(document, run.Start.X, run.Start.Y, elevation),
                        StructureSupport.ToInternal(document, run.End.X, run.End.Y, elevation));
                    try
                    {
                        // StairsRun.CreateStraightRun: since Revit 2014; ActualRunWidth: since 2013.
                        StairsRun newRun = StairsRun.CreateStraightRun(document, stairsId, line, StairsRunJustification.Center);
                        newRun.ActualRunWidth = widthFeet;
                        runs.Add(newRun);
                    }
                    catch (Autodesk.Revit.Exceptions.ArgumentException ex)
                    {
                        throw new BimproxyException(
                            ErrorCodes.InvalidArguments,
                            "Revit refused a run of these stairs.",
                            "Lengthen the path or change the stairs type.",
                            ex);
                    }

                    elevation += run.Risers * riserFeet;
                }

                // A run that does not reach the top level makes Revit show a warning dialog when the edit scope commits,
                // which no failure preprocessor can silence: the riser count is checked before, and the edit scope is
                // cancelled instead.
                document.Regenerate();
                int created = runs.Sum(r => r.ActualRisersNumber);
                if (created != count)
                {
                    throw new BimproxyException(
                        ErrorCodes.InvalidArguments,
                        string.Format(CultureInfo.InvariantCulture, "Revit made {0} risers instead of {1}: the stairs would not reach the top level.", created, count),
                        "Lengthen the path slightly, or change the stairs type.");
                }

                if (runs.Count == 2)
                {
                    // StairsLanding.CanCreateAutomaticLanding and CreateAutomaticLanding: since Revit 2014.
                    if (!StairsLanding.CanCreateAutomaticLanding(document, runs[0].Id, runs[1].Id))
                    {
                        throw new BimproxyException(
                            ErrorCodes.InvalidArguments,
                            "Revit cannot join the two runs with a landing.",
                            "Make the legs longer than the width, at right angles, and walking up from the first point.");
                    }

                    _ = StairsLanding.CreateAutomaticLanding(document, runs[0].Id, runs[1].Id);
                }

                return (count, tread);
            });

            var failures = new BimproxyFailureHandler();
            scope.Commit(failures);
            if (failures.BlockingFailures.Count > 0)
            {
                throw FailureClassifier.CreateBlockingException(failures.BlockingFailures);
            }

            foreach (RevitFailureRecord warning in failures.HandledWarnings)
            {
                context.WarnPrefiltered(
                    FailureClassifier.RevitWarningCode,
                    FailureClassifier.FormatWarningMessage(context.Egress.FilterFreeText(warning.Description), warning.ElementIds));
            }
        }
        catch
        {
            if (scope.IsActive)
            {
                scope.Cancel();
            }

            throw;
        }

        if (document.GetElement(stairsId) is not Stairs done)
        {
            throw new BimproxyException(ErrorCodes.RevitFailure, "Revit did not keep the stairs.", "Check the levels and the path, then retry.");
        }

        context.RecordCreated(done);

        // Stairs.GetStairsRuns, GetStairsLandings and GetAssociatedRailings: since Revit 2014.
        return new CreateStairsResult(
            RevitElements.ToRef(done),
            RevitElements.ToRef(prepared.Type),
            _text.Create(prepared.Type.Name, DataClass.Technical),
            done.ActualRisersNumber,
            WallSupport.FeetToRoundedMetres(done.ActualRiserHeight),
            WallSupport.FeetToRoundedMetres(treadFeet),
            prepared.Width,
            Refs(document, done.GetStairsRuns()).OrderBy(r => r.Id).ToList(),
            Refs(document, done.GetStairsLandings()),
            Refs(document, done.GetAssociatedRailings()));
    }

    private static List<ElementRef> Refs(Document document, IEnumerable<ElementId> ids) =>
        ids.Select(id => document.GetElement(id)).Where(e => e is not null).Select(e => RevitElements.ToRef(e!)).ToList();

    private static StairsType ResolveType(Document document, long? typeId)
    {
        if (typeId is { } id)
        {
            return (id > 0 ? document.GetElement(new ElementId(id)) : null) as StairsType
                ?? throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "'typeId' is not an assembled stairs type of this model.",
                    "Call list_types with category 'OST_Stairs', or omit 'typeId' for the default type.",
                    ErrorDetails.Technical(("typeId", id.ToString(CultureInfo.InvariantCulture))));
        }

        // Document.GetDefaultElementTypeId: since Revit 2014.
        if (document.GetElement(document.GetDefaultElementTypeId(ElementTypeGroup.StairsType)) is StairsType defaultType)
        {
            return defaultType;
        }

        using var collector = new FilteredElementCollector(document);
        return collector.OfClass(typeof(StairsType)).Cast<StairsType>().OrderBy(t => t.Name, StringComparer.Ordinal).FirstOrDefault()
            ?? throw new BimproxyException(ErrorCodes.InvalidArguments, "The model has no assembled stairs type.", "Load or create a stairs type in Revit first.");
    }

    private static Prepared Prepare(Document document, CreateStairsRequest request)
    {
        Level baseLevel = WallSupport.ResolveLevel(document, request.BaseLevelId, "baseLevelId");
        Level top = WallSupport.ResolveLevel(document, request.TopLevelId, "topLevelId");
        double heightFeet = top.Elevation - baseLevel.Elevation;
        if (heightFeet <= 0)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'topLevelId' must be above 'baseLevelId'.", "Pass the lower level as base and the upper one as top (list_levels).");
        }

        StairsType type = ResolveType(document, request.TypeId);

        // StairsType.MinRunWidth, MaxRiserHeight and MinTreadDepth: since Revit 2013.
        double minWidth = WallSupport.FeetToRoundedMetres(type.MinRunWidth);
        double width = request.Width ?? Math.Max(DefaultWidthMetres, minWidth);
        if (double.IsNaN(width) || width < minWidth || width > MaxWidthMetres)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                string.Format(CultureInfo.InvariantCulture, "'width' must be between {0:0.00} m (minimum of the type) and 10 m.", minWidth),
                "Pass a larger width, or omit it.");
        }

        int risers = (int)Math.Ceiling((heightFeet / type.MaxRiserHeight) - 1e-9);
        if (risers > MaxRisers)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "The levels are too far apart for one stairs.", "Create stairs level by level.");
        }

        IReadOnlyList<StairsRunLayout> layout = StairsLayout.Layout(request.Path, Math.Max(2, risers), WallSupport.FeetToRoundedMetres(type.MinTreadDepth), width);
        return new Prepared(baseLevel, top, type, width, layout);
    }

    private sealed record Prepared(Level Base, Level Top, StairsType Type, double Width, IReadOnlyList<StairsRunLayout> Layout);
}
