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

/// <summary>Handler for <c>create_stairs</c> (architecture, Write)</summary>
public sealed class CreateStairsHandler : RevitWriteHandler<CreateStairsRequest, CreateStairsResult>
{
    private const double DefaultWidthMetres = 1.0;
    private const double MaxWidthMetres = 10;
    private const int MaxRisers = 200;

    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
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
                prepared.Layout?.Count ?? prepared.Sketched?.Count ?? 1,
                prepared.Layout?.Sum(r => r.Risers) ?? prepared.Sketched?.Sum(r => r.Risers.Count) ?? prepared.Risers));
    }

    /// <inheritdoc />
    protected override CreateStairsResult Apply(WriteContext<CreateStairsRequest> context)
    {
        Document document = context.Document.Document;
        CreateStairsRequest request = context.Request;
        Prepared prepared = Prepare(document, request);
        double widthFeet = WallSupport.MetresToFeet(prepared.Width);

        // It must start outside any transaction; the runs are created in a transaction inside it.
        using var scope = new StairsEditScope(document, "BIMproxy: create stairs");
        ElementId stairsId;
        try
        {
            stairsId = scope.Start(prepared.Base.Id, prepared.Top.Id);
        }
        catch (Autodesk.Revit.Exceptions.ArgumentException ex)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "Revit refused stairs between these levels. " + RevitMessage.Of(ex), "Pass a top level above the base level.", ex);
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

                int count = stairs.DesiredRisersNumber;
                double tread = stairs.ActualTreadDepth;
                double riserFeet = (prepared.Top.Elevation - prepared.Base.Elevation) / count;
                var runs = new List<StairsRun>();
                double elevation = prepared.Base.Elevation;
                IReadOnlyList<StairsRunLayout> layout = [];
                if (prepared.Spiral is { } spiral)
                {
                    runs.Add(CreateSpiral(document, stairsId, spiral, elevation, widthFeet));
                }
                else if (prepared.Sketched is { } sketched)
                {
                    double relative = 0;
                    foreach (SketchedRunLayout sketch in sketched)
                    {
                        runs.Add(CreateSketched(document, stairsId, sketch, relative, prepared.Base.Elevation + relative));
                        relative += sketch.Risers.Count * riserFeet;
                    }
                }
                else
                {
                    layout = StairsLayout.Layout(request.Path, count, WallSupport.FeetToRoundedMetres(tread), prepared.Width);
                }

                foreach (StairsRunLayout run in layout)
                {
                    Line line = Line.CreateBound(
                        StructureSupport.ToInternal(document, run.Start.X, run.Start.Y, elevation),
                        StructureSupport.ToInternal(document, run.End.X, run.End.Y, elevation));
                    try
                    {
                        StairsRun newRun = StairsRun.CreateStraightRun(document, stairsId, line, StairsRunJustification.Center);
                        newRun.ActualRunWidth = widthFeet;
                        runs.Add(newRun);
                    }
                    catch (Autodesk.Revit.Exceptions.ArgumentException ex)
                    {
                        throw new BimproxyException(
                            ErrorCodes.InvalidArguments,
                            "Revit refused a run of these stairs. " + RevitMessage.Of(ex),
                            "Lengthen the path or change the stairs type.",
                            ex);
                    }

                    elevation += run.Risers * riserFeet;
                }

                // A run that does not reach the top level makes Revit show a warning dialog when the edit scope commits.
                document.Regenerate();
                int created = runs.Sum(r => r.ActualRisersNumber);
                if (created != count)
                {
                    throw new BimproxyException(
                        ErrorCodes.InvalidArguments,
                        string.Format(CultureInfo.InvariantCulture, "Revit made {0} risers instead of {1}: the stairs would not reach the top level.", created, count),
                        prepared.Sketched is null
                            ? "Lengthen the path slightly, or change the stairs type."
                            : string.Format(CultureInfo.InvariantCulture, "Draw {0} riser lines in all, or change the stairs type.", count));
                }

                if (runs.Count == 2 && StairsLayout.UShapedLanding(request.Path, prepared.Width) is { } corners)
                {
                    CreateUShapedLanding(document, stairsId, corners, layout[0].Risers * riserFeet, elevation: prepared.Base.Elevation + (layout[0].Risers * riserFeet));
                }
                else if (runs.Count == 2)
                {
                    if (!StairsLanding.CanCreateAutomaticLanding(document, runs[0].Id, runs[1].Id))
                    {
                        if (prepared.Sketched is not null)
                        {
                            return (count, tread);
                        }

                        throw new BimproxyException(
                            ErrorCodes.InvalidArguments,
                            "Revit cannot join the two runs with a landing.",
                            "Make the legs longer than the width, at right angles, and walking up from the first point.");
                    }

                    _ = StairsLanding.CreateAutomaticLanding(document, runs[0].Id, runs[1].Id);
                }

                return (count, tread);
            });

            var failures = new BimproxyFailureHandler(context.FailurePolicy);
            scope.Commit(failures);
            if (failures.BlockingFailures.Count > 0)
            {
                throw FailureClassifier.CreateBlockingException(failures.BlockingFailures);
            }

            foreach (RevitFailureRecord warning in failures.HandledWarnings)
            {
                context.WarnRevit(warning);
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

    private static StairsRun CreateSpiral(Document document, ElementId stairsId, SpiralSpec spiral, double elevationFeet, double widthFeet)
    {
        try
        {
            StairsRun run = StairsRun.CreateSpiralRun(
                document,
                stairsId,
                StructureSupport.ToInternal(document, spiral.CenterX, spiral.CenterY, elevationFeet),
                spiral.RadiusFeet,
                spiral.StartRadians,
                spiral.SweepRadians,
                spiral.Clockwise,
                StairsRunJustification.Center);
            run.ActualRunWidth = widthFeet;
            return run;
        }
        catch (Exception ex) when (ex is Autodesk.Revit.Exceptions.ArgumentException or Autodesk.Revit.Exceptions.ArgumentsInconsistentException)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Revit refused this spiral run. " + RevitMessage.Of(ex),
                "Use a larger radius (more than half the width) or a sweep that gives the risers of the height.",
                ex);
        }
    }

    private static StairsRun CreateSketched(Document document, ElementId stairsId, SketchedRunLayout sketch, double relativeFeet, double elevationFeet)
    {
        XYZ At(Point2D p) => StructureSupport.ToInternal(document, p.X, p.Y, elevationFeet);
        IList<Curve> Chain(IReadOnlyList<Point2D> points)
        {
            var curves = new List<Curve>(points.Count - 1);
            for (int i = 0; i + 1 < points.Count; i++)
            {
                curves.Add(Line.CreateBound(At(points[i]), At(points[i + 1])));
            }

            return curves;
        }

        List<Curve> boundary = [.. Chain(sketch.Left), .. Chain(sketch.Right)];
        List<Curve> risers = sketch.Risers.Select(r => (Curve)Line.CreateBound(At(r.Left), At(r.Right))).ToList();
        try
        {
            return StairsRun.CreateSketchedRun(document, stairsId, relativeFeet, boundary, risers, Chain(sketch.Path));
        }
        catch (Exception ex) when (ex is Autodesk.Revit.Exceptions.ArgumentException or Autodesk.Revit.Exceptions.InvalidOperationException)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Revit refused a sketched run. " + RevitMessage.Of(ex),
                "Draw two separate boundary lines and one riser line across them per riser; the first riser line is the start of the run.",
                ex);
        }
    }

    private static void CreateUShapedLanding(Document document, ElementId stairsId, IReadOnlyList<Point2D> corners, double relativeElevationFeet, double elevation)
    {
        var loop = new CurveLoop();
        for (int i = 0; i < corners.Count; i++)
        {
            Point2D a = corners[i];
            Point2D b = corners[(i + 1) % corners.Count];
            loop.Append(Line.CreateBound(StructureSupport.ToInternal(document, a.X, a.Y, elevation), StructureSupport.ToInternal(document, b.X, b.Y, elevation)));
        }

        try
        {
            _ = StairsLanding.CreateSketchedLanding(document, stairsId, loop, relativeElevationFeet);
        }
        catch (Autodesk.Revit.Exceptions.ArgumentException ex)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Revit refused the landing of the U-shaped stairs. " + RevitMessage.Of(ex),
                "Lengthen the legs or move them further apart.",
                ex);
        }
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

        if ((request.Path is null ? 0 : 1) + (request.Spiral is null ? 0 : 1) + (request.SketchedRuns is null ? 0 : 1) != 1)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "Give 'path', 'spiral' or 'sketchedRuns', one of the three.", "Pass 'path' for a straight, L-shaped or U-shaped stairs, 'spiral' for a spiral one, 'sketchedRuns' for runs drawn by their boundaries.");
        }

        if (request.SketchedRuns is { } drawn)
        {
            if (request.Width is not null)
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "'width' does not apply to 'sketchedRuns'.", "The distance between the boundaries gives the width.");
            }

            List<SketchedRunLayout> sketched = drawn.Select((r, i) => StairsSketch.Check(r.Left, r.Right, r.Risers, i)).ToList();
            (Point2D rl, Point2D rr) = sketched[0].Risers[0];
            double drawnWidth = Math.Round(Math.Sqrt(((rl.X - rr.X) * (rl.X - rr.X)) + ((rl.Y - rr.Y) * (rl.Y - rr.Y))), 3);
            return new Prepared(baseLevel, top, type, drawnWidth, null, Math.Max(2, risers), null, sketched);
        }

        if (request.Spiral is { } spiral)
        {
            return new Prepared(baseLevel, top, type, width, null, Math.Max(2, risers), CheckSpiral(spiral, width));
        }

        IReadOnlyList<StairsRunLayout> layout = StairsLayout.Layout(request.Path, Math.Max(2, risers), WallSupport.FeetToRoundedMetres(type.MinTreadDepth), width);
        return new Prepared(baseLevel, top, type, width, layout, Math.Max(2, risers), null);
    }

    private static SpiralSpec CheckSpiral(StairsSpiral spiral, double width)
    {
        if (spiral.Center is not { Count: 2 } || spiral.Center.Any(v => !CoordinateFrameTransform.IsFinite(v) || Math.Abs(v) > 100_000))
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'spiral.center' must be a point [x, y] in metres.", "Pass for example [2, 3].");
        }

        if (!CoordinateFrameTransform.IsFinite(spiral.Radius) || spiral.Radius <= width / 2 || spiral.Radius > 1000)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                string.Format(CultureInfo.InvariantCulture, "'spiral.radius' must be more than half the width ({0:0.00} m) and at most 1000 m.", width / 2),
                "Pass a larger radius, or a narrower 'width'.");
        }

        if (!CoordinateFrameTransform.IsFinite(spiral.StartAngle) || !CoordinateFrameTransform.IsFinite(spiral.SweepAngle) || spiral.SweepAngle is < 30 or > 360)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'spiral.sweepAngle' must be 30 to 360 degrees, 'startAngle' a number.", "Pass for example startAngle: 0, sweepAngle: 270.");
        }

        return new SpiralSpec(
            spiral.Center[0],
            spiral.Center[1],
            UnitUtils.ConvertToInternalUnits(spiral.Radius, UnitTypeId.Meters),
            spiral.StartAngle * Math.PI / 180,
            spiral.SweepAngle * Math.PI / 180,
            spiral.Clockwise ?? false);
    }

    private sealed record SpiralSpec(double CenterX, double CenterY, double RadiusFeet, double StartRadians, double SweepRadians, bool Clockwise);

    private sealed record Prepared(Level Base, Level Top, StairsType Type, double Width, IReadOnlyList<StairsRunLayout>? Layout, int Risers, SpiralSpec? Spiral, IReadOnlyList<SketchedRunLayout>? Sketched = null);
}
