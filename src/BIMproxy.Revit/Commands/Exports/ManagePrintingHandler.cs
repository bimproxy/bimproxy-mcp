// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Serialization.Metadata;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Exports;
using BIMproxy.Contracts.Tools.Views;
using BIMproxy.Core.Content;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Privacy;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Core.Writes;
using BIMproxy.Revit.Commands.Views;
using BIMproxy.Revit.Tools;
using ModelText = BIMproxy.Contracts.Model.ModelText;

namespace BIMproxy.Revit.Commands.Exports;

/// <summary>Handler for <c>manage_printing</c> (toolset export, Write): print settings and printing.</summary>
public sealed class ManagePrintingHandler : RevitWriteHandler<ManagePrintingRequest, ManagePrintingResult>
{
    private const int MaxSettingNameLength = 100;

    private readonly ModelTextFactory _text;

    /// <summary>Initializes a new instance.</summary>
    public ManagePrintingHandler(ToolHandlerServices services, ModelTextFactory text)
        : base(services)
    {
        _text = text ?? throw new ArgumentNullException(nameof(text));
    }

    /// <inheritdoc />
    public override ToolDescriptor Descriptor => ManagePrintingTool.Descriptor;

    /// <inheritdoc />
    protected override JsonTypeInfo<ManagePrintingRequest> RequestTypeInfo => ContractsJsonContext.Default.ManagePrintingRequest;

    /// <inheritdoc />
    protected override JsonTypeInfo<ToolResponse<WriteResult<ManagePrintingResult>>> ResponseTypeInfo =>
        ContractsJsonContext.Default.ToolResponseWriteResultManagePrintingResult;

    /// <inheritdoc />
    protected override bool UsesTransactionGroup(WriteContext<ManagePrintingRequest> context) =>
        context.Request.Operation is PrintOperations.SaveSetting or PrintOperations.DeleteSetting;

    /// <inheritdoc />
    protected override UndoAvailability BuildUndoHook(WriteContext<ManagePrintingRequest> context, WriteChangeSnapshot changes)
    {
        if (context.IsDryRun)
        {
            return UndoAvailability.Unavailable(UndoUnavailableReasons.DryRun);
        }

        return context.Request.Operation switch
        {
            PrintOperations.SaveSetting when changes.Created.Count > 0 => base.BuildUndoHook(context, changes),
            PrintOperations.Print => UndoAvailability.Unavailable("a print job cannot be taken back: cancel it in the print queue of the printer"),
            PrintOperations.SaveSetting or PrintOperations.DeleteSetting => UndoAvailability.Unavailable(UndoUnavailableReasons.NotYetSupported),
            _ => UndoAvailability.Unavailable(UndoUnavailableReasons.NoChanges),
        };
    }

    /// <inheritdoc />
    protected override WritePlan Plan(WriteContext<ManagePrintingRequest> context)
    {
        Prepared prepared = Prepare(context.Document.Document, context.Request);
        return prepared.Operation switch
        {
            PrintOperations.SaveSetting when prepared.Existing is null => new WritePlan(1, 0, 0, DeletedElementKinds.None, "Create a print setting."),
            PrintOperations.SaveSetting => new WritePlan(0, 1, 0, DeletedElementKinds.None, "Update a print setting (cannot be undone).", AlwaysConfirm: true),
            PrintOperations.DeleteSetting => new WritePlan(0, 0, 1, DeletedElementKinds.None, "Delete a print setting (cannot be undone).", AlwaysConfirm: true),
            PrintOperations.Print => new WritePlan(
                0,
                0,
                0,
                DeletedElementKinds.None,
                "Print " + prepared.Views.Count.ToString(CultureInfo.InvariantCulture) + " view(s), " + prepared.Copies.ToString(CultureInfo.InvariantCulture) + " copy(ies), to the chosen printer.",
                AlwaysConfirm: true),
            _ => new WritePlan(0, 0, 0, DeletedElementKinds.None, "List the printers and print settings."),
        };
    }

    /// <inheritdoc />
    protected override ManagePrintingResult Apply(WriteContext<ManagePrintingRequest> context)
    {
        Document document = context.Document.Document;
        Prepared prepared = Prepare(document, context.Request);
        try
        {
            return prepared.Operation switch
            {
                PrintOperations.SaveSetting => SaveSetting(context, document, prepared),
                PrintOperations.DeleteSetting => DeleteSetting(context, document, prepared),
                PrintOperations.Print => Print(context, document, prepared),
                _ => List(document),
            };
        }
        catch (Autodesk.Revit.Exceptions.InvalidOperationException ex)
        {
            throw new BimproxyException(
                ErrorCodes.RevitFailure,
                "Revit refused the print operation: " + RevitMessage.Of(ex),
                "Check the printer and the print setup in Revit, then ask the user.",
                ex);
        }
    }

    private static bool SameName(string a, string b) => string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);

    private ManagePrintingResult List(Document document)
    {
        PrintManager manager = document.PrintManager;
        List<ModelText> printers = [.. PrintSetupSupport.InstalledPrinters().Select(p => _text.Create(p, DataClass.FilePath, Aliases.File))];
        List<ModelText> sizes = [];
        string current = string.Empty;
        try
        {
            current = manager.PrinterName;
            sizes = [.. PrintSetupSupport.PaperSizes(manager).Select(p => _text.Create(p.Name, DataClass.Technical))];
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException)
        {
            // No printer is selected in Revit: the paper sizes are empty.
        }

        List<ModelText> settings = [.. PrintSetupSupport.SavedSettings(document).Select(s => _text.Create(s.Name, DataClass.Technical))];
        return new ManagePrintingResult(
            PrintOperations.List,
            printers,
            string.IsNullOrEmpty(current) ? null : _text.Create(current, DataClass.FilePath, Aliases.File),
            sizes,
            settings,
            null,
            false,
            0,
            0);
    }

    private ManagePrintingResult SaveSetting(WriteContext<ManagePrintingRequest> context, Document document, Prepared prepared)
    {
        ManagePrintingRequest request = context.Request;
        PrintManager manager = document.PrintManager;
        bool created = prepared.Existing is null;
        PrintSettingsInfo? info = null;
        PrintSetting? saved = prepared.Existing;
        _ = PrintSetupSupport.WithPrinter(manager, prepared.Printer, () =>
        {
            PaperSize? paper = FindPaper(manager, request.PaperSize);
            if (context.IsDryRun)
            {
                return 0;
            }

            context.Transaction("BIMproxy: " + (created ? "create" : "update") + " print setting", () =>
            {
                PrintSetup setup = manager.PrintSetup;
                IPrintSetting previous = setup.CurrentPrintSetting;
                try
                {
                    setup.CurrentPrintSetting = created ? (IPrintSetting)setup.InSession : prepared.Existing!;
                    SetParameters(setup.CurrentPrintSetting.PrintParameters, request, paper);
                    if (created)
                    {
                        if (!setup.SaveAs(prepared.Name))
                        {
                            throw new BimproxyException(ErrorCodes.RevitFailure, "Revit could not save the print setting.", "Check the print setup in Revit and retry.");
                        }
                    }
                    else
                    {
                        try
                        {
                            _ = setup.Save();
                        }
                        catch (Autodesk.Revit.Exceptions.InvalidOperationException)
                        {
                            context.Warn("setting_unchanged", "The print setting already had these values: nothing was saved.");
                        }
                    }

                    info = PrintSetupSupport.Read(document, _text);
                }
                finally
                {
                    setup.CurrentPrintSetting = previous;
                }
            });
            return 0;
        });

        if (!context.IsDryRun)
        {
            saved = PrintSetupSupport.FindSetting(document, prepared.Name);
            if (saved is not null)
            {
                if (created)
                {
                    context.RecordCreated(saved);
                }
                else
                {
                    context.RecordModified(saved);
                }
            }
        }

        return new ManagePrintingResult(PrintOperations.SaveSetting, [], null, [], [], info, created, 0, 0);
    }

    private static ManagePrintingResult DeleteSetting(WriteContext<ManagePrintingRequest> context, Document document, Prepared prepared)
    {
        PrintManager manager = document.PrintManager;
        if (!context.IsDryRun)
        {
            context.Transaction("BIMproxy: delete print setting", () =>
            {
                PrintSetup setup = manager.PrintSetup;
                IPrintSetting previous = setup.CurrentPrintSetting;
                setup.CurrentPrintSetting = prepared.Existing!;
                if (!setup.Delete())
                {
                    throw new BimproxyException(ErrorCodes.RevitFailure, "Revit could not delete the print setting.", "Delete it in the print dialog of Revit.");
                }

                // Delete makes the in-session setting current: the user's own choice comes back unless it was the deleted one.
                if (previous is PrintSetting kept && kept.Id != prepared.Existing!.Id && document.GetElement(kept.Id) is not null)
                {
                    setup.CurrentPrintSetting = previous;
                }
            });
        }

        return new ManagePrintingResult(PrintOperations.DeleteSetting, [], null, [], [], null, false, 0, 0);
    }

    private static ManagePrintingResult Print(WriteContext<ManagePrintingRequest> context, Document document, Prepared prepared)
    {
        ManagePrintingRequest request = context.Request;
        if (context.IsDryRun)
        {
            return new ManagePrintingResult(PrintOperations.Print, [], null, [], [], null, false, 0, prepared.Copies);
        }

        PrintManager manager = document.PrintManager;
        PrintSetup setup = manager.PrintSetup;
        ViewSheetSetting sheetSetting = manager.ViewSheetSetting;
        string previousPrinter = manager.PrinterName;
        PrintRange previousRange = manager.PrintRange;
        bool previousToFile = manager.PrintToFile;
        int previousCopies = manager.CopyNumber;
        IPrintSetting previousSetting = setup.CurrentPrintSetting;
        IViewSheetSet previousSet = sheetSetting.CurrentViewSheetSet;
        bool switched = !string.Equals(prepared.Printer, previousPrinter, StringComparison.OrdinalIgnoreCase);
        try
        {
            if (switched)
            {
                manager.SelectNewPrintDriver(prepared.Printer!);
            }

            manager.PrintToFile = false;
            if (prepared.Setting is not null)
            {
                setup.CurrentPrintSetting = prepared.Setting;
            }

            manager.PrintRange = PrintRange.Select;
            sheetSetting.CurrentViewSheetSet = sheetSetting.InSession;
            var viewSet = new ViewSet();
            foreach (View view in prepared.Views)
            {
                _ = viewSet.Insert(view);
            }

            sheetSetting.InSession.Views = viewSet;
            manager.CopyNumber = prepared.Copies;
            if (request.Collate is { } collate && prepared.Copies > 1 && prepared.Views.Count > 1)
            {
                manager.Collate = collate;
            }

            if (!manager.SubmitPrint())
            {
                throw new BimproxyException(
                    ErrorCodes.RevitFailure,
                    "Revit did not send the views to the printer.",
                    "Check the printer in Windows and the print setup in Revit, then ask the user.");
            }
        }
        finally
        {
            Restore(context, manager, setup, sheetSetting, previousPrinter, switched, previousRange, previousToFile, previousCopies, previousSetting, previousSet);
        }

        return new ManagePrintingResult(PrintOperations.Print, [], null, [], [], null, false, prepared.Views.Count, prepared.Copies);
    }

    private static void Restore(
        WriteContext<ManagePrintingRequest> context,
        PrintManager manager,
        PrintSetup setup,
        ViewSheetSetting sheetSetting,
        string printer,
        bool switched,
        PrintRange range,
        bool toFile,
        int copies,
        IPrintSetting setting,
        IViewSheetSet set)
    {
        try
        {
            if (switched)
            {
                manager.SelectNewPrintDriver(printer);
            }

            manager.PrintRange = range;
            manager.PrintToFile = toFile;
            if (copies > 0)
            {
                manager.CopyNumber = copies;
            }

            setup.CurrentPrintSetting = setting;
            sheetSetting.CurrentViewSheetSet = set;
            manager.Apply();
        }
        catch (Exception ex) when (RevitRefusal.Is(ex))
        {
            context.Warn("print_setup_not_restored", "Revit's own printer and print range could not be put back: check them in the print dialog.");
        }
    }

    private static PaperSize? FindPaper(PrintManager manager, string? name)
    {
        if (name is null)
        {
            return null;
        }

        List<PaperSize> sizes = PrintSetupSupport.PaperSizes(manager);
        return sizes.FirstOrDefault(p => SameName(p.Name, name))
            ?? throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "This printer has no paper size with that name.",
                "Use a name from 'paperSizes' (list), for the printer you chose.");
    }

    private static void SetParameters(PrintParameters parameters, ManagePrintingRequest request, PaperSize? paper)
    {
        if (paper is not null)
        {
            parameters.PaperSize = paper;
        }

        if (request.Orientation is { } orientation)
        {
            parameters.PageOrientation = orientation switch
            {
                "portrait" => PageOrientationType.Portrait,
                "landscape" => PageOrientationType.Landscape,
                _ => PageOrientationType.Auto,
            };
        }

        if (request.Zoom is { } zoom)
        {
            parameters.ZoomType = ZoomType.Zoom;
            parameters.Zoom = zoom;
        }
        else if (request.ZoomType == "fitToPage")
        {
            parameters.ZoomType = ZoomType.FitToPage;
        }

        if (request.PaperPlacement is { } placement)
        {
            parameters.PaperPlacement = placement switch
            {
                "lowerLeft" => PaperPlacementType.LowerLeft,
                "margins" => PaperPlacementType.Margins,
                _ => PaperPlacementType.Center,
            };
        }

        if (request.MarginType is { } margin)
        {
            parameters.MarginType = margin switch
            {
                "noMargin" => MarginType.NoMargin,
                "userDefined" => MarginType.UserDefined,
                _ => MarginType.PrinterLimit,
            };
        }

        if (request.ColorDepth is { } color)
        {
            parameters.ColorDepth = color switch
            {
                "blackLine" => ColorDepthType.BlackLine,
                "grayScale" => ColorDepthType.GrayScale,
                _ => ColorDepthType.Color,
            };
        }

        if (request.RasterQuality is { } quality)
        {
            parameters.RasterQuality = quality switch
            {
                "low" => RasterQualityType.Low,
                "medium" => RasterQualityType.Medium,
                "high" => RasterQualityType.High,
                _ => RasterQualityType.Presentation,
            };
        }

        if (request.HiddenLineViews is { } hidden)
        {
            parameters.HiddenLineViews = hidden == "raster" ? HiddenLineViewsType.RasterProcessing : HiddenLineViewsType.VectorProcessing;
        }

        parameters.HideCropBoundaries = request.HideCropBoundaries ?? parameters.HideCropBoundaries;
        parameters.HideScopeBoxes = request.HideScopeBoxes ?? parameters.HideScopeBoxes;
        parameters.HideReforWorkPlanes = request.HideReferenceWorkPlanes ?? parameters.HideReforWorkPlanes;
        parameters.HideUnreferencedViewTags = request.HideUnreferencedViewTags ?? parameters.HideUnreferencedViewTags;
    }

    private static Prepared Prepare(Document document, ManagePrintingRequest request)
    {
        string operation = request.Operation ?? PrintOperations.List;
        switch (operation)
        {
            case PrintOperations.List:
                return new Prepared(operation, string.Empty, null, null, null, [], 0);

            case PrintOperations.SaveSetting:
            case PrintOperations.DeleteSetting:
                {
                    string name = ValidateName(request.Name);
                    PrintSetting? existing = PrintSetupSupport.FindSetting(document, name);
                    if (operation == PrintOperations.DeleteSetting && existing is null)
                    {
                        throw new BimproxyException(ErrorCodes.InvalidArguments, "No print setting has this name.", "Use a name from 'settings' (list).");
                    }

                    if (operation == PrintOperations.SaveSetting)
                    {
                        if (request.ZoomType == "fitToPage" && request.Zoom is not null)
                        {
                            throw new BimproxyException(ErrorCodes.InvalidArguments, "'zoom' needs zoomType 'zoom'.", "Leave 'zoomType' out, or drop 'zoom'.");
                        }

                        if (request.Printer is not null)
                        {
                            RequireInstalled(request.Printer);
                        }
                    }

                    string? printer = request.Printer is null ? null : MatchPrinter(request.Printer);
                    if (operation == PrintOperations.SaveSetting && request.PaperSize is not null)
                    {
                        // A wrong paper size is refused before the confirmation that saving over a setting asks for.
                        PrintManager manager = document.PrintManager;
                        _ = PrintSetupSupport.WithPrinter(manager, printer, () =>
                        {
                            _ = FindPaper(manager, request.PaperSize);
                            return 0;
                        });
                    }

                    return new Prepared(operation, name, existing, printer, null, [], 0);
                }

            case PrintOperations.Print:
                {
                    if (string.IsNullOrWhiteSpace(request.Printer))
                    {
                        throw new BimproxyException(ErrorCodes.InvalidArguments, "'printer' is required to print.", "Pass an installed printer from the list.");
                    }

                    string printer = RequireInstalled(request.Printer!);
                    PrintSetting? setting = null;
                    if (!string.IsNullOrWhiteSpace(request.SettingName))
                    {
                        setting = PrintSetupSupport.FindSetting(document, request.SettingName!)
                            ?? throw new BimproxyException(ErrorCodes.InvalidArguments, "No print setting has this name.", "Use a name from 'settings' (list), or omit 'settingName'.");
                    }

                    List<View> views = ResolveViews(document, request);
                    return new Prepared(operation, string.Empty, null, printer, setting, views, request.Copies ?? 1);
                }

            default:
                throw new BimproxyException(ErrorCodes.InvalidArguments, "Unknown operation.", "Use 'list', 'save_setting', 'delete_setting' or 'print'.");
        }
    }

    private static string ValidateName(string? name)
    {
        string trimmed = (name ?? string.Empty).Trim();
        if (trimmed.Length == 0 || trimmed.Length > MaxSettingNameLength)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'name' must have 1 to " + MaxSettingNameLength.ToString(CultureInfo.InvariantCulture) + " characters.", "Pass the name of the print setting.");
        }

        _ = ViewWriteHelpers.ValidateViewName(trimmed);
        return trimmed;
    }

    private static string RequireInstalled(string printer) =>
        PrintSetupSupport.InstalledPrinters().FirstOrDefault(p => SameName(p, printer))
        ?? throw new BimproxyException(
            ErrorCodes.InvalidArguments,
            "This printer is not installed on the machine.",
            "Use a printer from 'printers' (list).");

    private static string? MatchPrinter(string printer) => PrintSetupSupport.InstalledPrinters().FirstOrDefault(p => SameName(p, printer));

    private static List<View> ResolveViews(Document document, ManagePrintingRequest request)
    {
        var views = new List<View>();
        var seen = new HashSet<long>();

        void Add(View view)
        {
            if (view.IsTemplate || view is ViewSheet { IsPlaceholder: true } || !view.CanBePrinted)
            {
                throw new BimproxyException(
                    ErrorCodes.InvalidArguments,
                    "A view cannot be printed (template, placeholder sheet or a view Revit cannot print).",
                    "Pass printable views and sheets from list_views and list_sheets.",
                    ErrorDetails.Technical(("id", RevitElements.ToInt64(view.Id).ToString(CultureInfo.InvariantCulture))));
            }

            if (seen.Add(RevitElements.ToInt64(view.Id)))
            {
                views.Add(view);
            }
        }

        foreach (long id in request.ViewIds ?? [])
        {
            Add(document.GetElement(new ElementId(id)) as View
                ?? throw new BimproxyException(ErrorCodes.InvalidArguments, "'viewIds' holds an id that is not a view of this document.", "Use ids returned by list_views or list_sheets."));
        }

        if (!string.IsNullOrWhiteSpace(request.SheetSetName))
        {
            using var collector = new FilteredElementCollector(document);
            ViewSheetSet set = collector
                .OfClass(typeof(ViewSheetSet))
                .Cast<ViewSheetSet>()
                .FirstOrDefault(s => SameName(s.Name, request.SheetSetName!))
                ?? throw new BimproxyException(ErrorCodes.InvalidArguments, "No view/sheet set has this name.", "Use a name from list_export_settings ('sheetSets').");
            foreach (View view in set.Views)
            {
                Add(view);
            }
        }

        if (views.Count == 0)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "Nothing to print.", "Pass 'viewIds' and/or 'sheetSetName'.");
        }

        if (views.Count > ManagePrintingTool.MaxViews)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "At most " + ManagePrintingTool.MaxViews.ToString(CultureInfo.InvariantCulture) + " views per call.", "Print in several calls.");
        }

        return views;
    }

    private sealed record Prepared(string Operation, string Name, PrintSetting? Existing, string? Printer, PrintSetting? Setting, List<View> Views, int Copies);
}
