// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Electrical;
using Autodesk.Revit.DB.Mechanical;
using Autodesk.Revit.DB.Plumbing;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Mep;
using BIMproxy.Core.Content;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Privacy;
using BIMproxy.Revit.Commands.Analysis;
using BIMproxy.Revit.Commands.Walls;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Mep;

/// <summary>Handler for <c>create_mep_curve</c> (mep, Write): ducts, pipes, cable trays, conduits and flexible curves along a polyline.</summary>
public sealed class CreateMepCurveHandler : RevitWriteHandler<CreateMepCurveRequest, CreateMepCurveResult>
{
    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    /// <param name="text">Model text factory.</param>
    public CreateMepCurveHandler(ToolHandlerServices services, ModelTextFactory text)
        : base(services)
    {
        _text = text ?? throw new ArgumentNullException(nameof(text));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => MepCreationTools.CreateMepCurve;

    /// <inheritdoc />
    protected override JsonTypeInfo<CreateMepCurveRequest> RequestTypeInfo => ContractsJsonContext.Default.CreateMepCurveRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<WriteResult<CreateMepCurveResult>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseWriteResultCreateMepCurveResult;

    /// <inheritdoc />
    protected override UnitsInfo? Units => UnitsInfo.MetresProject;

    /// <inheritdoc />
    protected override WritePlan Plan(WriteContext<CreateMepCurveRequest> context)
    {
        Validated v = Validate(context.Document.Document, context.Request);
        bool flexible = IsFlexible(v.Kind);
        int curves = flexible ? 1 : v.Points.Count - 1;
        int fittings = !flexible && v.Fittings ? v.Points.Count - 2 : 0;
        return new WritePlan(curves + fittings, 0, 0, DeletedElementKinds.None,
            string.Format(CultureInfo.InvariantCulture, "Create {0} {1} curve(s) and up to {2} fitting(s).", curves, v.Kind, fittings));
    }

    /// <inheritdoc />
    protected override CreateMepCurveResult Apply(WriteContext<CreateMepCurveRequest> context)
    {
        Document document = context.Document.Document;
        Validated v = Validate(document, context.Request);
        if (v.SystemWasDefaulted && v.SystemType is not null)
        {
            context.Warn("default_system_type", "No 'systemTypeId' was given: the system type '" + v.SystemType.Name + "' was used.");
        }

        var curves = new List<Element>();
        var fittings = new List<Element>();
        context.Transaction("BIMproxy: create MEP curves", () =>
        {
            if (IsFlexible(v.Kind))
            {
                curves.Add(CreateFlexible(document, v));
            }
            else
            {
                for (int i = 0; i < v.Points.Count - 1; i++)
                {
                    curves.Add(CreateRigid(document, v, v.Points[i], v.Points[i + 1]));
                }
            }

            foreach (Element curve in curves)
            {
                ApplySize(context, curve, v);
            }

            document.Regenerate();
            if (v.Fittings && !IsFlexible(v.Kind))
            {
                for (int i = 0; i < curves.Count - 1; i++)
                {
                    FamilyInstance? fitting = AddFitting(context, document, curves[i], curves[i + 1], v.Points[i], v.Points[i + 1], v.Points[i + 2], i + 1);
                    if (fitting is not null)
                    {
                        fittings.Add(fitting);
                    }
                }
            }
        });

        foreach (Element element in curves.Concat(fittings))
        {
            context.RecordCreated(element);
        }

        double lengthFeet = curves.Sum(c => c is MEPCurve { Location: LocationCurve { Curve: { } curve } } ? curve.Length : 0);
        return new CreateMepCurveResult(
            v.Kind,
            curves.Select(RevitElements.ToRef).ToList(),
            fittings.Select(RevitElements.ToRef).ToList(),
            AnalysisSupport.Metres(lengthFeet),
            RevitElements.ToRef(v.Type),
            _text.Create(v.Type.Name, DataClass.Technical),
            v.SystemType is null ? null : RevitElements.ToRef(v.SystemType));
    }

    private static bool IsFlexible(string kind) => kind is MepCurveKinds.FlexDuct or MepCurveKinds.FlexPipe;

    private static Element CreateRigid(Document document, Validated v, XYZ start, XYZ end)
    {
        ElementId type = v.Type.Id;
        ElementId level = v.Level.Id;
        ElementId? system = v.SystemType?.Id;
        try
        {
            return v.Kind switch
            {
                // Duct.Create(Document, ElementId, ElementId, ElementId, XYZ, XYZ): since Revit 2014.
                MepCurveKinds.Duct => Duct.Create(document, system!, type, level, start, end),

                // Pipe.Create(Document, ElementId, ElementId, ElementId, XYZ, XYZ): since Revit 2014.
                MepCurveKinds.Pipe => Pipe.Create(document, system!, type, level, start, end),

                // CableTray.Create and Conduit.Create (type, start, end, level): no since tag (old).
                MepCurveKinds.CableTray => CableTray.Create(document, type, start, end, level),
                _ => Conduit.Create(document, type, start, end, level),
            };
        }
        catch (Autodesk.Revit.Exceptions.ArgumentException ex)
        {
            throw Refused(RevitMessage.Of(ex));
        }
    }

    private static Element CreateFlexible(Document document, Validated v)
    {
        try
        {
            return v.Kind == MepCurveKinds.FlexDuct

                // FlexDuct.Create(Document, ElementId, ElementId, ElementId, IList<XYZ>): since Revit 2014.
                ? FlexDuct.Create(document, v.SystemType!.Id, v.Type.Id, v.Level.Id, v.Points)

                // FlexPipe.Create(Document, ElementId, ElementId, ElementId, IList<XYZ>): since Revit 2014.
                : FlexPipe.Create(document, v.SystemType!.Id, v.Type.Id, v.Level.Id, v.Points);
        }
        catch (Autodesk.Revit.Exceptions.ArgumentException ex)
        {
            throw Refused(RevitMessage.Of(ex));
        }
    }

    private static BimproxyException Refused(string detail) => new(
        ErrorCodes.InvalidArguments,
        "Revit refused to create the curve: " + detail,
        "Check the type, the system type, the level and that consecutive points are not too close together (the error of a too short segment gives the minimum).");

    private static void ApplySize<TRequest>(WriteContext<TRequest> context, Element curve, Validated v)
        where TRequest : BIMproxy.Contracts.Requests.WriteRequest
    {
        if (v.Diameter is null && v.Width is null && v.Height is null)
        {
            return;
        }

        bool ok = true;
        if (v.Diameter is { } diameter)
        {
            BuiltInParameter name = v.Kind switch
            {
                MepCurveKinds.Conduit => BuiltInParameter.RBS_CONDUIT_DIAMETER_PARAM,
                MepCurveKinds.Pipe or MepCurveKinds.FlexPipe => BuiltInParameter.RBS_PIPE_DIAMETER_PARAM,
                _ => BuiltInParameter.RBS_CURVE_DIAMETER_PARAM,
            };
            ok &= SetFeet(curve, name, diameter) || (name == BuiltInParameter.RBS_PIPE_DIAMETER_PARAM && SetFeet(curve, BuiltInParameter.RBS_CURVE_DIAMETER_PARAM, diameter));
        }

        if (v.Width is { } width)
        {
            ok &= SetFeet(curve, v.Kind == MepCurveKinds.CableTray ? BuiltInParameter.RBS_CABLETRAY_WIDTH_PARAM : BuiltInParameter.RBS_CURVE_WIDTH_PARAM, width);
        }

        if (v.Height is { } height)
        {
            ok &= SetFeet(curve, v.Kind == MepCurveKinds.CableTray ? BuiltInParameter.RBS_CABLETRAY_HEIGHT_PARAM : BuiltInParameter.RBS_CURVE_HEIGHT_PARAM, height);
        }

        if (!ok)
        {
            context.Warn("size_not_set", "Revit did not accept the size on element " + RevitElements.ToInt64(curve.Id).ToString(CultureInfo.InvariantCulture)
                + " (the type shape may not match: a round type takes 'diameter', a rectangular type 'width' and 'height').");
        }
    }

    private static bool SetFeet(Element element, BuiltInParameter name, double feet) =>
        element.get_Parameter(name) is { IsReadOnly: false } parameter && parameter.Set(feet);

    private static FamilyInstance? AddFitting<TRequest>(WriteContext<TRequest> context, Document document, Element a, Element b, XYZ before, XYZ joint, XYZ after, int index)
        where TRequest : BIMproxy.Contracts.Requests.WriteRequest
    {
        Connector? first = MepSupport.NearestFree(a, joint);
        Connector? second = MepSupport.NearestFree(b, joint);
        if (first is null || second is null)
        {
            context.Warn("fitting_not_created", "No free connector at point " + index.ToString(CultureInfo.InvariantCulture) + ".");
            return null;
        }

        XYZ directionA = (joint - before).Normalize();
        XYZ directionB = (after - joint).Normalize();
        bool aligned = directionA.CrossProduct(directionB).GetLength() < 1e-6 && directionA.DotProduct(directionB) > 0;
        try
        {
            // Creation.Document.NewElbowFitting and NewUnionFitting: no since tag (old).
            return aligned ? document.Create.NewUnionFitting(first, second) : document.Create.NewElbowFitting(first, second);
        }
        catch (Exception ex) when (ex is Autodesk.Revit.Exceptions.ArgumentException or Autodesk.Revit.Exceptions.InvalidOperationException)
        {
            context.Warn(
                "fitting_not_created",
                "Revit did not create the " + (aligned ? "union" : "elbow") + " at point " + index.ToString(CultureInfo.InvariantCulture)
                + ": " + RevitMessage.Of(ex) + " Check the routing preferences of the type and the angle (an elbow takes about 2 to 95 degrees).");
            return null;
        }
    }

    private static Validated Validate(Document document, CreateMepCurveRequest request)
    {
        string kind = request.Kind;
        if (kind is not (MepCurveKinds.Duct or MepCurveKinds.Pipe or MepCurveKinds.CableTray or MepCurveKinds.Conduit or MepCurveKinds.FlexDuct or MepCurveKinds.FlexPipe))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'kind' must be 'duct', 'pipe', 'cable_tray', 'conduit', 'flex_duct' or 'flex_pipe'.",
                "For example {\"kind\": \"duct\"}.");
        }

        if (request.Points is not { Count: >= 2 and <= MepCreationTools.MaxPoints } raw)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'points' must hold 2 to 100 points.", "For example [[0, 0, 3], [10, 0, 3]]: x, y, z in metres.");
        }

        Transform toInternal = AnalysisSupport.ProjectToInternal(document);
        var points = new List<XYZ>(raw.Count);
        foreach (IReadOnlyList<double> p in raw)
        {
            if (p is not { Count: 3 } || p.Any(c => double.IsNaN(c) || double.IsInfinity(c)))
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "Every point must be [x, y, z] in metres.", "For example [10, 5, 3].");
            }

            points.Add(AnalysisSupport.ToInternal(toInternal, (p[0], p[1], p[2])));
        }

        // Application.ShortCurveTolerance: since Revit 2014. Revit refuses MEP curves under 1/10 inch.
        double minimum = Math.Max(document.Application.ShortCurveTolerance * 10, 0.1 / 12);
        for (int i = 0; i < points.Count - 1; i++)
        {
            if (points[i].DistanceTo(points[i + 1]) < minimum)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "Two consecutive points are closer than the minimum segment length of this model (" + MepSupport.Format(Math.Ceiling(UnitUtils.ConvertFromInternalUnits(minimum, UnitTypeId.Millimeters))) + " mm).",
                    "Remove duplicate points or move them apart.");
            }
        }

        Level level = WallSupport.ResolveLevel(document, request.LevelId, "levelId");
        double? diameter = Size(request.Diameter, "diameter");
        double? width = Size(request.Width, "width");
        double? height = Size(request.Height, "height");
        if ((width is null) != (height is null) && kind is MepCurveKinds.Duct or MepCurveKinds.CableTray)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'width' and 'height' go together.", "For a 400 x 200 mm duct pass \"width\": 0.4, \"height\": 0.2.");
        }

        if (diameter is not null && width is not null)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "Pass either 'diameter' or 'width' and 'height'.", "A round curve takes 'diameter', a rectangular one 'width' and 'height'.");
        }

        if ((width is not null && kind is not (MepCurveKinds.Duct or MepCurveKinds.CableTray))
            || (diameter is not null && kind is MepCurveKinds.CableTray))
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "This size does not fit the kind '" + kind + "'.", "Ducts take 'diameter' or 'width' and 'height'; cable trays 'width' and 'height'; pipes, conduits and flex curves 'diameter'.");
        }

        bool rectangular = width is not null;
        ElementType type = ResolveType(document, kind, request.TypeId, rectangular, diameter is not null);
        ElementType? system = null;
        bool defaulted = false;
        if (kind is MepCurveKinds.Duct or MepCurveKinds.Pipe or MepCurveKinds.FlexDuct or MepCurveKinds.FlexPipe)
        {
            (system, defaulted) = ResolveSystemType(document, kind, request.SystemTypeId);
        }

        return new Validated(
            kind,
            points,
            level,
            type,
            system,
            defaulted,
            diameter is null ? null : WallSupport.MetresToFeet(diameter.Value),
            width is null ? null : WallSupport.MetresToFeet(width.Value),
            height is null ? null : WallSupport.MetresToFeet(height.Value),
            request.Fittings ?? false);
    }

    private static double? Size(double? value, string name)
    {
        if (value is null)
        {
            return null;
        }

        if (double.IsNaN(value.Value) || double.IsInfinity(value.Value) || value <= 0 || value > 10)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'" + name + "' must be a positive size in metres (at most 10).", "For example 0.2 for 200 mm.");
        }

        return value;
    }

    private static ElementType ResolveType(Document document, string kind, long? typeId, bool rectangular, bool round)
    {
        Type typeClass = kind switch
        {
            MepCurveKinds.Duct => typeof(DuctType),
            MepCurveKinds.Pipe => typeof(PipeType),
            MepCurveKinds.CableTray => typeof(CableTrayType),
            MepCurveKinds.Conduit => typeof(ConduitType),
            MepCurveKinds.FlexDuct => typeof(FlexDuctType),
            _ => typeof(FlexPipeType),
        };

        if (typeId is { } id)
        {
            if (id > 0 && document.GetElement(new ElementId(id)) is ElementType given && typeClass.IsInstanceOfType(given))
            {
                return given;
            }

            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'typeId' is not a " + kind + " type of this document.",
                "Call list_mep_systems: 'curveTypes' lists the types with their kind.",
                ErrorDetails.Technical(("typeId", id.ToString(CultureInfo.InvariantCulture))));
        }

        List<ElementType> all;
        using (var collector = new FilteredElementCollector(document))
        {
            all = collector.OfClass(typeClass).Cast<ElementType>().OrderBy(t => RevitElements.ToInt64(t.Id)).ToList();
        }

        if (all.Count == 0)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "The model has no " + kind + " type.",
                "Use a project made from a mechanical, electrical, plumbing or systems template.");
        }

        ConnectorProfileType? wanted = kind == MepCurveKinds.Duct ? (rectangular ? ConnectorProfileType.Rectangular : round ? ConnectorProfileType.Round : null) : null;
        if (wanted is not null)
        {
            // MEPCurveType.Shape: no since tag (old).
            ElementType? fit = all.FirstOrDefault(t => t is MEPCurveType curveType && curveType.Shape == wanted);
            if (fit is not null)
            {
                return fit;
            }
        }

        return all[0];
    }

    private static (ElementType Type, bool Defaulted) ResolveSystemType(Document document, string kind, long? systemTypeId)
    {
        bool duct = kind is MepCurveKinds.Duct or MepCurveKinds.FlexDuct;
        if (systemTypeId is { } id)
        {
            bool valid = id > 0
                // Duct.IsHvacSystemTypeId: since Revit 2014. Pipe.IsPipingSystemTypeId: since Revit 2014.
                && (duct ? Duct.IsHvacSystemTypeId(document, new ElementId(id)) : Pipe.IsPipingSystemTypeId(document, new ElementId(id)));
            if (!valid || document.GetElement(new ElementId(id)) is not ElementType type)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "'systemTypeId' is not a " + (duct ? "duct (HVAC)" : "piping") + " system type.",
                    "Call list_mep_systems: 'systemTypes' lists them.",
                    ErrorDetails.Technical(("systemTypeId", id.ToString(CultureInfo.InvariantCulture))));
            }

            return (type, false);
        }

        List<ElementType> all;
        using (var collector = new FilteredElementCollector(document))
        {
            all = (duct ? collector.OfClass(typeof(MechanicalSystemType)) : collector.OfClass(typeof(PipingSystemType)))
                .Cast<ElementType>().OrderBy(t => RevitElements.ToInt64(t.Id)).ToList();
        }

        MEPSystemClassification preferred = duct ? MEPSystemClassification.SupplyAir : MEPSystemClassification.DomesticColdWater;
        ElementType? chosen = all.FirstOrDefault(t => t is MEPSystemType { SystemClassification: { } c } && c == preferred) ?? all.FirstOrDefault();
        return chosen is null
            ? throw new BimproxyException(ErrorCodes.InvalidArguments, "The model has no " + (duct ? "duct" : "piping") + " system type.", "Use a project made from a mechanical, plumbing or systems template.")
            : (chosen, true);
    }

    private sealed record Validated(
        string Kind,
        IList<XYZ> Points,
        Level Level,
        ElementType Type,
        ElementType? SystemType,
        bool SystemWasDefaulted,
        double? Diameter,
        double? Width,
        double? Height,
        bool Fittings);
}
