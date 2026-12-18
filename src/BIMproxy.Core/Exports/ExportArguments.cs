// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Tools.Exports;
using BIMproxy.Core.Errors;

namespace BIMproxy.Core.Exports;

/// <summary>The arguments of an export, checked and normalized.</summary>
public sealed record ValidatedExport(
    string Format,
    string? FileName,
    IReadOnlyList<long> ViewIds,
    IReadOnlyList<long> SheetIds,
    string? SheetSetName,
    bool Combine,
    string? SetupName,
    string? IfcVersion,
    int ImageDpi,
    string ImageFormat,
    bool ViewScope,
    bool Tab,
    bool Overwrite,
    IReadOnlyList<string> Categories,
    IReadOnlyList<long> ElementIds,
    IReadOnlyList<string> Parameters,
    bool Json,
    IfcExportChoices? Ifc = null);

/// <summary>Checks the arguments of <c>export</c> without Revit: combinations, limits, names.</summary>
public static class ExportArguments
{
    private static readonly int[] Resolutions = [72, 150, 300, 600];

    /// <summary>Checks and normalizes a request.</summary>
    public static ValidatedExport Validate(ExportRequest request)
    {
        if (request is null)
        {
            throw new ArgumentNullException(nameof(request));
        }

        string format = (request.Format ?? string.Empty).Trim().ToLowerInvariant();
        if (!ExportFormats.All.Contains(format))
        {
            throw Invalid("Unknown export format.", "Use one of: " + string.Join(", ", ExportFormats.All) + ".");
        }

        List<long> viewIds = Distinct(request.ViewIds, "viewIds");
        List<long> sheetIds = Distinct(request.SheetIds, "sheetIds");
        string? sheetSet = Trimmed(request.SheetSetName);
        if (viewIds.Count + sheetIds.Count > ExportTools.MaxViews)
        {
            throw new BimproxyException(
                ErrorCodes.LimitExceeded,
                "Too many views and sheets in one export (maximum " + ExportTools.MaxViews + ").",
                "Split the export into several calls, or use a smaller sheet set.");
        }

        string? scope = Trimmed(request.Scope)?.ToLowerInvariant();
        if (scope is not null && scope != "model" && scope != "view")
        {
            throw Invalid("'scope' must be 'model' or 'view'.", "Use 'model' for the whole model or 'view' with one view in 'viewIds'.");
        }

        bool viewScope = scope == "view";

        bool needsViews = format is ExportFormats.Pdf or ExportFormats.Dwg or ExportFormats.Dxf or ExportFormats.Dgn
            or ExportFormats.Dwf or ExportFormats.Sat or ExportFormats.Fbx or ExportFormats.Image or ExportFormats.ScheduleCsv;
        bool hasViews = viewIds.Count > 0 || sheetIds.Count > 0 || sheetSet is not null;
        if (needsViews && !hasViews)
        {
            throw Invalid(
                "'" + format + "' needs views: pass 'viewIds', 'sheetIds' or 'sheetSetName'.",
                format == ExportFormats.ScheduleCsv ? "Use ids returned by list_schedules." : "Use ids returned by list_views or list_sheets, or a set from list_export_settings.");
        }

        if (!needsViews && (sheetIds.Count > 0 || sheetSet is not null))
        {
            throw Invalid("'" + format + "' does not take sheets or sheet sets.", "Remove 'sheetIds' and 'sheetSetName'.");
        }

        if (format is ExportFormats.Ifc or ExportFormats.Nwc)
        {
            if (viewScope && viewIds.Count != 1)
            {
                throw Invalid("Scope 'view' needs exactly one id in 'viewIds'.", "Pass the view to export in 'viewIds', or use scope 'model'.");
            }

            if (!viewScope && viewIds.Count > 0)
            {
                throw Invalid("'viewIds' is only used with scope 'view' for this format.", "Remove 'viewIds', or set 'scope' to 'view'.");
            }
        }
        else if (format == ExportFormats.RoomDataCsv && viewIds.Count > 0)
        {
            throw Invalid("room_data_csv exports all rooms and takes no views.", "Remove 'viewIds'.");
        }
        else if (format == ExportFormats.Gbxml && viewIds.Count > 0)
        {
            throw Invalid("gbxml exports the whole model and takes no views.", "Remove 'viewIds'.");
        }
        else if (format == ExportFormats.SharedParameters && viewIds.Count > 0)
        {
            throw Invalid("shared-parameters exports the parameters of the model and takes no views.", "Remove 'viewIds'.");
        }
        else if (format == ExportFormats.ElementsData && viewIds.Count > 0)
        {
            throw Invalid("elements-data exports elements and takes no views.", "Remove 'viewIds' and use 'categories' or 'elementIds'.");
        }

        Require(request.Combine is not null, format == ExportFormats.Pdf, "combine", "pdf");
        Require(Trimmed(request.SetupName) is not null, format is ExportFormats.Dwg or ExportFormats.Dxf or ExportFormats.Dgn, "setupName", "dwg, dxf and dgn");
        Require(Trimmed(request.IfcVersion) is not null, format == ExportFormats.Ifc, "ifcVersion", "ifc");
        IfcExportChoices ifc = IfcExportChoices.Check(
            request.IfcBaseQuantities,
            request.IfcSpaceBoundaries,
            request.IfcSplitWallsAndColumns,
            request.IfcPropertySets,
            request.IfcExtras,
            request.IfcMappingFile,
            request.IfcUserPsetsFile);
        Require(!ifc.IsEmpty, format == ExportFormats.Ifc, "the ifc* options", "ifc");
        Require(request.ImageResolutionDpi is not null || request.ImageFormat is not null, format == ExportFormats.Image, "imageResolutionDpi and imageFormat", "image");
        Require(scope is not null, format is ExportFormats.Ifc or ExportFormats.Nwc, "scope", "ifc and nwc");
        Require(request.Delimiter is not null, format is ExportFormats.ScheduleCsv or ExportFormats.RoomDataCsv or ExportFormats.ElementsData, "delimiter", "schedule_csv, room_data_csv and elements-data");
        bool isData = format == ExportFormats.ElementsData;
        Require(request.Categories is not null || request.ElementIds is not null || request.Parameters is not null || request.DataFormat is not null, isData, "categories, elementIds, parameters and dataFormat", "elements-data");

        int dpi = request.ImageResolutionDpi ?? 150;
        if (!Resolutions.Contains(dpi))
        {
            throw Invalid("'imageResolutionDpi' must be 72, 150, 300 or 600.", "Use 150 for screens and 300 for print.");
        }

        string imageFormat = (Trimmed(request.ImageFormat) ?? "png").ToLowerInvariant();
        if (imageFormat != "png" && imageFormat != "jpg")
        {
            throw Invalid("'imageFormat' must be 'png' or 'jpg'.", "Use 'png' for drawings.");
        }

        string delimiter = (Trimmed(request.Delimiter) ?? "comma").ToLowerInvariant();
        if (delimiter != "comma" && delimiter != "tab")
        {
            throw Invalid("'delimiter' must be 'comma' or 'tab'.", "Use 'comma' for most spreadsheets.");
        }

        string dataFormat = (Trimmed(request.DataFormat) ?? "csv").ToLowerInvariant();
        if (dataFormat != "csv" && dataFormat != "json")
        {
            throw Invalid("'dataFormat' must be 'csv' or 'json'.", "Use 'csv' for spreadsheets and 'json' for programs.");
        }

        bool json = isData && dataFormat == "json";
        if (json && request.Delimiter is not null)
        {
            throw Invalid("'delimiter' only applies to the csv data format.", "Remove 'delimiter' or set 'dataFormat' to 'csv'.");
        }

        List<string> categories = [];
        List<long> elementIds = [];
        List<string> parameters = [];
        if (isData)
        {
            categories = DistinctNames(request.Categories, "categories");
            elementIds = Distinct(request.ElementIds, "elementIds");
            parameters = DistinctNames(request.Parameters, "parameters");
            if (categories.Count == 0 && elementIds.Count == 0)
            {
                throw Invalid("elements-data needs 'categories' and/or 'elementIds'.", "Pass category names such as 'OST_Walls' (see list_categories) or element ids from query_elements.");
            }

            if (elementIds.Count > ExportTools.MaxElements)
            {
                throw new BimproxyException(
                    ErrorCodes.LimitExceeded,
                    "Too many elements in one export (maximum " + ExportTools.MaxElements + ").",
                    "Split the export by category, level or element ids.");
            }

            if (parameters.Count == 0 || parameters.Count > ExportTools.MaxParameters)
            {
                throw Invalid("'parameters' needs 1 to " + ExportTools.MaxParameters + " parameters.", "Pass the parameter names or ids to export, as for get_parameters.");
            }
        }

        string? fileName = Trimmed(request.FileName);
        if (fileName is not null)
        {
            fileName = ExportNaming.Sanitize(ExportNaming.StripExtension(fileName, json ? ".json" : "." + Extension(format)), "export");
        }

        return new ValidatedExport(
            format,
            fileName,
            viewIds,
            sheetIds,
            sheetSet,
            request.Combine == true,
            Trimmed(request.SetupName),
            Trimmed(request.IfcVersion),
            dpi,
            imageFormat,
            viewScope,
            delimiter == "tab",
            request.Confirm == true,
            categories,
            elementIds,
            parameters,
            json,
            ifc);
    }

    /// <summary>Gets the usual extension of a format, without the dot.</summary>
    public static string Extension(string format) => format switch
    {
        ExportFormats.Gbxml => "xml",
        ExportFormats.Image => "png",
        ExportFormats.SharedParameters => "txt",
        ExportFormats.ScheduleCsv or ExportFormats.RoomDataCsv or ExportFormats.ElementsData => "csv",
        _ => format,
    };

    private static void Require(bool given, bool applies, string argument, string formats)
    {
        if (given && !applies)
        {
            throw Invalid("'" + argument + "' does not apply to this format.", "'" + argument + "' is only for " + formats + ": remove it.");
        }
    }

    private static string? Trimmed(string? value) => string.IsNullOrWhiteSpace(value) ? null : value!.Trim();

    private static List<long> Distinct(IReadOnlyList<long>? ids, string name)
    {
        if (ids is null)
        {
            return new List<long>();
        }

        if (ids.Any(id => id <= 0))
        {
            throw Invalid("'" + name + "' holds an invalid id.", "Use 64-bit ElementIds returned by the list tools.");
        }

        return ids.Distinct().ToList();
    }

    private static List<string> DistinctNames(IReadOnlyList<string>? names, string name)
    {
        var result = new List<string>();
        if (names is null)
        {
            return result;
        }

        foreach (string? entry in names)
        {
            if (string.IsNullOrWhiteSpace(entry))
            {
                throw Invalid("'" + name + "' holds an empty entry.", "Remove empty entries.");
            }

            string trimmed = entry!.Trim();
            if (!result.Contains(trimmed, StringComparer.OrdinalIgnoreCase))
            {
                result.Add(trimmed);
            }
        }

        return result;
    }

    private static BimproxyException Invalid(string message, string hint) => new(ErrorCodes.InvalidArguments, message, hint);
}
