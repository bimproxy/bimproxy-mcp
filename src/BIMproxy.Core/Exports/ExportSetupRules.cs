// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Tools.Exports;
using BIMproxy.Core.Errors;

namespace BIMproxy.Core.Exports;

/// <summary>A checked <c>manage_export_setups</c> request.</summary>
public sealed record ExportSetupPlan(
    string Operation,
    string Kind,
    string Name,
    string? NewName,
    string? BasedOn,
    IReadOnlyList<string> OptionNames);

/// <summary>Checks the arguments of <c>manage_export_setups</c> without Revit.</summary>
public static class ExportSetupRules
{
    /// <summary>Checks a request.</summary>
    public static ExportSetupPlan Check(ManageExportSetupsRequest request)
    {
        if (request is null)
        {
            throw new ArgumentNullException(nameof(request));
        }

        string operation = request.Operation?.Trim() ?? string.Empty;
        if (operation is not (ExportSetupOperations.Create or ExportSetupOperations.Modify))
        {
            throw Invalid("Unknown operation.", "Use 'create' or 'modify'.");
        }

        string kind = request.Kind?.Trim().ToLowerInvariant() ?? string.Empty;
        if (kind is not (ExportSetupKinds.Dwg or ExportSetupKinds.Dgn))
        {
            throw Invalid("Unknown kind.", "Use 'dwg' (also for dxf) or 'dgn'.");
        }

        string name = CheckName(request.Name, "name");
        string? newName = string.IsNullOrWhiteSpace(request.NewName) ? null : CheckName(request.NewName, "newName");
        string? basedOn = string.IsNullOrWhiteSpace(request.BasedOn) ? null : request.BasedOn!.Trim();
        if (operation == ExportSetupOperations.Create && newName is not null)
        {
            throw Invalid("'newName' only applies to 'modify'.", "Remove it; 'name' is the name of the new setup.");
        }

        if (operation == ExportSetupOperations.Modify && basedOn is not null)
        {
            throw Invalid("'basedOn' only applies to 'create'.", "Remove it.");
        }

        var options = new List<string>();
        Add(options, request.ExportViewsAsExternalReferences, nameof(request.ExportViewsAsExternalReferences));
        Add(options, request.HideScopeBoxes, nameof(request.HideScopeBoxes));
        Add(options, request.HideReferencePlanes, nameof(request.HideReferencePlanes));
        Add(options, request.HideUnreferencedViewTags, nameof(request.HideUnreferencedViewTags));
        Add(options, request.PreserveCoincidentLines, nameof(request.PreserveCoincidentLines));
        Add(options, request.Colors, nameof(request.Colors));
        if (request.Unit is not null || request.SharedCoordinates is not null)
        {
            if (kind != ExportSetupKinds.Dwg)
            {
                throw Invalid("'unit' and 'sharedCoordinates' only apply to dwg setups.", "Remove them for a dgn setup.");
            }

            Add(options, request.Unit, nameof(request.Unit));
            Add(options, request.SharedCoordinates, nameof(request.SharedCoordinates));
        }

        if (operation == ExportSetupOperations.Modify && options.Count == 0 && newName is null)
        {
            throw Invalid("'modify' changes nothing.", "Pass 'newName' or at least one option.");
        }

        return new ExportSetupPlan(operation, kind, name, newName, basedOn, options);
    }

    private static void Add(List<string> options, object? value, string name)
    {
        if (value is not null)
        {
            options.Add(char.ToLowerInvariant(name[0]) + name.Substring(1));
        }
    }

    private static string CheckName(string? name, string argument)
    {
        string trimmed = name?.Trim() ?? string.Empty;
        if (trimmed.Length == 0 || trimmed.Length > 100 || trimmed.IndexOfAny(['{', '}', '[', ']', '|', ';', '<', '>', '?', '`', '~', '\\', '/', ':', '*', '"']) >= 0)
        {
            throw Invalid("'" + argument + "' is empty, too long (100) or holds a character Revit refuses.", "Use a short plain name.");
        }

        return trimmed;
    }

    private static BimproxyException Invalid(string message, string hint) => new(ErrorCodes.InvalidArguments, message, hint);
}
