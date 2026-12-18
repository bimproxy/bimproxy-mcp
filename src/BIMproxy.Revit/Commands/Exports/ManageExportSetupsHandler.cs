// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Exports;
using BIMproxy.Core.Content;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Exports;
using BIMproxy.Core.Privacy;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.Tools;
using ModelText = BIMproxy.Contracts.Model.ModelText;

namespace BIMproxy.Revit.Commands.Exports;

/// <summary><c>manage_export_setups</c> (export, Write): creates or changes a DWG/DXF or DGN export setup.</summary>
public sealed class ManageExportSetupsHandler : RevitWriteHandler<ManageExportSetupsRequest, ManageExportSetupsResult>
{
    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    public ManageExportSetupsHandler(ToolHandlerServices services, ModelTextFactory text)
        : base(services)
    {
        _text = text ?? throw new ArgumentNullException(nameof(text));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => ManageExportSetupsTool.Descriptor;

    /// <inheritdoc />
    protected override JsonTypeInfo<ManageExportSetupsRequest> RequestTypeInfo => ContractsJsonContext.Default.ManageExportSetupsRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<WriteResult<ManageExportSetupsResult>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseWriteResultManageExportSetupsResult;

    /// <inheritdoc />
    protected override bool ShouldSaveUndoRecord => false;

    /// <inheritdoc />
    protected override UndoAvailability BuildUndoHook(WriteContext<ManageExportSetupsRequest> context, WriteChangeSnapshot changes) =>
        context.IsDryRun
            ? UndoAvailability.Unavailable(UndoUnavailableReasons.DryRun)
            : UndoAvailability.Unavailable("an export setup created or changed is restored with Ctrl+Z in Revit");

    /// <inheritdoc />
    protected override WritePlan Plan(WriteContext<ManageExportSetupsRequest> context)
    {
        ExportSetupPlan plan = Prepare(context.Document.Document, context.Request);
        return plan.Operation == ExportSetupOperations.Create
            ? new WritePlan(1, 0, 0, DeletedElementKinds.None, "Create an export setup.")
            : new WritePlan(0, 1, 0, DeletedElementKinds.None, "Change an export setup.");
    }

    /// <inheritdoc />
    protected override ManageExportSetupsResult Apply(WriteContext<ManageExportSetupsRequest> context)
    {
        Document document = context.Document.Document;
        ManageExportSetupsRequest request = context.Request;
        ExportSetupPlan plan = Prepare(document, request);
        string? previous = null;
        string finalName = plan.Name;
        context.Transaction("BIMproxy: " + plan.Operation + " export setup", () =>
        {
            if (plan.Kind == ExportSetupKinds.Dwg)
            {
                ExportDWGSettings settings = plan.Operation == ExportSetupOperations.Create
                    ? CreateDwg(document, plan)
                    : ExportDWGSettings.FindByName(document, plan.Name);
                DWGExportOptions dwg = settings.GetDWGExportOptions();
                DXFExportOptions dxf = settings.GetDXFExportOptions();
                ApplyBase(dwg, request);
                ApplyBase(dxf, request);
                ApplyDwg(dwg, request);
                ApplyDxf(dxf, request);
                settings.SetDWGExportOptions(dwg);
                settings.SetDXFExportOptions(dxf);
                (previous, finalName) = Rename(settings, plan);
            }
            else
            {
                ExportDGNSettings settings = plan.Operation == ExportSetupOperations.Create
                    ? CreateDgn(document, plan)
                    : ExportDGNSettings.FindByName(document, plan.Name);
                DGNExportOptions dgn = settings.GetDGNExportOptions();
                ApplyBase(dgn, request);
                if (request.ExportViewsAsExternalReferences is { } external)
                {
                    dgn.MergedViews = !external;
                }

                settings.SetDGNExportOptions(dgn);
                (previous, finalName) = Rename(settings, plan);
            }

            return true;
        });

        return new ManageExportSetupsResult(
            plan.Operation,
            plan.Kind,
            _text.Create(finalName, DataClass.Technical),
            previous is null ? null : _text.Create(previous, DataClass.Technical),
            plan.OptionNames);
    }

    private static ExportDWGSettings CreateDwg(Document document, ExportSetupPlan plan)
    {
        if (plan.BasedOn is null)
        {
            return ExportDWGSettings.Create(document, plan.Name);
        }

        ExportDWGSettings source = ExportDWGSettings.FindByName(document, plan.BasedOn);
        ExportDWGSettings created = ExportDWGSettings.Create(document, plan.Name, source.GetDWGExportOptions());
        created.SetDXFExportOptions(source.GetDXFExportOptions());
        return created;
    }

    private static ExportDGNSettings CreateDgn(Document document, ExportSetupPlan plan) =>
        plan.BasedOn is null
            ? ExportDGNSettings.Create(document, plan.Name)
            : ExportDGNSettings.Create(document, plan.Name, ExportDGNSettings.FindByName(document, plan.BasedOn).GetDGNExportOptions());

    private static (string? Previous, string Name) Rename(Element settings, ExportSetupPlan plan)
    {
        if (plan.NewName is null || string.Equals(plan.NewName, settings.Name, StringComparison.Ordinal))
        {
            return (null, settings.Name);
        }

        string previous = settings.Name;
        settings.Name = plan.NewName;
        return (previous, plan.NewName);
    }

    private static void ApplyBase(BaseExportOptions options, ManageExportSetupsRequest request)
    {
        if (request.HideScopeBoxes is { } scope)
        {
            options.HideScopeBox = scope;
        }

        if (request.HideReferencePlanes is { } planes)
        {
            options.HideReferencePlane = planes;
        }

        if (request.HideUnreferencedViewTags is { } tags)
        {
            options.HideUnreferenceViewTags = tags;
        }

        if (request.PreserveCoincidentLines is { } lines)
        {
            options.PreserveCoincidentLines = lines;
        }

        if (request.Colors is { } colors)
        {
            options.Colors = colors switch
            {
                "index" => ExportColorMode.IndexColors,
                "trueColor" => ExportColorMode.TrueColor,
                _ => ExportColorMode.TrueColorPerView,
            };
        }
    }

    private static void ApplyDwg(DWGExportOptions options, ManageExportSetupsRequest request)
    {
        if (request.ExportViewsAsExternalReferences is { } external)
        {
            options.MergedViews = !external;
        }

        if (request.SharedCoordinates is { } shared)
        {
            options.SharedCoords = shared;
        }

        if (request.Unit is { } unit)
        {
            options.TargetUnit = ToUnit(unit);
        }
    }

    private static void ApplyDxf(DXFExportOptions options, ManageExportSetupsRequest request)
    {
        if (request.SharedCoordinates is { } shared)
        {
            options.SharedCoords = shared;
        }

        if (request.Unit is { } unit)
        {
            options.TargetUnit = ToUnit(unit);
        }
    }

    private static ExportUnit ToUnit(string unit) => unit switch
    {
        "inch" => ExportUnit.Inch,
        "foot" => ExportUnit.Foot,
        "millimeter" => ExportUnit.Millimeter,
        "centimeter" => ExportUnit.Centimeter,
        "meter" => ExportUnit.Meter,
        _ => ExportUnit.Default,
    };

    private static ExportSetupPlan Prepare(Document document, ManageExportSetupsRequest request)
    {
        ExportSetupPlan plan = ExportSetupRules.Check(request);
        IReadOnlyList<string> existing = Names(document, plan.Kind);
        bool Has(string name) => Canonical(name) is not null;

        // Names are matched case-insensitively but FindByName is exact: it gets the name as the document spells it.
        string? Canonical(string name) => existing.FirstOrDefault(n => string.Equals(n, name, StringComparison.OrdinalIgnoreCase));
        if (plan.Operation == ExportSetupOperations.Create)
        {
            if (Has(plan.Name))
            {
                throw new BimproxyException(ErrorCodes.InvalidArguments, "A setup with this name already exists.", "Choose another name, or use 'modify'.", Choices(existing));
            }
        }
        else if (!Has(plan.Name))
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "This export setup does not exist in the document.", "Use a name from list_export_settings, or 'create' it.", Choices(existing));
        }

        if (plan.BasedOn is not null && !Has(plan.BasedOn))
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'basedOn' is not an export setup of this kind in the document.", "Use a name from list_export_settings.", Choices(existing));
        }

        if (plan.NewName is not null && !string.Equals(plan.NewName, plan.Name, StringComparison.OrdinalIgnoreCase) && Has(plan.NewName))
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "A setup named 'newName' already exists.", "Choose another new name.", Choices(existing));
        }

        return plan with
        {
            Name = Canonical(plan.Name) ?? plan.Name,
            BasedOn = plan.BasedOn is null ? null : Canonical(plan.BasedOn),
        };
    }

    private static List<string> Names(Document document, string kind) =>
        (kind == ExportSetupKinds.Dwg ? ExportDWGSettings.ListNames(document) : ExportDGNSettings.ListNames(document)).ToList();

    private static IReadOnlyDictionary<string, ModelText>? Choices(IReadOnlyList<string> names) =>
        ErrorDetails.Technical(("setups", string.Join(", ", names.Take(20))));
}
