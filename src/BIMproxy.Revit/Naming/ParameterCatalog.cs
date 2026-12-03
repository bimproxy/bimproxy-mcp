// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Core.Content;
using BIMproxy.Core.Naming;
using BIMproxy.Core.Privacy;

namespace BIMproxy.Revit.Naming;

/// <summary>
/// Language-independent catalog of Revit <see cref="BuiltInParameter"/> identifiers.
/// Built lazily on Revit's main thread by combining internal ids, current-session labels from
/// <c>LabelUtils.GetLabelFor(BuiltInParameter)</c>, and embedded EN/FR label tables.
/// </summary>
public sealed class ParameterCatalog
{
    private NameResolver<BuiltInParameter>? _resolver;
    private Dictionary<BuiltInParameter, string>? _currentLabels;

    /// <summary>Resolves a built-in parameter id or localized label (EN, FR, or running Revit language).</summary>
    /// <param name="input">Internal id (e.g. <c>WALL_BASE_OFFSET</c>) or localized label.</param>
    /// <returns>The resolution result.</returns>
    public NameResolution<BuiltInParameter> Resolve(string? input)
    {
        EnsureInitialized();
        return _resolver!.Resolve(input);
    }

    /// <summary>Resolves a built-in parameter id or localized label, throwing a structured <c>BimproxyException</c> on failure.</summary>
    /// <param name="input">Internal id or localized label.</param>
    /// <returns>The resolved <see cref="BuiltInParameter"/>.</returns>
    public BuiltInParameter ResolveOrThrow(string input)
    {
        NameResolution<BuiltInParameter> resolution = Resolve(input);
        NameEntry<BuiltInParameter> entry = NameResolutionErrors.UnwrapOrThrow(
            resolution,
            input,
            "parameter",
            preferredLanguage: "current",
            discoveryHint: "Retry using one of the suggested internal ids in 'details.suggestions'.");
        return entry.Key;
    }

    /// <summary>Gets the display label of a built-in parameter in the running Revit language, falling back to its internal id.</summary>
    /// <param name="parameter">The built-in parameter.</param>
    /// <returns>The localized display label or internal id.</returns>
    public string GetCurrentLabel(BuiltInParameter parameter)
    {
        EnsureInitialized();
        return _currentLabels!.TryGetValue(parameter, out string? label) ? label : parameter.ToString();
    }

    /// <summary>Creates a contract <see cref="ParameterRef"/> from a Revit <see cref="Parameter"/>.</summary>
    /// <param name="parameter">The Revit parameter.</param>
    /// <param name="text">Model text factory.</param>
    /// <returns>The parameter reference carrying built-in id and/or shared GUID plus display name.</returns>
    public static ParameterRef ToRef(Parameter parameter, ModelTextFactory text)
    {
        if (parameter is null)
        {
            throw new ArgumentNullException(nameof(parameter));
        }

        if (text is null)
        {
            throw new ArgumentNullException(nameof(text));
        }

        BuiltInParameter builtInParameter = parameter.Definition is InternalDefinition internalDef
            ? internalDef.BuiltInParameter
            : BuiltInParameter.INVALID;
        string? builtIn = builtInParameter != BuiltInParameter.INVALID ? builtInParameter.ToString() : null;

        string? sharedGuid = parameter.IsShared ? parameter.GUID.ToString("D") : null;
        string? name = parameter.Definition?.Name;

        // A name equal to the fixed built-in label is Revit interface text, never model data: it must not be rewritten
        // by alias substitution. Any other name stays Technical.
        DataClass nameClass = builtIn is null || parameter.IsShared
            ? DataClass.Technical
            : RevitUiText.Classify(name, TryGetRevitLabel(builtInParameter));
        return new ParameterRef(builtIn, sharedGuid, text.Create(name, nameClass));
    }

    /// <summary>Creates a contract <see cref="ParameterRef"/> from a <see cref="BuiltInParameter"/>.</summary>
    /// <param name="parameter">The built-in parameter.</param>
    /// <param name="text">Model text factory.</param>
    /// <returns>The parameter reference carrying built-in id and localized display name.</returns>
    public ParameterRef ToRef(BuiltInParameter parameter, ModelTextFactory text)
    {
        if (text is null)
        {
            throw new ArgumentNullException(nameof(text));
        }

        return new ParameterRef(parameter.ToString(), null, text.Create(GetCurrentLabel(parameter), RevitUiText.Classify(GetCurrentLabel(parameter), TryGetRevitLabel(parameter))));
    }

    private void EnsureInitialized()
    {
        if (_resolver is not null)
        {
            return;
        }

        IReadOnlyList<LabelDump> embedded = EmbeddedLabels.LoadAll();
        var currentLabels = new Dictionary<BuiltInParameter, string>();
        var entries = new List<NameEntry<BuiltInParameter>>();
        var seen = new HashSet<BuiltInParameter>();

        foreach (BuiltInParameter builtIn in EmbeddedLabels.GetEnumValues<BuiltInParameter>())
        {
            if (builtIn == BuiltInParameter.INVALID || !seen.Add(builtIn))
            {
                continue;
            }

            string id = builtIn.ToString();
            var labels = new Dictionary<string, string>(StringComparer.Ordinal);

            string? current = TryGetRevitLabel(builtIn);
            if (!string.IsNullOrWhiteSpace(current))
            {
                labels["current"] = current!;
                currentLabels[builtIn] = current!;
            }

            foreach (LabelDump dump in embedded)
            {
                if (dump.Parameters.TryGetValue(id, out string? localized) && !string.IsNullOrWhiteSpace(localized))
                {
                    labels[dump.Language] = localized;
                }
            }

            entries.Add(new NameEntry<BuiltInParameter>(builtIn, id, labels));
        }

        _currentLabels = currentLabels;
        _resolver = new NameResolver<BuiltInParameter>(entries);
    }

    internal static string? TryGetRevitLabel(BuiltInParameter builtIn)
    {
        try
        {
            return LabelUtils.GetLabelFor(builtIn);
        }
        catch (Autodesk.Revit.Exceptions.InvalidOperationException)
        {
            // Revit throws InvalidOperationException for built-in enum values that have no user-visible label.
            return null;
        }
    }
}
