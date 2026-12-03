// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Electrical;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Mep;
using BIMproxy.Core.Content;
using BIMproxy.Core.Errors;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Tools;
using ModelText = BIMproxy.Contracts.Model.ModelText;

namespace BIMproxy.Revit.Commands.Mep;

/// <summary>Handler for <c>get_panel_schedule</c> (mep, Read): panel schedules, their table text and the circuits of the panel.</summary>
public sealed class GetPanelScheduleHandler : RevitToolHandler<GetPanelScheduleRequest, GetPanelScheduleResult>
{
    private const int DefaultMaxRows = 80;
    private const int MaxMaxRows = 200;
    private const int MaxColumns = 40;
    private const int MaxSummaries = 200;

    private static readonly (SectionType Type, string Name)[] Sections =
    [
        (SectionType.Header, "header"),
        (SectionType.Summary, "summary"),
        (SectionType.Body, "body"),
        (SectionType.Footer, "footer"),
    ];

    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    /// <param name="text">Model text factory.</param>
    public GetPanelScheduleHandler(ToolHandlerServices services, ModelTextFactory text)
        : base(services)
    {
        _text = text ?? throw new ArgumentNullException(nameof(text));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => MepAnalysisTools.GetPanelSchedule;

    /// <inheritdoc />
    protected override JsonTypeInfo<GetPanelScheduleRequest> RequestTypeInfo => ContractsJsonContext.Default.GetPanelScheduleRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<GetPanelScheduleResult>> ResponseTypeInfo => ContractsJsonContext.Default.ToolResponseGetPanelScheduleResult;

    /// <inheritdoc />
    protected override UnitsInfo? Units => UnitsInfo.MetresProject;

    /// <inheritdoc />
    protected override GetPanelScheduleResult Execute(ToolCall<GetPanelScheduleRequest> toolCall)
    {
        Document document = toolCall.Document.Document;
        GetPanelScheduleRequest request = toolCall.Request;
        int maxRows = request.MaxRows ?? DefaultMaxRows;
        if (maxRows is < 1 or > MaxMaxRows)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'maxRows' must be between 1 and 200.", "Use a smaller number of rows.");
        }

        if (request.PanelId is not null && request.ScheduleId is not null)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "Pass 'panelId' or 'scheduleId', not both.", "Omit both to list the panel schedules.");
        }

        List<PanelScheduleView> views;
        using (var collector = new FilteredElementCollector(document))
        {
            views = collector.OfClass(typeof(PanelScheduleView)).Cast<PanelScheduleView>()
                .Where(v => !v.IsPanelScheduleTemplate())
                .OrderBy(v => RevitElements.ToInt64(v.Id))
                .ToList();
        }

        if (views.Count == 0)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "The document has no panel schedule.",
                "Create panel schedules in Revit (Analyze tab, Panel Schedules) for the electrical panels, then call again.");
        }

        // The panel of each view is looked up once.
        var panels = new Dictionary<long, FamilyInstance?>();
        foreach (PanelScheduleView view in views)
        {
            panels[RevitElements.ToInt64(view.Id)] = PanelOf(document, view);
        }

        FamilyInstance? PanelFor(PanelScheduleView view) => panels[RevitElements.ToInt64(view.Id)];

        // The result has no cursor: the list is capped (ordered by id) and a warning tells when schedules are left out.
        var summaries = views.Take(MaxSummaries).Select(v => new PanelScheduleSummary(
            RevitElements.ToRef(v),
            _text.Create(v.Name, DataClass.FreeText),
            PanelFor(v) is { } panel ? RevitElements.ToRef(panel) : null,
            PanelFor(v) is { } named ? _text.Create(named.Name, DataClass.FreeText) : null)).ToList();
        if (views.Count > MaxSummaries)
        {
            toolCall.Warn(
                "summaries_truncated",
                "Only the first " + MaxSummaries.ToString(System.Globalization.CultureInfo.InvariantCulture) + " of " + views.Count.ToString(System.Globalization.CultureInfo.InvariantCulture)
                + " panel schedules are listed: pass 'scheduleId' or 'panelId' to read one of the others.");
        }
        if (request.PanelId is null && request.ScheduleId is null)
        {
            return new GetPanelScheduleResult(summaries, null, null, null, [], []);
        }

        PanelScheduleView selected = request.ScheduleId is { } scheduleId
            ? views.FirstOrDefault(v => RevitElements.ToInt64(v.Id) == scheduleId)
                ?? throw new BimproxyException(ErrorCodes.InvalidArguments, "'scheduleId' is not a panel schedule of this document.", "Call get_panel_schedule without arguments to list them.")
            : views.FirstOrDefault(v => PanelFor(v) is { } p && RevitElements.ToInt64(p.Id) == request.PanelId)
                ?? throw new BimproxyException(ErrorCodes.InvalidArguments, "This panel has no panel schedule.", "Call get_panel_schedule without arguments to list the panels that have one.");

        FamilyInstance? panelInstance = PanelFor(selected);
        return new GetPanelScheduleResult(
            summaries,
            RevitElements.ToRef(selected),
            panelInstance is null ? null : RevitElements.ToRef(panelInstance),
            panelInstance is null ? null : _text.Create(panelInstance.Name, DataClass.FreeText),
            ReadSections(selected, maxRows),
            panelInstance is null ? [] : ReadCircuits(panelInstance));
    }

    private static FamilyInstance? PanelOf(Document document, PanelScheduleView view)
    {
        ElementId id = view.GetPanel();
        return id != ElementId.InvalidElementId ? document.GetElement(id) as FamilyInstance : null;
    }

    private List<PanelScheduleSection> ReadSections(PanelScheduleView view, int maxRows)
    {
        var result = new List<PanelScheduleSection>();
        foreach ((SectionType type, string name) in Sections)
        {
            TableSectionData data;
            try
            {
                data = view.GetSectionData(type);
            }
            catch (Exception ex) when (ex is Autodesk.Revit.Exceptions.ArgumentException or Autodesk.Revit.Exceptions.InvalidOperationException)
            {
                // A section the schedule does not have (hidden or not applicable): it is left out of the result.
                continue;
            }

            int columns = Math.Min(data.NumberOfColumns, MaxColumns);
            var rows = new List<ModelText>();
            for (int r = data.FirstRowNumber; r <= data.LastRowNumber && rows.Count < maxRows; r++)
            {
                var cells = new List<string>(columns);
                for (int c = data.FirstColumnNumber; c < data.FirstColumnNumber + columns; c++)
                {
                    // TableView.GetCellText: since Revit 2014. Refuses a cell outside the section (merged or hidden cells).
                    try
                    {
                        cells.Add(view.GetCellText(type, r, c));
                    }
                    catch (Autodesk.Revit.Exceptions.ArgumentException)
                    {
                        cells.Add(string.Empty);
                    }
                    catch (Autodesk.Revit.Exceptions.InvalidOperationException)
                    {
                        cells.Add(string.Empty);
                    }
                }

                rows.Add(_text.Create(string.Join(" | ", cells), DataClass.FreeText));
            }

            result.Add(new PanelScheduleSection(name, data.NumberOfRows, data.NumberOfColumns, rows));
        }

        return result;
    }

    private List<PanelCircuit> ReadCircuits(FamilyInstance panel)
    {
        var result = new List<PanelCircuit>();

        // MEPModel.GetAssignedElectricalSystems: since Revit 2021.
        ISet<ElectricalSystem>? systems = panel.MEPModel?.GetAssignedElectricalSystems();
        if (systems is null)
        {
            return result;
        }

        foreach (ElectricalSystem system in systems.OrderBy(s => s.StartSlot).ThenBy(s => RevitElements.ToInt64(s.Id)))
        {
            var ids = new List<long>();
            if (system.Elements is { } members)
            {
                foreach (Element member in members)
                {
                    ids.Add(RevitElements.ToInt64(member.Id));
                }
            }

            ids.Sort();
            result.Add(new PanelCircuit(
                RevitElements.ToRef(system),
                _text.Create(system.CircuitNumber ?? string.Empty, DataClass.Technical),
                _text.Create(system.LoadName ?? string.Empty, DataClass.FreeText),
                system.PolesNumber,
                Math.Round(UnitUtils.ConvertFromInternalUnits(system.ApparentLoad, UnitTypeId.VoltAmperes), 1),
                Math.Round(UnitUtils.ConvertFromInternalUnits(system.Voltage, UnitTypeId.Volts), 1),
                system.StartSlot,
                ids));
        }

        return result;
    }
}
