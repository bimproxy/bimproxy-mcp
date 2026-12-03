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
/// <param name="Operation">Operation (see <see cref="ManageLinkOperations"/>).</param>
/// <param name="Folder">Folder alias, when the operation reads a file.</param>
/// <param name="Path">Relative path of the file, when the operation reads a file.</param>
/// <param name="FileExtension">Lower-case extension of the file (with the dot), or null.</param>
/// <param name="LinkTypeId">Link type id, when the operation needs one.</param>
/// <param name="InstanceId">Link instance id (remove).</param>
/// <param name="Placement">Placement (new links), see <see cref="LinkPlacements"/>.</param>
/// <param name="ViewId">Guiding view of a CAD file.</param>
/// <param name="Units">CAD units.</param>
/// <param name="ThisViewOnly">Whether a CAD file is visible in one view only.</param>
/// <param name="NeedsConfirm">Whether the call needs <c>confirm</c>.</param>
/// <param name="RunsOutsideTransactionGroup">Whether Revit refuses the operation inside a transaction group.</param>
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
    bool RunsOutsideTransactionGroup);

/// <summary>How a base point is moved.</summary>
public enum BasePointMoveMode
{
    /// <summary>To an internal position (project coordinates).</summary>
    Position,

    /// <summary>By setting shared coordinates.</summary>
    Shared,
}

/// <summary>The checked arguments of one <c>set_coordinates</c> call.</summary>
/// <param name="Operation">Operation (see <see cref="CoordinateOperations"/>).</param>
/// <param name="Mode">Move mode (moves only).</param>
/// <param name="Position">Internal position in metres: x, y and optional z (moves by position).</param>
/// <param name="EastWest">Shared east/west in metres.</param>
/// <param name="NorthSouth">Shared north/south in metres.</param>
/// <param name="Elevation">Shared elevation in metres.</param>
/// <param name="AngleDegrees">Angle to true north in degrees.</param>
/// <param name="LinkInstanceId">Link instance id (acquire, publish).</param>
/// <param name="NeedsConfirm">Whether the call needs <c>confirm</c>.</param>
public sealed record SetCoordinatesPlan(
    string Operation,
    BasePointMoveMode? Mode,
    IReadOnlyList<double>? Position,
    double? EastWest,
    double? NorthSouth,
    double? Elevation,
    double? AngleDegrees,
    long? LinkInstanceId,
    bool NeedsConfirm);

/// <summary>Pure rules of the <c>coordination</c> toolset: argument validation.</summary>
public static class CoordinationRules
{
    /// <summary>Extension of a Revit model.</summary>
    public const string RevitExtension = ".rvt";

    /// <summary>Extension of a DWG file.</summary>
    public const string DwgExtension = ".dwg";

    /// <summary>Extension of a DXF file.</summary>
    public const string DxfExtension = ".dxf";

    /// <summary>Default CAD units: the ones of the file.</summary>
    public const string DefaultUnits = "default";

    /// <summary>Largest coordinate accepted, in metres (survey grids can be far from the origin).</summary>
    public const double MaxCoordinateMetres = 10_000_000;

    /// <summary>Checks the arguments of <c>manage_links</c> and says what the operation needs.</summary>
    /// <param name="request">The request.</param>
    /// <returns>The checked arguments.</returns>
    /// <exception cref="BimproxyException">An argument is missing, unknown for this operation or out of range.</exception>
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
                return NewLink(request, operation, [RevitExtension], [LinkPlacements.Origin, LinkPlacements.Shared, LinkPlacements.ProjectBasePoint]);

            case ManageLinkOperations.LinkCad:
            case ManageLinkOperations.ImportCad:
                RejectUnused(operation, ("linkTypeId", request.LinkTypeId), ("instanceId", request.InstanceId));
                return NewLink(request, operation, [DwgExtension, DxfExtension], [LinkPlacements.Origin, LinkPlacements.Center, LinkPlacements.Shared]);

            case ManageLinkOperations.Reload:
                RejectUnused(operation, ("folder", request.Folder), ("path", request.Path), ("instanceId", request.InstanceId));
                RejectUnused(operation, ("placement", request.Placement), ("viewId", request.ViewId), ("units", request.Units), ("thisViewOnly", request.ThisViewOnly));
                return Existing(operation, request, needsConfirm: false, outsideGroup: true);

            case ManageLinkOperations.Unload:
                RejectUnused(operation, ("folder", request.Folder), ("path", request.Path), ("instanceId", request.InstanceId));
                RejectUnused(operation, ("placement", request.Placement), ("viewId", request.ViewId), ("units", request.Units), ("thisViewOnly", request.ThisViewOnly));
                return Existing(operation, request, needsConfirm: true, outsideGroup: true);

            case ManageLinkOperations.ReloadFrom:
                RejectUnused(operation, ("instanceId", request.InstanceId), ("placement", request.Placement), ("viewId", request.ViewId));
                RejectUnused(operation, ("units", request.Units), ("thisViewOnly", request.ThisViewOnly));
                RequireId(operation, "linkTypeId", request.LinkTypeId);
                (string folder, string? path, string? extension) = RequireFile(operation, request, [RevitExtension]);
                return new ManageLinksPlan(operation, folder, path, extension, request.LinkTypeId, null, LinkPlacements.Origin, null, DefaultUnits, false, NeedsConfirm: false, RunsOutsideTransactionGroup: true);

            case ManageLinkOperations.Remove:
                RejectUnused(operation, ("folder", request.Folder), ("path", request.Path), ("placement", request.Placement));
                RejectUnused(operation, ("viewId", request.ViewId), ("units", request.Units), ("thisViewOnly", request.ThisViewOnly));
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
    /// <param name="request">The request.</param>
    /// <returns>The checked arguments.</returns>
    /// <exception cref="BimproxyException">An argument is missing, unknown for this operation or out of range.</exception>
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
                return CheckMove(operation, request);

            case CoordinateOperations.SetTrueNorth:
                RejectUnused(operation, ("position", request.Position), ("eastWest", request.EastWest), ("northSouth", request.NorthSouth));
                RejectUnused(operation, ("elevation", request.Elevation), ("linkInstanceId", request.LinkInstanceId));
                if (request.Angle is not { } angle || double.IsNaN(angle) || double.IsInfinity(angle) || angle < -360 || angle > 360)
                {
                    throw Invalid("'set_true_north' needs 'angle' in degrees, between -360 and 360.", "Pass the angle of project north to true north, for example 12.5.");
                }

                return new SetCoordinatesPlan(operation, null, null, null, null, null, angle, null, NeedsConfirm: false);

            case CoordinateOperations.AcquireFromLink:
            case CoordinateOperations.PublishToLink:
                RejectUnused(operation, ("position", request.Position), ("eastWest", request.EastWest), ("northSouth", request.NorthSouth));
                RejectUnused(operation, ("elevation", request.Elevation), ("angle", request.Angle));
                RequireId(operation, "linkInstanceId", request.LinkInstanceId);
                return new SetCoordinatesPlan(operation, null, null, null, null, null, null, request.LinkInstanceId, NeedsConfirm: operation == CoordinateOperations.PublishToLink);

            default:
                throw Invalid(
                    "Unknown operation '" + operation + "'.",
                    "Use one of: move_base_point, move_survey_point, set_true_north, acquire_from_link, publish_to_link.");
        }
    }

    /// <summary>Checks the arguments of <c>assign_worksets</c>.</summary>
    /// <param name="request">The request.</param>
    /// <returns>The distinct element ids, in request order.</returns>
    /// <exception cref="BimproxyException">The ids or the workset are invalid.</exception>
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
    /// <param name="path">The path.</param>
    /// <returns>The extension, or an empty string.</returns>
    public static string ExtensionOf(string path)
    {
        int slash = path.LastIndexOfAny(['/', '\\']);
        int dot = path.LastIndexOf('.');
        return dot > slash && dot >= 0 ? path.Substring(dot).ToLowerInvariant() : string.Empty;
    }

    private static IReadOnlyList<string> LinkOperationNames { get; } =
    [
        ManageLinkOperations.LinkRevit,
        ManageLinkOperations.LinkCad,
        ManageLinkOperations.ImportCad,
        ManageLinkOperations.Reload,
        ManageLinkOperations.ReloadFrom,
        ManageLinkOperations.Unload,
        ManageLinkOperations.Remove,
    ];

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

    private static ManageLinksPlan NewLink(ManageLinksRequest request, string operation, string[] extensions, string[] placements)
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

    private static (string Folder, string? Path, string? Extension) RequireFile(string operation, ManageLinksRequest request, string[] extensions)
    {
        if (string.IsNullOrWhiteSpace(request.Folder))
        {
            throw Invalid(
                "'" + operation + "' needs 'folder'.",
                "Pass the alias of a folder allowed in the BIMproxy settings, and the path of the file below it.");
        }

        if (string.IsNullOrWhiteSpace(request.Path))
        {
            // No path: the folder must hold exactly one file of the right type (checked where the folder is read).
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
            throw Invalid("'" + operation + "' needs '" + name + "', a positive 64-bit element id.", "Read it with list_links.");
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
