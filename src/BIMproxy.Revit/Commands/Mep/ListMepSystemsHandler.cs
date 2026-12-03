// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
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
using BIMproxy.Core.Paging;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Tools;

namespace BIMproxy.Revit.Commands.Mep;

/// <summary>Handler for <c>list_mep_systems</c> (mep, Read): duct systems, piping systems and electrical circuits, with the types the creation tools need.</summary>
public sealed class ListMepSystemsHandler : RevitToolHandler<ListMepSystemsRequest, ListMepSystemsResult>
{
    private readonly Paginator _paginator;
    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    /// <param name="paginator">Paginator.</param>
    /// <param name="text">Model text factory.</param>
    public ListMepSystemsHandler(ToolHandlerServices services, Paginator paginator, ModelTextFactory text)
        : base(services)
    {
        _paginator = paginator ?? throw new ArgumentNullException(nameof(paginator));
        _text = text ?? throw new ArgumentNullException(nameof(text));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => MepAnalysisTools.ListMepSystems;

    /// <inheritdoc />
    protected override JsonTypeInfo<ListMepSystemsRequest> RequestTypeInfo => ContractsJsonContext.Default.ListMepSystemsRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<ListMepSystemsResult>> ResponseTypeInfo => ContractsJsonContext.Default.ToolResponseListMepSystemsResult;

    /// <inheritdoc />
    protected override UnitsInfo? Units => UnitsInfo.MetresProject;

    /// <inheritdoc />
    protected override ListMepSystemsResult Execute(ToolCall<ListMepSystemsRequest> toolCall)
    {
        PageWindow window = _paginator.GetWindow(toolCall.Request);
        Document document = toolCall.Document.Document;
        string? domain = toolCall.Request.Domain;
        if (domain is not (null or MepDomains.Duct or MepDomains.Piping or MepDomains.Electrical))
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'domain' must be 'duct', 'piping' or 'electrical'.", "Omit 'domain' to list every system.");
        }

        var systems = new List<(string Domain, MEPSystem System)>();
        Collect<MechanicalSystem>(document, MepDomains.Duct, domain, systems);
        Collect<PipingSystem>(document, MepDomains.Piping, domain, systems);
        Collect<ElectricalSystem>(document, MepDomains.Electrical, domain, systems);
        systems = systems
            .OrderBy(s => s.Domain, StringComparer.Ordinal)
            .ThenBy(s => ClassificationOf(s.System), StringComparer.Ordinal)
            .ThenBy(s => RevitElements.ToInt64(s.System.Id))
            .ToList();

        List<MepClassificationTotal> totals = systems
            .GroupBy(s => (s.Domain, Classification: ClassificationOf(s.System)))
            .Select(g => new MepClassificationTotal(g.Key.Domain, g.Key.Classification, g.Count(), g.Sum(s => ElementCount(s.System))))
            .ToList();

        Page<MepSystemInfo> page = Paginator.Paginate(systems, window, s => ToInfo(document, s.Domain, s.System));
        return new ListMepSystemsResult(page.Items, page.TotalCount, page.NextCursor, totals, SystemTypes(document), CurveTypes(document));
    }

    private static void Collect<TSystem>(Document document, string name, string? filter, List<(string Domain, MEPSystem System)> into)
        where TSystem : MEPSystem
    {
        if (filter is not null && filter != name)
        {
            return;
        }

        using var collector = new FilteredElementCollector(document);
        foreach (TSystem system in collector.OfClass(typeof(TSystem)).WhereElementIsNotElementType().Cast<TSystem>())
        {
            into.Add((name, system));
        }
    }

    private static string ClassificationOf(MEPSystem system) => system switch
    {
        MechanicalSystem mechanical => mechanical.SystemType.ToString(),
        PipingSystem piping => piping.SystemType.ToString(),
        ElectricalSystem electrical => electrical.SystemType.ToString(),
        _ => string.Empty,
    };

    // Network (ducts, pipes, fittings), terminals and base equipment: Elements alone holds the terminals only.
    private static int ElementCount(MEPSystem system) => system is ElectricalSystem ? system.Elements?.Size ?? 0 : MepSupport.MembersOf(system).Count;

    private MepSystemInfo ToInfo(Document document, string domain, MEPSystem system)
    {
        ElementType? type = system is ElectricalSystem ? null : document.GetElement(system.GetTypeId()) as ElementType;
        bool piping = system is PipingSystem;
        bool? wellConnected = system switch
        {
            MechanicalSystem m => m.IsWellConnected,
            PipingSystem p => p.IsWellConnected,
            _ => null,
        };

        double? flow = Read(system, piping ? BuiltInParameter.RBS_PIPE_FLOW_PARAM : BuiltInParameter.RBS_DUCT_FLOW_PARAM, UnitTypeId.CubicMetersPerHour);
        double? pressure = Read(system, piping ? BuiltInParameter.RBS_PIPE_STATIC_PRESSURE : BuiltInParameter.RBS_DUCT_STATIC_PRESSURE, UnitTypeId.Pascals);
        ElectricalSystem? circuit = system as ElectricalSystem;
        return new MepSystemInfo(
            RevitElements.ToRef(system),
            _text.Create(system.Name, DataClass.FreeText),
            domain,
            type is null ? null : RevitElements.ToRef(type),
            type is null ? null : _text.Create(type.Name, DataClass.Technical),
            ClassificationOf(system),
            ElementCount(system),
            domain == MepDomains.Electrical ? null : wellConnected,
            circuit is null ? flow : null,
            circuit is null ? pressure : null,
            system.BaseEquipment is { } equipment ? RevitElements.ToRef(equipment) : null,
            circuit is null ? null : _text.Create(circuit.PanelName ?? string.Empty, DataClass.FreeText),
            circuit is null ? null : _text.Create(circuit.CircuitNumber ?? string.Empty, DataClass.Technical),
            circuit is null ? null : Math.Round(UnitUtils.ConvertFromInternalUnits(circuit.ApparentLoad, UnitTypeId.VoltAmperes), 1));
    }

    private static double? Read(Element element, BuiltInParameter name, ForgeTypeId unit) =>
        element.get_Parameter(name) is { HasValue: true, StorageType: StorageType.Double } parameter
            ? Math.Round(UnitUtils.ConvertFromInternalUnits(parameter.AsDouble(), unit), 3)
            : null;

    private List<MepTypeInfo> SystemTypes(Document document)
    {
        var result = new List<MepTypeInfo>();
        using (var collector = new FilteredElementCollector(document))
        {
            foreach (MEPSystemType type in collector.OfClass(typeof(MechanicalSystemType)).Cast<MEPSystemType>().OrderBy(t => RevitElements.ToInt64(t.Id)))
            {
                result.Add(new MepTypeInfo(RevitElements.ToRef(type), _text.Create(type.Name, DataClass.Technical), "duct_system", null, type.SystemClassification.ToString()));
            }
        }

        using (var collector = new FilteredElementCollector(document))
        {
            foreach (MEPSystemType type in collector.OfClass(typeof(PipingSystemType)).Cast<MEPSystemType>().OrderBy(t => RevitElements.ToInt64(t.Id)))
            {
                result.Add(new MepTypeInfo(RevitElements.ToRef(type), _text.Create(type.Name, DataClass.Technical), "piping_system", null, type.SystemClassification.ToString()));
            }
        }

        return result;
    }

    private List<MepTypeInfo> CurveTypes(Document document)
    {
        var result = new List<MepTypeInfo>();
        Add<DuctType>(document, MepCurveKinds.Duct, result);
        Add<PipeType>(document, MepCurveKinds.Pipe, result);
        Add<CableTrayType>(document, MepCurveKinds.CableTray, result);
        Add<ConduitType>(document, MepCurveKinds.Conduit, result);
        Add<FlexDuctType>(document, MepCurveKinds.FlexDuct, result);
        Add<FlexPipeType>(document, MepCurveKinds.FlexPipe, result);
        return result;
    }

    private void Add<TType>(Document document, string kind, List<MepTypeInfo> into)
        where TType : ElementType
    {
        using var collector = new FilteredElementCollector(document);
        foreach (TType type in collector.OfClass(typeof(TType)).Cast<TType>().OrderBy(t => RevitElements.ToInt64(t.Id)))
        {
            string? shape = type is MEPCurveType curveType
                ? curveType.Shape switch
                {
                    ConnectorProfileType.Round => "round",
                    ConnectorProfileType.Rectangular => "rectangular",
                    ConnectorProfileType.Oval => "oval",
                    _ => null,
                }
                : null;
            into.Add(new MepTypeInfo(RevitElements.ToRef(type), _text.Create(type.Name, DataClass.Technical), kind, shape, null));
        }
    }
}
