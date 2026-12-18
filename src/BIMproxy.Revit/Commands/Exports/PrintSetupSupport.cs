// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Printing;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Tools.Views;
using BIMproxy.Core.Content;
using BIMproxy.Core.Errors;

namespace BIMproxy.Revit.Commands.Exports;

/// <summary>Reads the print setup of a document and the printers of the machine. Main thread only.</summary>
internal static class PrintSetupSupport
{
    /// <summary>Reads the current print setup of a document.</summary>
    public static PrintSettingsInfo Read(Document document, ModelTextFactory text)
    {
        try
        {
            PrintManager manager = document.PrintManager;
            IPrintSetting setting = manager.PrintSetup.CurrentPrintSetting;
            PrintParameters p = setting.PrintParameters;
            bool zoom = p.ZoomType == ZoomType.Zoom;
            bool inSession = setting is InSessionPrintSetting;
            return new PrintSettingsInfo(
                inSession,
                !inSession && setting is Element element ? text.Create(element.Name, DataClass.Technical) : null,
                document.GetPrintSettingIds().Count,
                manager.PrintRange.ToString(),
                p.PaperSize is { } paper ? text.Create(paper.Name, DataClass.Technical) : null,
                p.PageOrientation.ToString(),
                p.ZoomType.ToString(),
                zoom ? p.Zoom : null,
                p.PaperPlacement.ToString(),
                p.MarginType.ToString(),
                p.ColorDepth.ToString(),
                p.RasterQuality.ToString(),
                p.HiddenLineViews.ToString(),
                p.HideCropBoundaries,
                p.HideScopeBoxes,
                p.HideReforWorkPlanes,
                p.HideUnreferencedViewTags,
                p.ViewLinksinBlue);
        }
        catch (Autodesk.Revit.Exceptions.ApplicationException ex)
        {
            throw new BimproxyException(
                ErrorCodes.RevitFailure,
                "Revit cannot read the print setup of this document (no printer, or a document without print settings).",
                "Read the view settings instead, or check the print setup in Revit.",
                ex);
        }
    }

    /// <summary>Gets the names of the printers installed on the machine, as Revit and Windows know them.</summary>
    public static List<string> InstalledPrinters()
    {
        try
        {
            using var server = new LocalPrintServer();
            EnumeratedPrintQueueTypes[] kinds = [EnumeratedPrintQueueTypes.Local, EnumeratedPrintQueueTypes.Connections];
            return [.. server.GetPrintQueues(kinds).Select(q => q.FullName).OrderBy(n => n, StringComparer.OrdinalIgnoreCase)];
        }
        // The print system throws its own exception types, which differ between .NET Framework and .NET.
        catch (Exception ex) when (ex.GetType().Namespace == "System.Printing")
        {
            throw new BimproxyException(
                ErrorCodes.RevitFailure,
                "Windows cannot list the printers (is the Print Spooler service running?).",
                "Ask the user to check the printers in Windows.",
                ex);
        }
    }

    /// <summary>Gets the saved print settings of a document.</summary>
    public static List<PrintSetting> SavedSettings(Document document) =>
        [.. document.GetPrintSettingIds().Select(id => document.GetElement(id)).OfType<PrintSetting>().OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase)];

    /// <summary>Finds a saved print setting by name, ignoring case.</summary>
    public static PrintSetting? FindSetting(Document document, string name) =>
        SavedSettings(document).FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>Gets the paper sizes of the printer Revit has now.</summary>
    public static List<PaperSize> PaperSizes(PrintManager manager) =>
        [.. manager.PaperSizes.Cast<PaperSize>().OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)];

    /// <summary>
    /// Runs <paramref name="body"/> with <paramref name="printer"/> selected in Revit, then puts the previous printer back
    /// (the printer is a global setting of the user's Revit).
    /// </summary>
    public static T WithPrinter<T>(PrintManager manager, string? printer, Func<T> body)
    {
        string previous = manager.PrinterName;
        bool switched = !string.IsNullOrEmpty(printer) && !string.Equals(printer, previous, StringComparison.OrdinalIgnoreCase);
        if (switched)
        {
            manager.SelectNewPrintDriver(printer!);
        }

        try
        {
            return body();
        }
        finally
        {
            if (switched)
            {
                manager.SelectNewPrintDriver(previous);
            }
        }
    }
}
