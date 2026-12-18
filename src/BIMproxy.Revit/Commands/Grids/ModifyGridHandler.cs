// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Grids;
using BIMproxy.Core.Content;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Geometry;
using BIMproxy.Core.Units;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Grids;

/// <summary>Handler for <c>modify_grid</c> (architecture, Write): name, 3D extents, 2D extent and bubbles in a view.</summary>
public sealed class ModifyGridHandler : RevitWriteHandler<ModifyGridRequest, ModifyGridResult>
{
    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    public ModifyGridHandler(ToolHandlerServices services, ModelTextFactory text)
        : base(services)
    {
        _text = text ?? throw new ArgumentNullException(nameof(text));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => ModifyGridTool.Descriptor;

    /// <inheritdoc />
    protected override JsonTypeInfo<ModifyGridRequest> RequestTypeInfo => ContractsJsonContext.Default.ModifyGridRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<WriteResult<ModifyGridResult>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseWriteResultModifyGridResult;

    /// <inheritdoc />
    protected override UnitsInfo? Units => UnitsInfo.MetresProject;

    /// <inheritdoc />
    protected override WritePlan Plan(WriteContext<ModifyGridRequest> context)
    {
        _ = Validate(context.Document.Document, context.Request);
        return new WritePlan(0, 1, 0, DeletedElementKinds.None, "Change 1 grid.", OwnModifyCount: context.CountOwn([context.Request.Id]));
    }

    /// <inheritdoc />
    protected override ModifyGridResult Apply(WriteContext<ModifyGridRequest> context)
    {
        Document document = context.Document.Document;
        ModifyGridRequest request = context.Request;
        Checked check = Validate(document, request);
        Grid grid = check.Grid;
        var changed = new List<string>();

        context.Transaction("BIMproxy: modify grid", () =>
        {
            context.EnsureEditable(grid);
            string step = "name";
            try
            {
                if (check.Name is { } name)
                {
                    context.RecordUndoElementName(grid);
                    grid.Name = name;
                    changed.Add("name");
                }

                if (check.Bottom is { } bottom && check.Top is { } top)
                {
                    step = "extents";
                    context.RecordUndoOperation(GridUndo.CaptureExtents(grid));
                    grid.SetVerticalExtents(bottom, top);
                    changed.Add("extents");
                }

                if (check.View is { } view)
                {
                    step = "view";
                    context.RecordUndoOperation(GridUndo.CaptureView(grid, view));
                    ApplyView(grid, view, check, changed);
                }
            }
            catch (Exception ex) when (ex is Autodesk.Revit.Exceptions.ArgumentException or Autodesk.Revit.Exceptions.InvalidOperationException)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "Revit refused this change of the grid (" + step + "): " + RevitMessage.Of(ex),
                    "Check the name is unique, the extents are in order, and the view shows the grid.",
                    ex);
            }

            document.Regenerate();
        });

        context.RecordModified(grid);
        XYZ baseFeet = BasePoint.GetProjectBasePoint(document)?.Position ?? XYZ.Zero;
        var info = new GridInfo(
            RevitElements.ToRef(grid),
            _text.Create(grid.Name, DataClass.Technical),
            grid.IsCurved,
            Quantities.RoundLength(UnitUtils.ConvertFromInternalUnits(grid.Curve.Length, UnitTypeId.Meters)),
            MultiSegmentGrid.GetMultiSegementGridId(grid) is { } chain && chain != ElementId.InvalidElementId ? RevitElements.ToInt64(chain) : null,
            CreateGridHandler.ExtentMetres(grid, baseFeet, top: false),
            CreateGridHandler.ExtentMetres(grid, baseFeet, top: true));
        return new ModifyGridResult(info, changed);
    }

    private static void ApplyView(Grid grid, View view, Checked check, List<string> changed)
    {
        if (check.ResetView)
        {
            foreach (DatumEnds datumEnd in new[] { DatumEnds.End0, DatumEnds.End1 })
            {
                if (grid.GetDatumExtentTypeInView(datumEnd, view) != DatumExtentType.Model)
                {
                    grid.SetDatumExtentType(datumEnd, view, DatumExtentType.Model);
                }
            }
            changed.Add("view_extent_reset");
        }

        if (check.ViewLine is { } line)
        {
            grid.SetDatumExtentType(DatumEnds.End0, view, DatumExtentType.ViewSpecific);
            grid.SetDatumExtentType(DatumEnds.End1, view, DatumExtentType.ViewSpecific);
            Line viewLine = OnViewCurve(grid, view, line);
            if (!grid.IsCurveValidInView(DatumExtentType.ViewSpecific, view, viewLine))
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "Revit does not accept this 2D extent in the view.", "Pass points on the grid line, inside what the view shows.");
            }

            grid.SetCurveInView(DatumExtentType.ViewSpecific, view, viewLine);
            changed.Add("view_extent");
        }

        if (check.BubbleStart is { } start)
        {
            SetBubble(grid, view, DatumEnds.End0, start);
            changed.Add("bubble_start");
        }

        if (check.BubbleEnd is { } end)
        {
            SetBubble(grid, view, DatumEnds.End1, end);
            changed.Add("bubble_end");
        }
    }

    // The 2D curve of the view is the line Revit holds there: the wanted ends are moved along it, at its height.
    private static Line OnViewCurve(Grid grid, View view, Line wanted)
    {
        Curve reference = grid.GetCurvesInView(DatumExtentType.ViewSpecific, view).FirstOrDefault() ?? grid.Curve;
        XYZ origin = reference.GetEndPoint(0);
        XYZ direction = (reference.GetEndPoint(1) - origin).Normalize();
        if (direction.DotProduct(wanted.Direction) < 0)
        {
            direction = direction.Negate();
        }

        XYZ At(XYZ point) => origin + (direction * (point - origin).DotProduct(direction));
        XYZ a = At(wanted.GetEndPoint(0));
        XYZ b = At(wanted.GetEndPoint(1));
        if ((b - a).DotProduct(direction) <= grid.Document.Application.ShortCurveTolerance)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'viewStart' must come before 'viewEnd' along the grid.", "Swap the points, or pass only the end that changes.");
        }

        return Line.CreateBound(a, b);
    }

    private static void SetBubble(Grid grid, View view, DatumEnds end, bool visible)
    {
        if (visible)
        {
            grid.ShowBubbleInView(end, view);
        }
        else
        {
            grid.HideBubbleInView(end, view);
        }
    }

    private static Checked Validate(Document document, ModifyGridRequest request)
    {
        Grid grid = (request.Id > 0 ? document.GetElement(new ElementId(request.Id)) : null) as Grid
            ?? throw new BimproxyException(ErrorCodes.InvalidArguments, "'id' is not a grid of this document.", "Pass a grid id from list_grids.");

        string? name = request.Name?.Trim();
        if (request.Name is not null)
        {
            if (name!.Length == 0)
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "'name' must not be empty.", "Pass a unique grid name, or omit it.");
            }

            if (!string.Equals(name, grid.Name, StringComparison.Ordinal))
            {
                CreateGridHandler.EnsureUniqueGridName(document, name);
            }
            else
            {
                name = null;
            }
        }

        XYZ baseFeet = BasePoint.GetProjectBasePoint(document)?.Position ?? XYZ.Zero;
        double? bottom = null;
        double? top = null;
        if (request.Bottom is not null || request.Top is not null)
        {
            if (request.Bottom is not { } b || request.Top is not { } t || !CoordinateFrameTransform.IsFinite(b) || !CoordinateFrameTransform.IsFinite(t) || t <= b || grid.IsCurved)
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "'bottom' and 'top' go together, 'top' above 'bottom', on a straight grid.", "Pass for example bottom: -1, top: 12.");
            }

            bottom = baseFeet.Z + UnitUtils.ConvertToInternalUnits(b, UnitTypeId.Meters);
            top = baseFeet.Z + UnitUtils.ConvertToInternalUnits(t, UnitTypeId.Meters);
        }

        bool viewArgs = request.ViewStart is not null || request.ViewEnd is not null || request.ResetViewExtent is not null || request.BubbleAtStart is not null || request.BubbleAtEnd is not null;
        View? view = null;
        Line? viewLine = null;
        if (request.ViewId is { } viewId)
        {
            view = (viewId > 0 ? document.GetElement(new ElementId(viewId)) : null) as View
                ?? throw new BimproxyException(ErrorCodes.InvalidArguments, "'viewId' is not a view of this document.", "Pass a view id from list_views.");
            if (!grid.CanBeVisibleInView(view))
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "The grid cannot show in this view.", "Pass a plan, section or elevation view.");
            }

            if (request.ViewStart is not null || request.ViewEnd is not null)
            {
                viewLine = ViewLine(grid, baseFeet, request.ViewStart, request.ViewEnd);
            }

            if (request.ResetViewExtent == true && viewLine is not null)
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "'resetViewExtent' and 'viewStart' or 'viewEnd' exclude each other.", "Pass one of them.");
            }
        }
        else if (viewArgs)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'viewId' is required for the view extent and the bubbles.", "Pass a view id from list_views.");
        }

        if (name is null && bottom is null && !viewArgs && request.Name is null)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "Nothing to change.", "Pass 'name', 'bottom' and 'top', or 'viewId' with a view change.");
        }

        return new Checked(grid, name, bottom, top, view, viewLine, request.ResetViewExtent == true, request.BubbleAtStart, request.BubbleAtEnd);
    }

    // The extent keeps the grid line: each wanted end is the projection of the point on it.
    private static Line ViewLine(Grid grid, XYZ baseFeet, IReadOnlyList<double>? start, IReadOnlyList<double>? end)
    {
        if (grid.Curve is not Line line)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "The 2D extent of a curved grid cannot be set.", "Use bubbles, or a straight grid.");
        }

        XYZ At(IReadOnlyList<double>? point, int endIndex)
        {
            if (point is null)
            {
                return line.GetEndPoint(endIndex);
            }

            if (point.Count != 2 || point.Any(v => !CoordinateFrameTransform.IsFinite(v) || Math.Abs(v) > 100_000))
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "'viewStart' and 'viewEnd' are points [x, y] in metres.", "Pass project coordinates, for example [12.5, 0].");
            }

            var wanted = new XYZ(
                baseFeet.X + UnitUtils.ConvertToInternalUnits(point[0], UnitTypeId.Meters),
                baseFeet.Y + UnitUtils.ConvertToInternalUnits(point[1], UnitTypeId.Meters),
                line.GetEndPoint(0).Z);
            double along = (wanted - line.GetEndPoint(0)).DotProduct(line.Direction);
            return line.GetEndPoint(0) + (line.Direction * along);
        }

        XYZ a = At(start, 0);
        XYZ b = At(end, 1);
        if (a.DistanceTo(b) < grid.Document.Application.ShortCurveTolerance || (b - a).DotProduct(line.Direction) <= 0)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                string.Format(CultureInfo.InvariantCulture, "'viewStart' must come before 'viewEnd' along the grid, at least {0:0.###} m apart.", UnitUtils.ConvertFromInternalUnits(grid.Document.Application.ShortCurveTolerance, UnitTypeId.Meters)),
                "Swap the points, or pass only the end that changes.");
        }

        return Line.CreateBound(a, b);
    }

    private sealed record Checked(Grid Grid, string? Name, double? Bottom, double? Top, View? View, Line? ViewLine, bool ResetView, bool? BubbleStart, bool? BubbleEnd);
}
