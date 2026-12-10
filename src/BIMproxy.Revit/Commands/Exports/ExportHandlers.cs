// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Exports;
using BIMproxy.Core.Content;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Exports;
using BIMproxy.Core.Privacy;
using BIMproxy.Core.Settings;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Naming;
using BIMproxy.Revit.Parameters;
using BIMproxy.Revit.Tools;
using BIMproxy.Revit.Vision;
using ModelText = BIMproxy.Contracts.Model.ModelText;

namespace BIMproxy.Revit.Commands.Exports;

/// <summary>Handler for <c>list_export_settings</c>.</summary>
public sealed class ListExportSettingsHandler : RevitToolHandler<ListExportSettingsRequest, ExportSettingsResult>
{
    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    /// <param name="text">Model text factory.</param>
    public ListExportSettingsHandler(ToolHandlerServices services, ModelTextFactory text)
        : base(services)
    {
        _text = text ?? throw new ArgumentNullException(nameof(text));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => ExportTools.ListExportSettings;

    /// <inheritdoc />
    protected override JsonTypeInfo<ListExportSettingsRequest> RequestTypeInfo => ContractsJsonContext.Default.ListExportSettingsRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<ExportSettingsResult>> ResponseTypeInfo => ContractsJsonContext.Default.ToolResponseExportSettingsResult;

    /// <inheritdoc />
    protected override ExportSettingsResult Execute(ToolCall<ListExportSettingsRequest> toolCall)
    {
        Document document = toolCall.Document.Document;

        // BaseExportOptions.GetPredefinedSetupNames (DWG and DXF share their setups): since Revit 2013.
        IEnumerable<string> dwgDxf = BaseExportOptions.GetPredefinedSetupNames(document);

        // DGNExportOptions.GetPredefinedSetupNames: since Revit 2013.
        IEnumerable<string> dgn = DGNExportOptions.GetPredefinedSetupNames(document);

        // ViewSheetSet.Name and ViewSheetSet.Views: old API, no <since> tag.
        using var elementCollector1 = new FilteredElementCollector(document);
        List<ExportSheetSet> sets = elementCollector1
            .OfClass(typeof(ViewSheetSet))
            .Cast<ViewSheetSet>()
            .OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
            .Select(s => new ExportSheetSet(_text.Create(s.Name, DataClass.Technical), s.Views.Size))
            .ToList();

        // IFCVersion names depend on the Revit version (IFC4x3 appeared later): read them, never hard-code them.
        string[] ifcVersions = ExportHandler.IfcVersionNames();

        // OptionalFunctionalityUtils.IsNavisworksExporterAvailable: since Revit 2014.
        bool nwc = OptionalFunctionalityUtils.IsNavisworksExporterAvailable();

        List<ExportFolderInfo> folders = Services.Settings.Current.EffectiveFiles.Folders
            .Select(f => new ExportFolderInfo(_text.Create(f.Alias, DataClass.Technical), f.Write))
            .ToList();
        return new ExportSettingsResult(
            ExportFormats.All,
            dwgDxf.OrderBy(n => n, StringComparer.OrdinalIgnoreCase).Select(n => _text.Create(n, DataClass.Technical)).ToList(),
            dgn.OrderBy(n => n, StringComparer.OrdinalIgnoreCase).Select(n => _text.Create(n, DataClass.Technical)).ToList(),
            sets,
            ifcVersions,
            nwc,
            folders);
    }
}

/// <summary>
/// Handler for <c>export</c> (toolset export, risk View): writes files to a folder the user allowed, never overwriting
/// without <c>confirm</c>. Revit writes in a staging folder inside the target; the files are moved once the export is over.
/// The model is not changed: formats that Revit exports from a transaction use one that is rolled back.
/// </summary>
public sealed class ExportHandler : RevitToolHandler<ExportRequest, ExportResult>
{
    private const int MaxListedProblems = 10;

    private readonly ModelTextFactory _text;
    private readonly ElementsDataExporter _elementsData;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="services">Shared handler services.</param>
    /// <param name="text">Model text factory.</param>
    /// <param name="categories">Category catalog.</param>
    /// <param name="resolver">Element parameter resolver.</param>
    public ExportHandler(ToolHandlerServices services, ModelTextFactory text, CategoryCatalog categories, ElementParameterResolver resolver)
        : base(services)
    {
        _text = text ?? throw new ArgumentNullException(nameof(text));
        _elementsData = new ElementsDataExporter(categories, resolver, text);
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => ExportTools.Export;

    /// <inheritdoc />
    protected override JsonTypeInfo<ExportRequest> RequestTypeInfo => ContractsJsonContext.Default.ExportRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<ExportResult>> ResponseTypeInfo => ContractsJsonContext.Default.ToolResponseExportResult;

    /// <inheritdoc />
    protected override ExportResult Execute(ToolCall<ExportRequest> toolCall)
    {
        ValidatedExport arguments = ExportArguments.Validate(toolCall.Request);
        Document document = toolCall.Document.Document;
        if (document.IsFamilyDocument)
        {
            throw new BimproxyException(ErrorCodes.WrongDocumentKind, "Exports work on project documents.", "Switch to a project document.");
        }

        var folders = new AllowedFolders(Services.Settings.Current.EffectiveFiles);
        string target = folders.Resolve(toolCall.Request.Folder, toolCall.Request.Subfolder, requireWrite: true, toolCall.Egress);

        var problems = new List<ExportProblem>();
        string baseName = arguments.FileName ?? ExportNaming.Sanitize(document.Title, "export");
        var context = new Run(toolCall, document, arguments, baseName, problems);

        // Everything that can be refused is refused before Revit does any work and before a file is written.
        List<string> expected = Prepare(context);

        // The AI sets 'confirm' itself, so with "Approve in Revit" on for destructive writes, overwriting a file of the user
        // needs the user's own approval in the BIMproxy window (the same mechanism as a destructive write); 'confirm' alone is
        // not enough then. Without approval mode, 'confirm' keeps its meaning.
        bool needsApproval = Services.Settings.Current.EffectiveApprovalMode.RequiresApproval(RiskLevel.Destructive);
        bool approved = needsApproval && Services.Approvals?.TryConsumeGrant(toolCall.CallId, Descriptor.Name) == true;
        bool overwrite = needsApproval ? approved : arguments.Overwrite;
        if (approved)
        {
            toolCall.SetApprovalDecision("approved-revit");
        }

        try
        {
            ExportPublisher.EnsureFree(target, expected, overwrite);
        }
        catch (BimproxyException ex) when (needsApproval && ex.Code == ErrorCodes.ConfirmationRequired)
        {
            throw ApprovalRequired(ex);
        }

        string staging = ExportPublisher.CreateStaging(target);
        IReadOnlyList<PublishedFile> published;
        bool overwrote;
        try
        {
            context.Staging = staging;
            try
            {
                Export(context);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw ExportPublisher.FileFailure(ex);
            }

            toolCall.CancellationToken.ThrowIfCancellationRequested();
            ThrowWhenEveryViewFailed(staging, problems);
            try
            {
                published = ExportPublisher.Publish(staging, target, overwrite, out overwrote);
            }
            catch (BimproxyException ex) when (needsApproval && ex.Code == ErrorCodes.ConfirmationRequired)
            {
                // A file that only appeared during the export (a CAD reference, for example): the user decides too.
                throw ApprovalRequired(ex);
            }
        }
        finally
        {
            ExportPublisher.DeleteStaging(staging);
        }

        var files = new List<ExportedFile>(published.Count);
        foreach (PublishedFile file in published)
        {
            if (folders.ToRelative(file.FullPath) is { } relative)
            {
                files.Add(new ExportedFile(_text.Create(relative.Alias, DataClass.Technical), _text.Create(relative.RelativePath, DataClass.FilePath), file.SizeBytes));
            }
        }

        foreach (ExportProblem problem in problems)
        {
            toolCall.Warn("export_problem", problem.ViewId is { } id ? "View " + id.ToString(CultureInfo.InvariantCulture) + ": " + problem.Reason : problem.Reason);
        }

        toolCall.ReportProgress(1, 1);
        return new ExportResult(arguments.Format, files, problems, overwrote);
    }

    private BimproxyException ApprovalRequired(BimproxyException conflict)
    {
        string count = conflict.Details is not null && conflict.Details.TryGetValue(ExportPublisher.ExistingCountKey, out ModelText existing)
            ? existing.Value
            : "1";
        return new BimproxyException(
            ErrorCodes.ConfirmationRequired,
            "Overwriting existing files needs the user's approval.",
            "Waiting for the user to approve or refuse this change in the BIMproxy window in Revit.",
            ErrorDetails.Technical(
                ("summary", "Overwrite " + count + " existing file(s) in an allowed folder with a new export."),
                ("createCount", "0"),
                ("modifyCount", "0"),
                ("deleteCount", count),
                ("reversible", "false"),
                ("effectiveRisk", "destructive"),
                ("reason", "Overwriting a file that exists requires the user's approval in the BIMproxy window."),
                ("tool", Descriptor.Name),
                ("approvalTarget", ApprovalProtocol.RevitApprovalTarget)));
    }

    private static void ThrowWhenEveryViewFailed(string staging, List<ExportProblem> problems)
    {
        if (problems.Count == 0 || Directory.EnumerateFiles(staging, "*", SearchOption.AllDirectories).Any())
        {
            return;
        }

        var pairs = new List<(string Key, string Value)>();
        for (int i = 0; i < problems.Count && i < MaxListedProblems; i++)
        {
            ExportProblem problem = problems[i];
            pairs.Add(("problem" + (i + 1).ToString(CultureInfo.InvariantCulture), problem.ViewId is { } id ? "View " + id.ToString(CultureInfo.InvariantCulture) + ": " + problem.Reason : problem.Reason));
        }

        throw new BimproxyException(
            ErrorCodes.RevitFailure,
            "Revit could not export any of the views.",
            "See the details for each view, fix them (printable view, options), or try fewer or other views.",
            ErrorDetails.Technical(pairs.ToArray()));
    }

    // ---- preparation -------------------------------------------------------------------------------------------

    private List<string> Prepare(Run run)
    {
        ValidatedExport v = run.Arguments;
        switch (v.Format)
        {
            case ExportFormats.Ifc:
                run.Single = v.ViewScope ? FindView(run.Document, v.ViewIds[0]) : null;
                if (!Enum.TryParse(v.IfcVersion ?? nameof(IFCVersion.Default), ignoreCase: true, out IFCVersion version) || !IfcVersionNames().Contains(version.ToString()))
                {
                    throw Invalid("This IFC version is not offered by this Revit.", "Use one of: " + string.Join(", ", ExportHandler.IfcVersionNames()) + " (see list_export_settings).");
                }

                run.IfcVersion = version;
                return [run.BaseName + ".ifc"];

            case ExportFormats.Nwc:
                // OptionalFunctionalityUtils.IsNavisworksExporterAvailable: since Revit 2014.
                if (!OptionalFunctionalityUtils.IsNavisworksExporterAvailable())
                {
                    throw Invalid(
                        "The Navisworks exporter is not installed in this Revit.",
                        "Tell the user to install the Navisworks NWC export add-in for this Revit version, or export IFC instead.");
                }

                run.Single = v.ViewScope ? FindView(run.Document, v.ViewIds[0]) : null;
                return [run.BaseName + ".nwc"];

            case ExportFormats.Gbxml:
                if (!HasRoomsOrSpaces(run.Document))
                {
                    throw Invalid(
                        "gbXML needs rooms or MEP spaces and there are none with an area.",
                        "Create and place rooms first (create_room), or ask the user to set up the energy analysis in Revit.");
                }

                return [run.BaseName + ".xml"];

            case ExportFormats.RoomDataCsv:
                return [run.BaseName + ".csv"];

            case ExportFormats.ElementsData:
                run.DataCategories = _elementsData.ResolveCategories(v);
                run.Extension = ElementsDataExporter.Extension(v);
                return [run.BaseName + run.Extension];

            case ExportFormats.SharedParameters:
                run.Extension = ".txt";
                return [run.BaseName + run.Extension];
        }

        run.Views = CollectViews(run);
        string extension = v.Format switch
        {
            ExportFormats.Image => v.ImageFormat == "jpg" ? ".jpg" : ".png",
            ExportFormats.ScheduleCsv => v.Tab ? ".tsv" : ".csv",
            _ => "." + ExportArguments.Extension(v.Format),
        };
        run.Extension = extension;

        if (v.Format == ExportFormats.Dwf)
        {
            return [run.BaseName + extension];
        }

        if (v.Format == ExportFormats.Pdf && v.Combine)
        {
            return [run.BaseName + extension];
        }

        // One file per view, named after the view (and the prefix when 'fileName' was given).
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var names = new List<string>(run.Views.Count);
        foreach (View view in run.Views)
        {
            string desired = ExportNaming.Sanitize(
                v.FileName is null ? ViewTitle(view) : (run.Views.Count == 1 ? v.FileName : v.FileName + "-" + ViewTitle(view)),
                "view");
            if (!used.Add(desired))
            {
                desired += "_" + RevitElements.ToInt64(view.Id).ToString(CultureInfo.InvariantCulture);
                _ = used.Add(desired);
            }

            run.DesiredNames[RevitElements.ToInt64(view.Id)] = desired;
            names.Add(desired + extension);
        }

        // A format may add files (CAD references): those are only seen once written, and are checked at the end.
        return names;
    }

    private static List<View> CollectViews(Run run)
    {
        ValidatedExport v = run.Arguments;
        Document document = run.Document;
        var views = new List<View>();
        var seen = new HashSet<long>();

        void Add(View view)
        {
            if (seen.Add(RevitElements.ToInt64(view.Id)))
            {
                views.Add(view);
            }
        }

        foreach (long id in v.ViewIds)
        {
            Add(FindView(document, id));
        }

        foreach (long id in v.SheetIds)
        {
            if (document.GetElement(new ElementId(id)) is not ViewSheet sheet)
            {
                throw Invalid("'sheetIds' holds an id that is not a sheet of this document.", "Use ids returned by list_sheets.");
            }

            Add(sheet);
        }

        if (v.SheetSetName is not null)
        {
            using var elementCollector2 = new FilteredElementCollector(document);
            ViewSheetSet set = elementCollector2
                .OfClass(typeof(ViewSheetSet))
                .Cast<ViewSheetSet>()
                .FirstOrDefault(s => string.Equals(s.Name, v.SheetSetName, StringComparison.OrdinalIgnoreCase))
                ?? throw Invalid("No view/sheet set has this name.", "Use a name from list_export_settings ('sheetSets').");
            foreach (View view in set.Views)
            {
                Add(view);
            }
        }

        var kept = new List<View>();
        foreach (View view in views)
        {
            string? reason = Reject(view, v.Format);
            if (reason is null)
            {
                kept.Add(view);
            }
            else
            {
                run.Problems.Add(new ExportProblem(RevitElements.ToInt64(view.Id), reason));
            }
        }

        if (kept.Count == 0)
        {
            throw Invalid(
                "None of the views can be exported as " + v.Format + ".",
                run.Problems.Count > 0 ? run.Problems[0].Reason : "Pass at least one view.");
        }

        return kept;
    }

    private static string? Reject(View view, string format)
    {
        if (view.IsTemplate)
        {
            return "A view template cannot be exported.";
        }

        if (format == ExportFormats.ScheduleCsv)
        {
            return view is ViewSchedule { IsInternalKeynoteSchedule: false, IsTitleblockRevisionSchedule: false }
                ? null
                : "Not a schedule that can be exported.";
        }

        if (view is ViewSchedule)
        {
            return "A schedule cannot be exported in this format: use format 'schedule_csv'.";
        }

        if (view is ViewSheet { IsPlaceholder: true })
        {
            return "A placeholder sheet has no content.";
        }

        if (format == ExportFormats.Fbx && view is not View3D)
        {
            return "FBX only exports 3D views.";
        }

        // View.CanBePrinted: old API, no <since> tag.
        if (format is ExportFormats.Pdf or ExportFormats.Dwg or ExportFormats.Dxf or ExportFormats.Dgn or ExportFormats.Dwf && !view.CanBePrinted)
        {
            return "This view cannot be printed, so it cannot be exported in this format.";
        }

        return null;
    }

    private static View FindView(Document document, long id) =>
        document.GetElement(new ElementId(id)) as View
        ?? throw Invalid("'viewIds' holds an id that is not a view of this document.", "Use ids returned by list_views, list_sheets or list_schedules.");

    private static string ViewTitle(View view) =>
        view is ViewSheet sheet ? sheet.SheetNumber + " - " + sheet.Name : view.Name;

    private static bool HasRoomsOrSpaces(Document document)
    {
        foreach (BuiltInCategory category in new[] { BuiltInCategory.OST_Rooms, BuiltInCategory.OST_MEPSpaces })
        {
            using var collector = new FilteredElementCollector(document);
            if (collector.OfCategory(category).WhereElementIsNotElementType().OfType<SpatialElement>().Any(s => s.Area > 0))
            {
                return true;
            }
        }

        return false;
    }

    // ---- export -------------------------------------------------------------------------------------------------

    private void Export(Run run)
    {
        switch (run.Arguments.Format)
        {
            case ExportFormats.Pdf:
                ExportPdf(run);
                break;
            case ExportFormats.Dwg:
                ExportEach(run, (view, folder, name) => run.Document.Export(folder, name, new List<ElementId> { view.Id }, CadOptions<DWGExportOptions>(run, DWGExportOptions.GetPredefinedOptions)));
                break;
            case ExportFormats.Dxf:
                ExportEach(run, (view, folder, name) => run.Document.Export(folder, name, new List<ElementId> { view.Id }, CadOptions<DXFExportOptions>(run, DXFExportOptions.GetPredefinedOptions)));
                break;
            case ExportFormats.Dgn:
                ExportEach(run, (view, folder, name) => run.Document.Export(folder, name, new List<ElementId> { view.Id }, CadOptions<DGNExportOptions>(run, DGNExportOptions.GetPredefinedOptions)));
                break;
            case ExportFormats.Fbx:
                ExportEach(run, (view, folder, name) => run.Document.Export(folder, name, ToViewSet([view]), new FBXExportOptions()));
                break;
            case ExportFormats.Image:
                ExportEach(run, (view, folder, name) => ExportImage(run, view, folder, name));
                break;
            case ExportFormats.ScheduleCsv:
                ExportSchedules(run);
                break;
            case ExportFormats.Dwf:
                InRolledBackTransaction(run, () => Require(run, run.Document.Export(run.Staging, run.BaseName, ToViewSet(run.Views), new DWFExportOptions()), "DWF"));
                break;
            case ExportFormats.Ifc:
                InRolledBackTransaction(run, () => Require(run, run.Document.Export(run.Staging, run.BaseName, IfcOptions(run)), "IFC"));
                break;
            case ExportFormats.Nwc:
                try
                {
                    run.Document.Export(run.Staging, run.BaseName, NwcOptions(run));
                }
                catch (Exception ex) when (IsRevitFailure(ex))
                {
                    throw new BimproxyException(ErrorCodes.RevitFailure, "Revit refused the NWC export.", "Check that the Navisworks exporter works in Revit and that the view or model can be exported, or export IFC instead.", ex);
                }

                break;
            case ExportFormats.Gbxml:
                InRolledBackTransaction(run, () => Require(run, run.Document.Export(run.Staging, run.BaseName, new GBXMLExportOptions()), "gbXML"));
                break;
            case ExportFormats.RoomDataCsv:
                ExportRooms(run);
                break;
            case ExportFormats.ElementsData:
                _elementsData.Write(
                    run.Document,
                    run.Arguments,
                    run.DataCategories,
                    run.Call.Egress,
                    run.Staging,
                    run.BaseName,
                    run.Problems,
                    run.Call.ReportProgress,
                    run.Call.CancellationToken);
                break;
            case ExportFormats.SharedParameters:
                SharedParametersExporter.Write(run.Document, Path.Combine(run.Staging, run.BaseName + run.Extension), run.Problems);
                break;
            default:
                throw Invalid("Unknown export format.", "Use one of: " + string.Join(", ", ExportFormats.All) + ".");
        }
    }

    private static void ExportPdf(Run run)
    {
        // PDFExportOptions, Document.Export(string, IList<ElementId>, PDFExportOptions): since Revit 2022.
        var options = new PDFExportOptions { Combine = run.Arguments.Combine, StopOnError = false };
        if (run.Arguments.Combine)
        {
            options.FileName = run.BaseName;
            run.Call.ReportProgress(0, 1);
            Require(run, run.Document.Export(run.Staging, run.Views.Select(v => v.Id).ToList(), options), "PDF");
            return;
        }

        ExportEach(run, (view, folder, _) => run.Document.Export(folder, new List<ElementId> { view.Id }, options));
    }

    private static void ExportSchedules(Run run)
    {
        // ViewScheduleExportOptions and ViewSchedule.Export(string, string, ViewScheduleExportOptions): since Revit 2013 (Title: 2014).
        var options = new ViewScheduleExportOptions
        {
            FieldDelimiter = run.Arguments.Tab ? "\t" : ",",
            ColumnHeaders = ExportColumnHeaders.OneRow,
            TextQualifier = ExportTextQualifier.DoubleQuote,
            HeadersFootersBlanks = false,
            Title = false,
        };
        for (int i = 0; i < run.Views.Count; i++)
        {
            run.Call.CancellationToken.ThrowIfCancellationRequested();
            run.Call.ReportProgress(i, run.Views.Count);
            var schedule = (ViewSchedule)run.Views[i];
            string file = run.DesiredNames[RevitElements.ToInt64(schedule.Id)] + run.Extension;
            try
            {
                schedule.Export(run.Staging, file, options);

                // Model text (a mark, a comment...) that starts with = + - or @ would run as a formula when the file is opened in a spreadsheet.
                ScheduleCsvFile.Guard(Path.Combine(run.Staging, file), run.Arguments.Tab ? '\t' : ',');
            }
            catch (Exception ex) when (IsRevitFailure(ex))
            {
                run.Problems.Add(new ExportProblem(RevitElements.ToInt64(schedule.Id), "Revit could not export this schedule."));
            }
        }

        run.Call.ReportProgress(run.Views.Count, run.Views.Count);
    }

    private static void ExportRooms(Run run)
    {
        Document document = run.Document;
        using var elementCollector3 = new FilteredElementCollector(document);
        var rooms = elementCollector3
            .OfCategory(BuiltInCategory.OST_Rooms)
            .WhereElementIsNotElementType()
            .OfType<Room>()
            .ToList();
        int unplaced = rooms.RemoveAll(r => r.Location is null);
        if (unplaced > 0)
        {
            run.Problems.Add(new ExportProblem(null, unplaced.ToString(CultureInfo.InvariantCulture) + " room(s) are not placed and were left out."));
        }

        if (rooms.Count == 0)
        {
            throw Invalid("There are no placed rooms to export.", "Create and place rooms first (create_room).");
        }

        var csv = new CsvWriter(run.Arguments.Tab ? '\t' : ',');
        csv.AddTextRow(["Number", "Name", "Level", "Area (m2)", "Volume (m3)", "Department"]);
        bool[] flags = [true, true, true, false, false, true];
        var rows = rooms
            .Select(r => (Room: r, Level: (document.GetElement(r.LevelId) as Level)?.Name ?? string.Empty))
            .OrderBy(t => t.Level, StringComparer.OrdinalIgnoreCase)
            .ThenBy(t => t.Room.Number, StringComparer.OrdinalIgnoreCase)
            .ToList();
        foreach ((Room room, string level) in rows)
        {
            run.Call.CancellationToken.ThrowIfCancellationRequested();

            // Room.Number, Room.Area, Room.Volume: old API, no <since> tag. Room.Name returns "name number": ROOM_NAME holds the name alone.
            csv.AddMixedRow(
                [
                    room.Number,
                    room.get_Parameter(BuiltInParameter.ROOM_NAME)?.AsString(),
                    level,
                    Number(UnitUtils.ConvertFromInternalUnits(room.Area, UnitTypeId.SquareMeters)),
                    Number(UnitUtils.ConvertFromInternalUnits(room.Volume, UnitTypeId.CubicMeters)),
                    room.get_Parameter(BuiltInParameter.ROOM_DEPARTMENT)?.AsString(),
                ],
                flags);
        }

        // UTF-8 with a byte order mark so that spreadsheets show accents correctly.
        File.WriteAllText(Path.Combine(run.Staging, run.BaseName + ".csv"), csv.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
    }

    private static string Number(double value) => Math.Round(value, 3).ToString("0.###", CultureInfo.InvariantCulture);

    /// <summary>
    /// Exports each view alone in its own sub-folder of the staging folder, then names the main file after the view
    /// (Revit's own naming of a prefix is not relied upon) and moves it to the staging root.
    /// </summary>
    private static void ExportEach(Run run, Func<View, string, string, bool> exportOne)
    {
        int total = run.Views.Count;
        for (int i = 0; i < total; i++)
        {
            run.Call.CancellationToken.ThrowIfCancellationRequested();
            run.Call.ReportProgress(i, total);
            View view = run.Views[i];
            long id = RevitElements.ToInt64(view.Id);
            string desired = run.DesiredNames[id];
            string folder = Path.Combine(run.Staging, "v" + i.ToString(CultureInfo.InvariantCulture));
            _ = Directory.CreateDirectory(folder);
            bool ok;
            try
            {
                ok = exportOne(view, folder, desired);
            }
            catch (Exception ex) when (IsRevitFailure(ex))
            {
                ok = false;
            }

            if (!ok)
            {
                run.Problems.Add(new ExportProblem(id, "Revit could not export this view."));
            }

            Flatten(run, folder, desired);
        }

        run.Call.ReportProgress(total, total);
    }

    private static void Flatten(Run run, string folder, string desired)
    {
        string[] files = Directory.EnumerateFiles(folder).ToArray();
        string[] extensions = run.Extension == ".jpg" ? [".jpg", ".jpeg"] : [run.Extension];
        string[] main = files.Where(f => extensions.Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase)).ToArray();
        foreach (string file in files)
        {
            // When there is exactly one file of the format, it takes the name we chose; extra files keep Revit's names.
            string name = main.Length == 1 && string.Equals(file, main[0], StringComparison.Ordinal)
                ? desired + Path.GetExtension(file)
                : Path.GetFileName(file);
            string destination = Path.Combine(run.Staging, name);
            int n = 2;
            while (File.Exists(destination))
            {
                destination = Path.Combine(run.Staging, Path.GetFileNameWithoutExtension(name) + " (" + n.ToString(CultureInfo.InvariantCulture) + ")" + Path.GetExtension(name));
                n++;
            }

            File.Move(file, destination);
        }
    }

    // ---- options -------------------------------------------------------------------------------------------------

    private static T CadOptions<T>(Run run, Func<Document, string, T?> predefined)
        where T : class, new()
    {
        if (run.Arguments.SetupName is not { } setup)
        {
            return new T();
        }

        // XExportOptions.GetPredefinedOptions(Document, string): since Revit 2012 (DWG), 2012 (DXF), 2013 (DGN).
        return predefined(run.Document, setup)
            ?? throw Invalid("This export setup does not exist in the document.", "Use a name from list_export_settings, or omit 'setupName'.");
    }

    private static bool ExportImage(Run run, View view, string folder, string name)
    {
        bool png = run.Arguments.ImageFormat == "png";
        ImageFileType type = png ? ImageFileType.PNG : ImageFileType.JPEGLossless;
        var options = new ImageExportOptions
        {
            ZoomType = ZoomFitType.FitToPage,
            FitDirection = FitDirectionType.Horizontal,
            PixelSize = 12 * run.Arguments.ImageDpi,
            ExportRange = ExportRange.SetOfViews,
            FilePath = Path.Combine(folder, name),
            HLRandWFViewsFileType = type,
            ShadowViewsFileType = type,
            ImageResolution = run.Arguments.ImageDpi switch
            {
                72 => ImageResolution.DPI_72,
                300 => ImageResolution.DPI_300,
                600 => ImageResolution.DPI_600,
                _ => ImageResolution.DPI_150,
            },
            ShouldCreateWebSite = false,
        };

        // ImageExportOptions.SetViewsAndSheets and Document.ExportImage: since Revit 2011.
        options.SetViewsAndSheets([view.Id]);
        run.Document.ExportImage(options);
        return true;
    }

    private static IFCExportOptions IfcOptions(Run run)
    {
        // IFCExportOptions.FileVersion and FilterViewId: since Revit 2011.
        var options = new IFCExportOptions { FileVersion = run.IfcVersion };
        if (run.Single is { } view)
        {
            options.FilterViewId = view.Id;
        }

        return options;
    }

    private static NavisworksExportOptions NwcOptions(Run run)
    {
        // NavisworksExportOptions.ExportScope and ViewId: since Revit 2014.
        var options = new NavisworksExportOptions
        {
            ExportScope = run.Single is null ? NavisworksExportScope.Model : NavisworksExportScope.View,
        };
        if (run.Single is { } view)
        {
            options.ViewId = view.Id;
        }

        return options;
    }

    private static ViewSet ToViewSet(IEnumerable<View> views)
    {
        var set = new ViewSet();
        foreach (View view in views)
        {
            _ = set.Insert(view);
        }

        return set;
    }

    // ---- helpers -------------------------------------------------------------------------------------------------

    private void InRolledBackTransaction(Run run, Action action)
    {
        run.Call.ReportProgress(0, 1);
        using (Services.Versions.BeginWriteScope(run.Call.Document.Id))
        using (var transaction = new Transaction(run.Document, "BIMproxy: export " + run.Arguments.Format))
        {
            if (transaction.Start() != TransactionStatus.Started)
            {
                throw new BimproxyException(ErrorCodes.RevitFailure, "Revit could not prepare the export.", "Check that the document is not read-only or being edited, then retry once.");
            }

            ViewCapturer.Quiet(transaction);
            try
            {
                action();
            }
            catch (Exception ex) when (IsRevitFailure(ex))
            {
                throw new BimproxyException(ErrorCodes.RevitFailure, "Revit refused the " + run.Arguments.Format + " export.", "Check the options and the model state, or export another format.", ex);
            }
            finally
            {
                // The export must leave nothing in the model.
                if (transaction.GetStatus() == TransactionStatus.Started)
                {
                    _ = transaction.RollBack();
                }
            }
        }
    }

    private static void Require(Run run, bool succeeded, string what)
    {
        if (!succeeded)
        {
            throw new BimproxyException(
                ErrorCodes.RevitFailure,
                "Revit reported that the " + what + " export failed.",
                "Check the model and the options (for gbXML: rooms with energy settings), or try another scope.");
        }

        run.Call.ReportProgress(1, 1);
    }

    /// <summary>Gets the names of the IFC versions of this Revit (the list grows with the Revit version; Enum.GetNames&lt;T&gt; does not exist on .NET Framework).</summary>
    /// <returns>The names.</returns>
    internal static string[] IfcVersionNames() =>
        typeof(IFCVersion).GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static).Select(f => f.Name).ToArray();

    private static bool IsRevitFailure(Exception ex) =>
        ex is Autodesk.Revit.Exceptions.ApplicationException or ArgumentException or InvalidOperationException or IOException;

    private static BimproxyException Invalid(string message, string hint) => new(ErrorCodes.InvalidArguments, message, hint);

    /// <summary>State of one export call.</summary>
    private sealed class Run
    {
        public Run(ToolCall<ExportRequest> call, Document document, ValidatedExport arguments, string baseName, List<ExportProblem> problems)
        {
            Call = call;
            Document = document;
            Arguments = arguments;
            BaseName = baseName;
            Problems = problems;
        }

        public ToolCall<ExportRequest> Call { get; }

        public Document Document { get; }

        public ValidatedExport Arguments { get; }

        public string BaseName { get; }

        public List<ExportProblem> Problems { get; }

        public string Staging { get; set; } = string.Empty;

        public List<View> Views { get; set; } = [];

        public string Extension { get; set; } = string.Empty;

        public Dictionary<long, string> DesiredNames { get; } = [];

        public View? Single { get; set; }

        public IFCVersion IfcVersion { get; set; }

        public List<BuiltInCategory> DataCategories { get; set; } = [];
    }
}
