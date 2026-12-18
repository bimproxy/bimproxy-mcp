// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Tools.Coordination;
using BIMproxy.Core.Errors;

namespace BIMproxy.Core.Coordination;

/// <summary>The checked arguments of one <c>manage_links</c> call.</summary>
public sealed record ManageLinksPlan(
    string Operation,
    string? Folder,
    string? Path,
    string? FileExtension,
    long? LinkTypeId,
    long? InstanceId,
    string Placement,
    long? ViewId,
    string Units,
    bool ThisViewOnly,
    bool NeedsConfirm,
    bool RunsOutsideTransactionGroup,
    int Page = 1,
    bool Linked = false,
    IReadOnlyList<double>? Position = null);

/// <summary>How a base point is moved.</summary>
public enum BasePointMoveMode
{
    /// <summary>To an internal position (project coordinates).</summary>
    Position,

    /// <summary>By setting shared coordinates.</summary>
    Shared,
}

/// <summary>The checked arguments of one <c>set_coordinates</c> call.</summary>
public sealed record SetCoordinatesPlan(
    string Operation,
    BasePointMoveMode? Mode,
    IReadOnlyList<double>? Position,
    double? EastWest,
    double? NorthSouth,
    double? Elevation,
    double? AngleDegrees,
    long? LinkInstanceId,
    bool NeedsConfirm,
    long? LocationId = null,
    string? Name = null);

/// <summary>Pure rules of the <c>coordination</c> toolset: argument validation.</summary>
public static class CoordinationRules
{
    /// <summary>Extension of a Revit model.</summary>
    public const string RevitExtension = ".rvt";

    /// <summary>Extension of a DWG file.</summary>
    public const string DwgExtension = ".dwg";

    /// <summary>Extension of a DXF file.</summary>
    public const string DxfExtension = ".dxf";

    /// <summary>Extension of a DGN file.</summary>
    public const string DgnExtension = ".dgn";

    /// <summary>Extension of an IFC file.</summary>
    public const string IfcExtension = ".ifc";

    /// <summary>Extension of a PDF file.</summary>
    public const string PdfExtension = ".pdf";

    /// <summary>Largest PDF page accepted.</summary>
    public const int MaxPdfPage = 10_000;

    /// <summary>Longest name of a project location.</summary>
    public const int MaxLocationNameLength = 128;

    /// <summary>Extensions of the images that can be placed in a view.</summary>
    public static IReadOnlyList<string> ImageExtensions { get; } = [".png", ".jpg", ".jpeg", ".bmp", ".tif", ".tiff", PdfExtension];

    /// <summary>Extensions of the 3D files that can be imported.</summary>
    public static IReadOnlyList<string> Model3dExtensions { get; } = [".sat", ".skp", ".3dm"];

    /// <summary>Extensions of the point clouds that can be linked.</summary>
    public static IReadOnlyList<string> PointCloudExtensions { get; } = [".rcs", ".rcp"];

    /// <summary>Default CAD units: the ones of the file.</summary>
    public const string DefaultUnits = "default";

    /// <summary>Largest coordinate accepted, in metres (survey grids can be far from the origin).</summary>
    public const double MaxCoordinateMetres = 10_000_000;

    /// <summary>Gets the file extensions an operation of <c>manage_links</c> accepts, or none when it takes no file.</summary>
    public static IReadOnlyList<string> ExtensionsOf(string operation) => operation switch
    {
        ManageLinkOperations.LinkRevit or ManageLinkOperations.ReloadFrom => [RevitExtension],
        ManageLinkOperations.LinkIfc => [IfcExtension],
        ManageLinkOperations.LinkCad or ManageLinkOperations.ImportCad => [DwgExtension, DxfExtension, DgnExtension],
        ManageLinkOperations.Import3d => Model3dExtensions,
        ManageLinkOperations.ImportImage => ImageExtensions,
        ManageLinkOperations.LinkPointCloud => PointCloudExtensions,
        _ => [],
    };

    /// <summary>Refuses a PDF page other than 1 for a file that is not a PDF (a folder with no 'path' is checked once the file is known).</summary>
    public static void CheckPageFor(ManageLinksPlan plan, string fileName)
    {
        if (plan.Page != 1 && !string.Equals(ExtensionOf(fileName), PdfExtension, StringComparison.Ordinal))
        {
            throw Invalid("'page' applies to a PDF only.", "Remove 'page' or give a .pdf file.");
        }
    }

    /// <summary>Checks the arguments of <c>manage_links</c> and says what the operation needs.</summary>
    public static ManageLinksPlan CheckManageLinks(ManageLinksRequest request)
    {
        if (request is null)
        {
            throw new ArgumentNullException(nameof(request));
        }

        string operation = request.Operation?.Trim() ?? string.Empty;
        switch (operation)
        {
            case ManageLinkOperations.LinkRevit:
                RejectUnused(operation, ("linkTypeId", request.LinkTypeId), ("instanceId", request.InstanceId), ("viewId", request.ViewId));
                RejectUnused(operation, ("units", request.Units), ("thisViewOnly", request.ThisViewOnly));
                RejectImageFields(operation, request);
                return NewLink(request, operation, [RevitExtension], [LinkPlacements.Origin, LinkPlacements.Shared, LinkPlacements.ProjectBasePoint]);

            case ManageLinkOperations.LinkIfc:
                RejectUnused(operation, ("linkTypeId", request.LinkTypeId), ("instanceId", request.InstanceId), ("viewId", request.ViewId));
                RejectUnused(operation, ("units", request.Units), ("thisViewOnly", request.ThisViewOnly));
                RejectImageFields(operation, request);
                return NewLink(request, operation, [IfcExtension], [LinkPlacements.Origin, LinkPlacements.Shared, LinkPlacements.ProjectBasePoint]);

            case ManageLinkOperations.LinkCad:
            case ManageLinkOperations.ImportCad:
            case ManageLinkOperations.Import3d:
                RejectUnused(operation, ("linkTypeId", request.LinkTypeId), ("instanceId", request.InstanceId));
                RejectImageFields(operation, request);
                return NewLink(request, operation, ExtensionsOf(operation), [LinkPlacements.Origin, LinkPlacements.Center, LinkPlacements.Shared]);

            case ManageLinkOperations.LinkPointCloud:
                RejectUnused(operation, ("linkTypeId", request.LinkTypeId), ("instanceId", request.InstanceId), ("viewId", request.ViewId));
                RejectUnused(operation, ("units", request.Units), ("thisViewOnly", request.ThisViewOnly));
                RejectImageFields(operation, request);
                return NewLink(request, operation, PointCloudExtensions, [LinkPlacements.Origin]);

            case ManageLinkOperations.ImportImage:
                RejectUnused(operation, ("linkTypeId", request.LinkTypeId), ("instanceId", request.InstanceId), ("placement", request.Placement));
                RejectUnused(operation, ("units", request.Units), ("thisViewOnly", request.ThisViewOnly));
                return NewImage(request, operation);

            case ManageLinkOperations.Reload:
                RejectUnused(operation, ("folder", request.Folder), ("path", request.Path), ("instanceId", request.InstanceId));
                RejectUnused(operation, ("placement", request.Placement), ("viewId", request.ViewId), ("units", request.Units), ("thisViewOnly", request.ThisViewOnly));
                RejectImageFields(operation, request);
                return Existing(operation, request, needsConfirm: false, outsideGroup: true);

            case ManageLinkOperations.Unload:
                RejectUnused(operation, ("folder", request.Folder), ("path", request.Path), ("instanceId", request.InstanceId));
                RejectUnused(operation, ("placement", request.Placement), ("viewId", request.ViewId), ("units", request.Units), ("thisViewOnly", request.ThisViewOnly));
                RejectImageFields(operation, request);
                return Existing(operation, request, needsConfirm: true, outsideGroup: true);

            case ManageLinkOperations.ReloadFrom:
                RejectUnused(operation, ("instanceId", request.InstanceId), ("placement", request.Placement), ("viewId", request.ViewId));
                RejectUnused(operation, ("units", request.Units), ("thisViewOnly", request.ThisViewOnly));
                RejectImageFields(operation, request);
                RequireId(operation, "linkTypeId", request.LinkTypeId);
                (string folder, string? path, string? extension) = RequireFile(operation, request, [RevitExtension]);
                return new ManageLinksPlan(operation, folder, path, extension, request.LinkTypeId, null, LinkPlacements.Origin, null, DefaultUnits, false, NeedsConfirm: false, RunsOutsideTransactionGroup: true);

            case ManageLinkOperations.Remove:
                RejectUnused(operation, ("folder", request.Folder), ("path", request.Path), ("placement", request.Placement));
                RejectUnused(operation, ("viewId", request.ViewId), ("units", request.Units), ("thisViewOnly", request.ThisViewOnly));
                RejectImageFields(operation, request);
                if ((request.LinkTypeId is null) == (request.InstanceId is null))
                {
                    throw Invalid(
                        "'remove' needs exactly one of 'linkTypeId' (the type and all its instances) and 'instanceId' (one instance).",
                        "Pass the type id or the instance id given by list_links, not both.");
                }

                RequireId(operation, request.LinkTypeId is null ? "instanceId" : "linkTypeId", request.LinkTypeId ?? request.InstanceId);
                return new ManageLinksPlan(operation, null, null, null, request.LinkTypeId, request.InstanceId, LinkPlacements.Origin, null, DefaultUnits, false, NeedsConfirm: true, RunsOutsideTransactionGroup: false);

            default:
                throw Invalid(
                    "Unknown operation '" + operation + "'.",
                    "Use one of: " + string.Join(", ", LinkOperationNames) + ".");
        }
    }

    /// <summary>Checks the arguments of <c>set_coordinates</c> and says what the operation needs.</summary>
    public static SetCoordinatesPlan CheckSetCoordinates(SetCoordinatesRequest request)
    {
        if (request is null)
        {
            throw new ArgumentNullException(nameof(request));
        }

        string operation = request.Operation?.Trim() ?? string.Empty;
        switch (operation)
        {
            case CoordinateOperations.MoveBasePoint:
            case CoordinateOperations.MoveSurveyPoint:
                RejectUnused(operation, ("angle", request.Angle), ("linkInstanceId", request.LinkInstanceId));
                RejectLocationFields(operation, request);
                return CheckMove(operation, request);

            case CoordinateOperations.SetTrueNorth:
                RejectUnused(operation, ("position", request.Position), ("eastWest", request.EastWest), ("northSouth", request.NorthSouth));
                RejectUnused(operation, ("elevation", request.Elevation), ("linkInstanceId", request.LinkInstanceId));
                RejectLocationFields(operation, request);
                if (request.Angle is not { } angle || double.IsNaN(angle) || double.IsInfinity(angle) || angle < -360 || angle > 360)
                {
                    throw Invalid("'set_true_north' needs 'angle' in degrees, between -360 and 360.", "Pass the angle of project north to true north, for example 12.5.");
                }

                return new SetCoordinatesPlan(operation, null, null, null, null, null, angle, null, NeedsConfirm: false);

            case CoordinateOperations.AcquireFromLink:
            case CoordinateOperations.PublishToLink:
                RejectUnused(operation, ("position", request.Position), ("eastWest", request.EastWest), ("northSouth", request.NorthSouth));
                RejectUnused(operation, ("elevation", request.Elevation), ("angle", request.Angle));
                RejectLocationFields(operation, request);
                RequireId(operation, "linkInstanceId", request.LinkInstanceId);
                return new SetCoordinatesPlan(operation, null, null, null, null, null, null, request.LinkInstanceId, NeedsConfirm: operation == CoordinateOperations.PublishToLink);

            case CoordinateOperations.CreateLocation:
            case CoordinateOperations.RenameLocation:
            case CoordinateOperations.SetCurrentLocation:
            case CoordinateOperations.DeleteLocation:
                return CheckLocation(operation, request);

            default:
                throw Invalid(
                    "Unknown operation '" + operation + "'.",
                    "Use one of: move_base_point, move_survey_point, set_true_north, acquire_from_link, publish_to_link, create_location, rename_location, set_current_location, delete_location.");
        }
    }

    /// <summary>Checks the arguments of <c>assign_worksets</c>.</summary>
    public static IReadOnlyList<long> CheckAssignWorksets(AssignWorksetsRequest request)
    {
        if (request is null)
        {
            throw new ArgumentNullException(nameof(request));
        }

        if (request.Ids is null || request.Ids.Count == 0 || request.Ids.Count > CoordinationTools.MaxElements)
        {
            throw Invalid(
                "'ids' must hold between 1 and " + CoordinationTools.MaxElements.ToString(CultureInfo.InvariantCulture) + " element ids.",
                "Split a longer list over several calls.");
        }

        if (request.Ids.Any(id => id <= 0))
        {
            throw Invalid("'ids' must be positive 64-bit element ids.", "Use ids returned by query_elements or get_element.");
        }

        if (request.WorksetId < 0)
        {
            throw Invalid("'worksetId' must be the id of a user workset.", "Call list_worksets and use the 'id' of the workset.");
        }

        return request.Ids.Distinct().ToArray();
    }

    /// <summary>Gets the lower-case extension of a relative path, with the dot.</summary>
    public static string ExtensionOf(string path)
    {
        int slash = path.LastIndexOfAny(['/', '\\']);
        int dot = path.LastIndexOf('.');
        return dot > slash && dot >= 0 ? path.Substring(dot).ToLowerInvariant() : string.Empty;
    }

    private static IReadOnlyList<string> LinkOperationNames { get; } =
    [
        ManageLinkOperations.LinkRevit,
        ManageLinkOperations.LinkIfc,
        ManageLinkOperations.LinkCad,
        ManageLinkOperations.ImportCad,
        ManageLinkOperations.Import3d,
        ManageLinkOperations.ImportImage,
        ManageLinkOperations.LinkPointCloud,
        ManageLinkOperations.Reload,
        ManageLinkOperations.ReloadFrom,
        ManageLinkOperations.Unload,
        ManageLinkOperations.Remove,
    ];

    private static void RejectLocationFields(string operation, SetCoordinatesRequest request) =>
        RejectUnused(operation, ("locationId", request.LocationId), ("name", request.Name));

    private static SetCoordinatesPlan CheckLocation(string operation, SetCoordinatesRequest request)
    {
        RejectUnused(operation, ("position", request.Position), ("eastWest", request.EastWest), ("northSouth", request.NorthSouth));
        RejectUnused(operation, ("elevation", request.Elevation), ("angle", request.Angle), ("linkInstanceId", request.LinkInstanceId));
        bool needsName = operation is CoordinateOperations.CreateLocation or CoordinateOperations.RenameLocation;
        string? name = null;
        if (needsName)
        {
            name = request.Name?.Trim();
            if (string.IsNullOrEmpty(name) || name!.Length > MaxLocationNameLength || name.IndexOfAny(ProhibitedNameCharacters) >= 0)
            {
                throw Invalid(
                    "'" + operation + "' needs a 'name' of 1 to " + MaxLocationNameLength.ToString(CultureInfo.InvariantCulture) + " characters without any of { } [ ] | ; < > ? ` ~.",
                    "Pass the new name of the project location.");
            }
        }
        else
        {
            RejectUnused(operation, ("name", request.Name));
        }

        if (operation != CoordinateOperations.CreateLocation)
        {
            RequireId(operation, "locationId", request.LocationId);
        }
        else if (request.LocationId is { } source && source <= 0)
        {
            throw Invalid("'locationId' must be a positive 64-bit element id.", "Read it with get_coordinates, or omit it to copy the current location.");
        }

        return new SetCoordinatesPlan(operation, null, null, null, null, null, null, null, NeedsConfirm: operation == CoordinateOperations.DeleteLocation, request.LocationId, name);
    }

    private static char[] ProhibitedNameCharacters { get; } = ['{', '}', '[', ']', '|', ';', '<', '>', '?', '`', '~'];

    private static SetCoordinatesPlan CheckMove(string operation, SetCoordinatesRequest request)
    {
        bool shared = request.EastWest is not null || request.NorthSouth is not null || request.Elevation is not null;
        if ((request.Position is not null) == shared)
        {
            throw Invalid(
                "'" + operation + "' needs either 'position' or at least one of 'eastWest', 'northSouth' and 'elevation', not both.",
                "'position' gives internal project coordinates; 'eastWest', 'northSouth' and 'elevation' give shared coordinates.");
        }

        if (request.Position is not null)
        {
            if (request.Position.Count is not (2 or 3) || request.Position.Any(v => !IsCoordinate(v)))
            {
                throw Invalid("'position' must be [x, y] or [x, y, z] in metres.", "Pass finite numbers, for example [12.5, 4.0].");
            }

            return new SetCoordinatesPlan(operation, BasePointMoveMode.Position, request.Position.ToArray(), null, null, null, null, null, NeedsConfirm: false);
        }

        foreach ((string name, double? value) in new[] { ("eastWest", request.EastWest), ("northSouth", request.NorthSouth), ("elevation", request.Elevation) })
        {
            if (value is { } number && !IsCoordinate(number))
            {
                throw Invalid("'" + name + "' must be a finite number of metres.", "Pass a value such as 125000.25.");
            }
        }

        return new SetCoordinatesPlan(operation, BasePointMoveMode.Shared, null, request.EastWest, request.NorthSouth, request.Elevation, null, null, NeedsConfirm: false);
    }

    private static void RejectImageFields(string operation, ManageLinksRequest request) =>
        RejectUnused(operation, ("page", request.Page), ("linked", request.Linked), ("position", request.Position));

    private static ManageLinksPlan NewImage(ManageLinksRequest request, string operation)
    {
        (string folder, string? path, string? extension) = RequireFile(operation, request, ImageExtensions);
        int page = request.Page ?? 1;
        if (page < 1 || page > MaxPdfPage)
        {
            throw Invalid("'page' must be between 1 and " + MaxPdfPage.ToString(CultureInfo.InvariantCulture) + ".", "Pass the number of the PDF page, starting at 1.");
        }

        if (request.Position is not null && (request.Position.Count is not (2 or 3) || request.Position.Any(v => !IsCoordinate(v))))
        {
            throw Invalid("'position' must be [x, y] or [x, y, z] in metres.", "Pass finite numbers, for example [12.5, 4.0].");
        }

        var plan = new ManageLinksPlan(
            operation,
            folder,
            path,
            extension,
            null,
            null,
            LinkPlacements.Origin,
            request.ViewId,
            DefaultUnits,
            false,
            NeedsConfirm: false,
            RunsOutsideTransactionGroup: false,
            page,
            request.Linked == true,
            request.Position?.ToArray());
        if (path is not null)
        {
            CheckPageFor(plan, path);
        }

        return plan;
    }

    private static ManageLinksPlan NewLink(ManageLinksRequest request, string operation, IReadOnlyList<string> extensions, string[] placements)
    {
        (string folder, string? path, string? extension) = RequireFile(operation, request, extensions);
        string placement = string.IsNullOrWhiteSpace(request.Placement) ? LinkPlacements.Origin : request.Placement!.Trim();
        if (!placements.Contains(placement, StringComparer.Ordinal))
        {
            throw Invalid(
                "'placement' '" + placement + "' is not available for '" + operation + "'.",
                "Use one of: " + string.Join(", ", placements) + ".");
        }

        string units = string.IsNullOrWhiteSpace(request.Units) ? DefaultUnits : request.Units!.Trim();
        return new ManageLinksPlan(
            operation,
            folder,
            path,
            extension,
            null,
            null,
            placement,
            request.ViewId,
            units,
            request.ThisViewOnly == true,
            NeedsConfirm: false,
            RunsOutsideTransactionGroup: false);
    }

    private static ManageLinksPlan Existing(string operation, ManageLinksRequest request, bool needsConfirm, bool outsideGroup)
    {
        RequireId(operation, "linkTypeId", request.LinkTypeId);
        return new ManageLinksPlan(operation, null, null, null, request.LinkTypeId, null, LinkPlacements.Origin, null, DefaultUnits, false, needsConfirm, outsideGroup);
    }

    private static (string Folder, string? Path, string? Extension) RequireFile(string operation, ManageLinksRequest request, IReadOnlyList<string> extensions)
    {
        if (string.IsNullOrWhiteSpace(request.Folder))
        {
            throw Invalid(
                "'" + operation + "' needs 'folder'.",
                "Pass the alias of a folder allowed in the BIMproxy settings, and the path of the file below it.");
        }

        if (string.IsNullOrWhiteSpace(request.Path))
        {
            // No path: the folder must hold exactly one file of the right type.
            return (request.Folder!.Trim(), null, null);
        }

        string extension = ExtensionOf(request.Path!);
        if (!extensions.Contains(extension, StringComparer.Ordinal))
        {
            throw Invalid(
                "'" + operation + "' needs a file of type " + string.Join(" or ", extensions) + ".",
                "Check the file name in 'path'.");
        }

        return (request.Folder!.Trim(), request.Path!.Trim(), extension);
    }

    private static void RequireId(string operation, string name, long? value)
    {
        if (value is not > 0)
        {
            throw Invalid("'" + operation + "' needs '" + name + "', a positive 64-bit element id.", "Read it with list_links or get_coordinates.");
        }
    }

    private static void RejectUnused(string operation, params (string Name, object? Value)[] fields)
    {
        foreach ((string name, object? value) in fields)
        {
            if (value is not null && !(value is string text && text.Length == 0))
            {
                throw Invalid("'" + name + "' does not apply to '" + operation + "'.", "Remove '" + name + "' from the arguments.");
            }
        }
    }

    private static bool IsCoordinate(double value) => !double.IsNaN(value) && !double.IsInfinity(value) && Math.Abs(value) <= MaxCoordinateMetres;

    private static BimproxyException Invalid(string message, string hint) => new(ErrorCodes.InvalidArguments, message, hint);
}
