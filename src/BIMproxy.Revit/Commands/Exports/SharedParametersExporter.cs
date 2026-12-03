// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Tools.Exports;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Privacy;
using BIMproxy.Revit.Commands.Parameters;

namespace BIMproxy.Revit.Commands.Exports;

/// <summary>
/// The <c>shared-parameters</c> export: the shared parameters used in the model, written to a new shared parameter file
/// (one group). The file is created in the staging folder of the export, so nothing outside an allowed folder is touched,
/// and the user's own shared parameter file setting is restored afterwards.
/// </summary>
internal static class SharedParametersExporter
{
    /// <summary>Name of the single group of the file.</summary>
    public const string GroupName = "Model shared parameters";

    /// <summary>Writes the file.</summary>
    /// <param name="document">The document.</param>
    /// <param name="path">Full path of the file to create (in the staging folder).</param>
    /// <param name="problems">Receives the parameters that could not be written.</param>
    public static void Write(Document document, string path, List<ExportProblem> problems)
    {
        // FilteredElementCollector.OfClass(SharedParameterElement): the shared parameters that exist in the document.
        List<SharedParameterElement> parameters;
        using (var collector = new FilteredElementCollector(document))
        {
            parameters = collector
                .OfClass(typeof(SharedParameterElement))
                .Cast<SharedParameterElement>()
                .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(p => p.GuidValue)
                .ToList();
        }

        if (parameters.Count == 0)
        {
            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "The model has no shared parameter to export.",
                "Shared parameters appear in a model once they are added to it (manage_shared_parameters bind, or in Revit).");
        }

        using ParameterDefinitionSupport.SharedFileScope scope = ParameterDefinitionSupport.OpenFile(document.Application, path, create: true, out _);
        DefinitionGroup group = scope.File.Groups.Create(GroupName);
        int written = 0;
        foreach (SharedParameterElement parameter in parameters)
        {
            // ParameterElement.GetDefinition (2016), SharedParameterElement.GuidValue and ShouldHideWhenNoValue (2016),
            // InternalDefinition.Visible (2019), Definition.GetDataType (2022), ExternalDefinitionCreationOptions (GUID 2015, HideWhenNoValue 2020).
            InternalDefinition? definition = parameter.GetDefinition();
            if (definition is null)
            {
                problems.Add(new ExportProblem(null, "Shared parameter " + parameter.GuidValue.ToString("D") + " has no definition and was skipped."));
                continue;
            }

            try
            {
                var options = new ExternalDefinitionCreationOptions(definition.Name, definition.GetDataType())
                {
                    GUID = parameter.GuidValue,
                    Visible = definition.Visible,
                    HideWhenNoValue = parameter.ShouldHideWhenNoValue(),
                };
                _ = group.Definitions.Create(options);
                written++;
            }
            catch (Autodesk.Revit.Exceptions.ArgumentException)
            {
                problems.Add(new ExportProblem(
                    null,
                    "Shared parameter " + parameter.GuidValue.ToString("D") + " was skipped: its name is already used by another one or its data type cannot be written."));
            }
        }

        if (written == 0)
        {
            throw new BimproxyException(
                ErrorCodes.RevitFailure,
                "Revit could not write any shared parameter.",
                "See the problems of the response; the shared parameters may share one name.",
                ErrorDetails.Technical(("count", parameters.Count.ToString(CultureInfo.InvariantCulture))));
        }
    }
}
