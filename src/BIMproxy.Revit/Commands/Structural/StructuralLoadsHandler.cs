// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Structural;
using BIMproxy.Core.Content;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Privacy;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Structural;

/// <summary>Handler for <c>structural_loads</c> (structure, Write): creates hosted point, line and area loads.</summary>
public sealed class StructuralLoadsHandler : RevitWriteHandler<StructuralLoadsRequest, StructuralLoadsResult>
{
    private const int MaxLoadsToSet = 200;

    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    public StructuralLoadsHandler(ToolHandlerServices services, ModelTextFactory text)
        : base(services)
    {
        _text = text ?? throw new ArgumentNullException(nameof(text));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => StructuralElementTools.StructuralLoads;

    /// <inheritdoc />
    protected override JsonTypeInfo<StructuralLoadsRequest> RequestTypeInfo => ContractsJsonContext.Default.StructuralLoadsRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<WriteResult<StructuralLoadsResult>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseWriteResultStructuralLoadsResult;

    /// <inheritdoc />
    protected override UnitsInfo? Units => UnitsInfo.MetresProject;

    /// <inheritdoc />
    protected override WritePlan Plan(WriteContext<StructuralLoadsRequest> context)
    {
        Document document = context.Document.Document;
        StructuralLoadsRequest request = context.Request;
        switch (request.Operation)
        {
            case LoadOperations.CreatePoint:
            case LoadOperations.CreateLine:
            case LoadOperations.CreateArea:
                _ = ValidateCreate(document, request);
                return new WritePlan(1, 0, 0, DeletedElementKinds.None, "Create 1 structural load.");
            case LoadOperations.Set:
                return new WritePlan(0, ValidateSet(document, request).Loads.Count, 0, DeletedElementKinds.None, "Change structural loads.");
            case LoadOperations.CreateLoadCase:
                _ = ValidateLoadCase(document, request);
                return new WritePlan(1, 0, 0, DeletedElementKinds.None, "Create 1 load case.");
            case LoadOperations.CreateLoadCombination:
                _ = ValidateCombination(document, request, creating: true);
                return new WritePlan(1, 0, 0, DeletedElementKinds.None, "Create 1 load combination.");
            case LoadOperations.SetLoadCombination:
                _ = ValidateCombination(document, request, creating: false);
                return new WritePlan(0, 1, 0, DeletedElementKinds.None, "Change 1 load combination.");
            default:
                throw UnknownOperation();
        }
    }

    /// <inheritdoc />
    protected override StructuralLoadsResult Apply(WriteContext<StructuralLoadsRequest> context)
    {
        Document document = context.Document.Document;
        StructuralLoadsRequest request = context.Request;
        switch (request.Operation)
        {
            case LoadOperations.CreatePoint:
            case LoadOperations.CreateLine:
            case LoadOperations.CreateArea:
                return Create(context, ValidateCreate(document, request));
            case LoadOperations.Set:
                return Set(context, ValidateSet(document, request));
            case LoadOperations.CreateLoadCase:
                return CreateLoadCase(context, ValidateLoadCase(document, request));
            case LoadOperations.CreateLoadCombination:
            case LoadOperations.SetLoadCombination:
                return WriteCombination(context, ValidateCombination(document, request, request.Operation == LoadOperations.CreateLoadCombination));
            default:
                throw UnknownOperation();
        }
    }

    private static BimproxyException UnknownOperation() =>
        new(ErrorCodes.InvalidArguments, "Unknown operation.", "Use 'create_point', 'create_line', 'create_area', 'set' or 'create_load_case', 'create_load_combination' or 'set_load_combination'.");

    private StructuralLoadsResult Create(WriteContext<StructuralLoadsRequest> context, CreatePlan plan)
    {
        Document document = context.Document.Document;
        Element load = context.Transaction("BIMproxy: create structural load", () =>
        {
            Element created = CreateLoad(document, plan);
            if (plan.LoadCase is { } loadCase)
            {
                ((LoadBase)created).LoadCaseId = loadCase.Id;
            }

            document.Regenerate();
            return created;
        });

        context.RecordCreated(load);
        return new StructuralLoadsResult(context.Request.Operation, [StructuralLoadReading.Describe(_text, document, load)], [], [], [], false);
    }

    private static Element CreateLoad(Document document, CreatePlan plan)
    {
        try
        {
            Element? created = plan.Kind switch
            {
                "point" => PointLoad.Create(document, plan.Host, plan.Point!, plan.Force, plan.Moment ?? XYZ.Zero, (PointLoadType?)null),
                "line" when plan.Curve is not null => LineLoad.Create(document, plan.Host, plan.Curve, plan.Force, plan.Moment ?? XYZ.Zero, (LineLoadType?)null),
                "line" => LineLoad.Create(document, plan.Host, plan.Force, plan.Moment ?? XYZ.Zero, (LineLoadType?)null),
                _ => AreaLoad.Create(document, plan.Host, plan.Force, (AreaLoadType?)null),
            };
            return created ?? throw new BimproxyException(
                ErrorCodes.RevitFailure,
                "Revit did not create the load.",
                "Check that the analytical model of the host is enabled and that the host accepts this kind of load.");
        }
        catch (Autodesk.Revit.Exceptions.InvalidOperationException ex)
        {
            throw new BimproxyException(
                ErrorCodes.RevitFailure,
                "Revit could not assign the default load type to the new load.",
                "Check that the project has a point, line or area load type.",
                ex);
        }
        catch (Autodesk.Revit.Exceptions.ArgumentException ex)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Revit refused the load on this host.",
                "Check that the host accepts this kind of load, the point or segment lies on it and force or moment is not zero.",
                ex);
        }
    }

    private StructuralLoadsResult Set(WriteContext<StructuralLoadsRequest> context, SetPlan plan)
    {
        Document document = context.Document.Document;
        var captured = new List<UndoOperation>(plan.Loads.Count);
        context.Transaction("BIMproxy: set structural loads", () =>
        {
            // Undo operations are recorded after the commit: a rollback must not leave them behind.
            captured.Clear();
            foreach (Element load in plan.Loads)
            {
                captured.Add(StructuralLoadSupport.CaptureOperation(load));
                try
                {
                    StructuralLoadSupport.Apply(load, plan.Force, plan.Moment);
                }
                catch (Autodesk.Revit.Exceptions.InvalidOperationException ex)
                {
                    throw new BimproxyException(
                        ErrorCodes.RevitFailure,
                        "Revit refused to change one of the loads in its current state.",
                        "Check that the load is not a reaction and is editable.",
                        ex);
                }
                catch (Autodesk.Revit.Exceptions.ArgumentException ex)
                {
                    throw new BimproxyException(
                        ErrorCodes.InvalidArguments,
                        "Revit refused the force or moment of one of the loads.",
                        "A load needs a force or a moment that is not zero.",
                        ex);
                }
            }
        });

        foreach (UndoOperation operation in captured)
        {
            context.RecordUndoOperation(operation);
        }

        foreach (Element load in plan.Loads)
        {
            context.RecordModified(load);
        }

        return new StructuralLoadsResult(LoadOperations.Set, plan.Loads.Select(l => StructuralLoadReading.Describe(_text, document, l)).ToList(), [], [], [], false);
    }

    private StructuralLoadsResult CreateLoadCase(WriteContext<StructuralLoadsRequest> context, LoadCasePlan plan)
    {
        Document document = context.Document.Document;
        LoadCase created = context.Transaction("BIMproxy: create load case", () =>
        {
            try
            {
                return LoadCase.Create(document, plan.Name, plan.Nature.Id, plan.Category)
                    ?? throw new BimproxyException(ErrorCodes.RevitFailure, "Revit did not create the load case.", "Check the name and the nature.");
            }
            catch (Autodesk.Revit.Exceptions.InvalidOperationException ex)
            {
                throw new BimproxyException(
                    ErrorCodes.RevitFailure,
                    "Revit refused to create the load case in the current state of the model.",
                    "Retry once the other edits are finished.",
                    ex);
            }
            catch (Autodesk.Revit.Exceptions.ArgumentException ex)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "Revit refused the name of the load case.",
                    "Use a name that no other load case has, without the characters { } [ ] | ; < > ? ` ~.",
                    ex);
            }
        });

        context.RecordCreated(created);
        return new StructuralLoadsResult(LoadOperations.CreateLoadCase, [], [StructuralLoadReading.DescribeCase(_text, document, created)], [], [], false);
    }

    private StructuralLoadsResult WriteCombination(WriteContext<StructuralLoadsRequest> context, CombinationPlan plan)
    {
        Document document = context.Document.Document;
        UndoOperation? before = plan.Existing is null ? null : StructuralLoadSupport.CaptureCombination(plan.Existing);
        LoadCombination combination = context.Transaction(plan.Existing is null ? "BIMproxy: create load combination" : "BIMproxy: set load combination", () =>
        {
            try
            {
                LoadCombination target = plan.Existing
                    ?? LoadCombination.Create(document, plan.Name!, plan.Type ?? LoadCombinationType.Combination, plan.State ?? LoadCombinationState.Ultimate)
                    ?? throw new BimproxyException(ErrorCodes.RevitFailure, "Revit did not create the load combination.", "Check the name.");
                if (plan.Existing is not null)
                {
                    target.Type = plan.Type ?? target.Type;
                    target.State = plan.State ?? target.State;
                }

                if (plan.Components is not null)
                {
                    target.SetComponents(plan.Components);
                }

                return target;
            }
            catch (Autodesk.Revit.Exceptions.ArgumentException ex)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "Revit refused the load combination.",
                    "Use a name that no other load combination has, without the characters { } [ ] | ; < > ? ` ~.",
                    ex);
            }
        });

        if (before is not null)
        {
            context.RecordUndoOperation(before);
            context.RecordModified(combination);
        }
        else
        {
            context.RecordCreated(combination);
        }

        LoadCombinationInfo info = StructuralLoadReading.DescribeCombination(_text, combination, withFactors: true);
        return new StructuralLoadsResult(context.Request.Operation, [], [], [], [info], false);
    }

    private static CombinationPlan ValidateCombination(Document document, StructuralLoadsRequest request, bool creating)
    {
        LoadCombination? existing = null;
        if (creating)
        {
            if (string.IsNullOrWhiteSpace(request.Name))
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "'name' is required.", "For example \"ULS 1.35G + 1.5Q\".");
            }

            if (request.Components is null)
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "'components' is required.", "For example [{\"id\": 301, \"factor\": 1.35}].");
            }
        }
        else
        {
            existing = request.CombinationId is { } id && id > 0 ? document.GetElement(new ElementId(id)) as LoadCombination : null;
            if (existing is null)
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "'combinationId' is not a load combination of this document.", "Call list_structural_loads.");
            }

            if (request.Components is null && request.CombinationType is null && request.State is null)
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "Pass 'components', 'combinationType' and/or 'state'.", "Components replace the existing ones.");
            }
        }

        List<LoadComponent>? components = null;
        if (request.Components is { } inputs)
        {
            if (inputs.Count is < 1 or > 50 || inputs.Select(i => i.Id).Distinct().Count() != inputs.Count)
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "'components' needs 1 to 50 distinct load cases or combinations.", "Each one appears once, with its factor.");
            }

            components = new List<LoadComponent>(inputs.Count);
            foreach (LoadComponentInput input in inputs)
            {
                Element? source = input.Id > 0 ? document.GetElement(new ElementId(input.Id)) : null;
                if (source is not (LoadCase or LoadCombination) || (existing is not null && source.Id == existing.Id))
                {
                    throw new BimproxyException(
                        ErrorCodes.InvalidArguments,
                        "A component is not a load case or another load combination of this document.",
                        "Call list_structural_loads.",
                        ErrorDetails.Technical(("id", input.Id.ToString(CultureInfo.InvariantCulture))));
                }

                if (double.IsNaN(input.Factor) || double.IsInfinity(input.Factor))
                {
                    throw new BimproxyException(ErrorCodes.InvalidArguments, "A factor is not a finite number.", "For example 1.35.");
                }

                components.Add(new LoadComponent(source.Id, input.Factor));
            }
        }

        LoadCombinationType? type = request.CombinationType switch
        {
            null => null,
            LoadCombinationTypes.Combination => LoadCombinationType.Combination,
            LoadCombinationTypes.Envelope => LoadCombinationType.Envelope,
            _ => throw new BimproxyException(ErrorCodes.InvalidArguments, "Unknown 'combinationType'.", "Use 'combination' or 'envelope'."),
        };
        LoadCombinationState? state = request.State is null ? null : ParseState(request.State);
        return new CombinationPlan(existing, request.Name?.Trim(), type, state, components);
    }

    // Revit 2024 and 2025 know only 'ultimate' and 'serviceability': the other names parse on 2026 and later.
    private static LoadCombinationState ParseState(string state)
    {
        string name = string.Concat(state.Split('_').Select(w => char.ToUpperInvariant(w[0]) + w.Substring(1)));
        if (Enum.TryParse(name, out LoadCombinationState parsed) && EnumValues.All<LoadCombinationState>().Contains(parsed))
        {
            return parsed;
        }

        throw new BimproxyException(
            ErrorCodes.InvalidArguments,
            "This state is not available in this version of Revit.",
            "Use 'ultimate' or 'serviceability'.");
    }

    private static CreatePlan ValidateCreate(Document document, StructuralLoadsRequest request)
    {
        string kind = request.Operation switch
        {
            LoadOperations.CreatePoint => "point",
            LoadOperations.CreateLine => "line",
            _ => "area",
        };
        if (request.HostId is not { } hostId)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'hostId' is required.", "Pass the id of an analytical member or panel, or of its beam, column, wall or floor.");
        }

        ElementId host = ResolveHost(document, hostId, kind);
        double[]? force = StructuralElementSupport.OptionalTriple(request.Force, "force");
        double[]? moment = StructuralElementSupport.OptionalTriple(request.Moment, "moment");
        if (kind == "area" && moment is not null)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "Area loads have no moment.", "Pass 'force' in kN/m2.");
        }

        if (kind == "area" ? force is null || IsZero(force) : IsZero(force) && IsZero(moment))
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                kind == "area" ? "An area load needs a force that is not zero." : "A load needs a force or a moment that is not zero.",
                "For example \"force\": [0, 0, -5].");
        }

        XYZ forceVector = force is null ? XYZ.Zero : StructuralLoadSupport.ToInternal(force, ForceUnitFor(kind));
        XYZ? momentVector = moment is null ? null : StructuralLoadSupport.ToInternal(moment, MomentUnitFor(kind));
        LoadCase? loadCase = null;
        if (request.LoadCaseId is { } caseId)
        {
            loadCase = caseId > 0 ? document.GetElement(new ElementId(caseId)) as LoadCase : null;
            if (loadCase is null)
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "'loadCaseId' is not a load case of this document.", "Call structural_loads with operation 'list'.");
            }
        }

        XYZ? point = null;
        Curve? curve = null;
        if (kind == "point")
        {
            // AnalyticalElement as host: the analytical element exists, checked by ResolveHost.
            var analytical = (AnalyticalElement)document.GetElement(host);
            point = request.Point is null
                ? StructuralLoadSupport.MiddleOf(analytical)
                : StructuralElementSupport.ToInternalPoint(document, request.Point, "point");
            if (point is null)
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "The host has no usable position for a point load.", "Pass 'point' on the host.");
            }

            if (!PointLoad.IsPointInsideHostBoundaries(document, host, point))
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "'point' is not on the host.", "Pass a point on the member axis or inside the panel.");
            }
        }
        else if (kind == "line" && (request.Start is not null || request.End is not null))
        {
            if (request.Start is null || request.End is null)
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "Pass both 'start' and 'end', or neither for the whole member.", "Points are [x, y, z] in metres.");
            }

            curve = StructuralElementSupport.BoundLine(
                document,
                StructuralElementSupport.ToInternalPoint(document, request.Start, "start"),
                StructuralElementSupport.ToInternalPoint(document, request.End, "end"),
                "loaded segment");

            if (!LineLoad.IsCurveInsideHostBoundaries(document, host, curve))
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "The segment from 'start' to 'end' is not on the host.", "Pass two points on the member axis.");
            }
        }

        return new CreatePlan(kind, host, forceVector, momentVector, point, curve, loadCase);
    }

    private static SetPlan ValidateSet(Document document, StructuralLoadsRequest request)
    {
        List<long> ids = StructuralElementSupport.Ids(request.Ids, "ids", MaxLoadsToSet);
        double[]? force = StructuralElementSupport.OptionalTriple(request.Force, "force");
        double[]? moment = StructuralElementSupport.OptionalTriple(request.Moment, "moment");
        if (force is null && moment is null)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "Pass 'force' and/or 'moment'.", "For example \"force\": [0, 0, -10].");
        }

        var loads = new List<Element>(ids.Count);
        foreach (long id in ids)
        {
            Element? load = document.GetElement(new ElementId(id));
            if (load is null || StructuralLoadSupport.KindOf(load) is null)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "An id of 'ids' is not a point, line or area load.",
                    "Call structural_loads with operation 'list'.",
                    ErrorDetails.Technical(("id", id.ToString(CultureInfo.InvariantCulture))));
            }

            // Reactions are computed by the analysis, not editable.
            if (((LoadBase)load).IsReaction)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "An id of 'ids' is a reaction load, which the analysis computes and Revit does not let you edit.",
                    "Pass only loads created by hand.",
                    ErrorDetails.Technical(("id", id.ToString(CultureInfo.InvariantCulture))));
            }

            if (!StructuralLoadSupport.IsUniform(load, force is not null, moment is not null))
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "An id of 'ids' is a non-uniform load (different vectors at its points): setting one vector would flatten it.",
                    "Edit non-uniform loads in Revit, or delete and create them again as uniform loads.",
                    ErrorDetails.Technical(("id", id.ToString(CultureInfo.InvariantCulture))));
            }

            if (moment is not null && load is AreaLoad)
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "Area loads have no moment.", "Pass only 'force' for area loads.");
            }

            loads.Add(load);
        }

        // Force and moment are expressed in the unit of the first load: kinds are not mixed, as units differ.
        if (loads.Select(l => l.GetType()).Distinct().Count() > 1)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "'ids' mixes point, line and area loads, whose force units differ.",
                "Call once per kind of load.");
        }

        Element first = loads[0];
        XYZ? forceVector = force is null ? null : StructuralLoadSupport.ToInternal(force, StructuralLoadSupport.ForceUnit(first));
        XYZ? momentVector = moment is null ? null : StructuralLoadSupport.ToInternal(moment, StructuralLoadSupport.MomentUnit(first));
        return new SetPlan(loads, forceVector, momentVector);
    }

    private static LoadCasePlan ValidateLoadCase(Document document, StructuralLoadsRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Name))
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'name' is required.", "For example \"Snow\".");
        }

        LoadNature nature = request.NatureId is { } natureId && natureId > 0 && document.GetElement(new ElementId(natureId)) is LoadNature found
            ? found
            : throw new BimproxyException(ErrorCodes.InvalidArguments, "'natureId' is not a load nature of this document.", "Call structural_loads with operation 'list'.");
        LoadCaseCategory category = request.Category switch
        {
            LoadCaseCategories.Dead => LoadCaseCategory.Dead,
            LoadCaseCategories.Live => LoadCaseCategory.Live,
            LoadCaseCategories.RoofLive => LoadCaseCategory.RoofLive,
            LoadCaseCategories.Snow => LoadCaseCategory.Snow,
            LoadCaseCategories.Wind => LoadCaseCategory.Wind,
            LoadCaseCategories.Seismic => LoadCaseCategory.Seismic,
            LoadCaseCategories.Temperature => LoadCaseCategory.Temperature,
            LoadCaseCategories.Accidental => LoadCaseCategory.Accidental,
            _ => throw new BimproxyException(ErrorCodes.InvalidArguments, "'category' is required.", "Use dead, live, roof_live, snow, wind, seismic, temperature or accidental."),
        };
        return new LoadCasePlan(request.Name!.Trim(), nature, category);
    }

    private static ElementId ResolveHost(Document document, long hostId, string kind)
    {
        Element? element = hostId > 0 ? document.GetElement(new ElementId(hostId)) : null;
        if (element is null)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'hostId' is not an element of this document.", "Pass an analytical member or panel, or a beam, column, wall or floor.");
        }

        ElementId analyticalId = element.Id;
        if (element is not AnalyticalElement)
        {
            AnalyticalToPhysicalAssociationManager? manager = AnalyticalToPhysicalAssociationManager.GetAnalyticalToPhysicalAssociationManager(document);
            analyticalId = manager?.GetAssociatedElementId(element.Id) ?? ElementId.InvalidElementId;
            if (analyticalId == ElementId.InvalidElementId || document.GetElement(analyticalId) is not AnalyticalElement)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "The host has no analytical element.",
                    "Enable the analytical model of the element in Revit, or pass the analytical member or panel id.");
            }
        }

        bool valid = kind switch
        {
            "point" => PointLoad.IsValidHostId(document, analyticalId),
            "line" => LineLoad.IsValidHostId(document, analyticalId),
            _ => AreaLoad.IsValidHostId(document, analyticalId),
        };
        if (!valid)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "The host cannot hold a " + kind + " load.",
                kind == "area" ? "Area loads go on analytical panels (floors, walls)." : "Point and line loads go on analytical members (beams, columns, braces) or panel edges.");
        }

        return analyticalId;
    }

    private static ForgeTypeId ForceUnitFor(string kind) => kind switch
    {
        "point" => UnitTypeId.Kilonewtons,
        "line" => UnitTypeId.KilonewtonsPerMeter,
        _ => UnitTypeId.KilonewtonsPerSquareMeter,
    };

    private static ForgeTypeId MomentUnitFor(string kind) => kind == "point" ? UnitTypeId.KilonewtonMeters : UnitTypeId.KilonewtonMetersPerMeter;

    private static bool IsZero(double[]? vector) => vector is null || vector.All(v => Math.Abs(v) < 1e-12);

    private sealed record CreatePlan(string Kind, ElementId Host, XYZ Force, XYZ? Moment, XYZ? Point, Curve? Curve, LoadCase? LoadCase);

    private sealed record SetPlan(List<Element> Loads, XYZ? Force, XYZ? Moment);

    private sealed record CombinationPlan(LoadCombination? Existing, string? Name, LoadCombinationType? Type, LoadCombinationState? State, List<LoadComponent>? Components);

    private sealed record LoadCasePlan(string Name, LoadNature Nature, LoadCaseCategory Category);
}
