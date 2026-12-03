// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Responses;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Naming;
using BIMproxy.Core.Privacy;
using BIMproxy.Core.Query;
using BIMproxy.Revit.Compatibility;
using BIMproxy.Revit.Naming;

namespace BIMproxy.Revit.Query;

/// <summary>One parameter resolved at document scope for filtering or field projection.</summary>
/// <param name="CanonicalId">Stable unique id (built-in enum name, shared GUID, or project parameter id).</param>
/// <param name="ParameterId">Revit <see cref="Autodesk.Revit.DB.ElementId"/> usable with <see cref="ParameterFilterRuleFactory"/>.</param>
/// <param name="BuiltIn">Built-in parameter enum value, or <see cref="BuiltInParameter.INVALID"/>.</param>
/// <param name="SharedGuid">Shared parameter GUID, or null.</param>
/// <param name="DisplayName">Display name in the running Revit language.</param>
/// <param name="KnownStorageKind">Storage type when determinable before inspecting an element; otherwise null.</param>
/// <param name="KnownDataType">Forge data type (<see cref="Definition.GetDataType"/>) when known up front; otherwise null.</param>
internal sealed record ResolvedQueryParameter(
    string CanonicalId,
    ElementId ParameterId,
    BuiltInParameter BuiltIn,
    Guid? SharedGuid,
    string DisplayName,
    ParameterStorageKind? KnownStorageKind,
    ForgeTypeId? KnownDataType)
{
    /// <summary>Finds this parameter on <paramref name="element"/> (or optionally its type when <paramref name="elementType"/> is supplied).</summary>
    /// <param name="element">Target element.</param>
    /// <param name="elementType">Optional element type fallback.</param>
    /// <param name="isInstance">Outputs true when found on <paramref name="element"/>, false when found on <paramref name="elementType"/>.</param>
    /// <returns>The matching Revit <see cref="Parameter"/>, or null when absent.</returns>
    public Parameter? FindOn(Element element, ElementType? elementType, out bool isInstance)
    {
        Parameter? instanceParam = LookupDirect(element);
        if (instanceParam is not null)
        {
            isInstance = element is not ElementType;
            return instanceParam;
        }

        if (elementType is not null)
        {
            Parameter? typeParam = LookupDirect(elementType);
            if (typeParam is not null)
            {
                isInstance = false;
                return typeParam;
            }
        }

        isInstance = true;
        return null;
    }

    private Parameter? LookupDirect(Element owner)
    {
        if (BuiltIn != BuiltInParameter.INVALID)
        {
            return owner.get_Parameter(BuiltIn);
        }

        if (SharedGuid is { } guid)
        {
            return owner.get_Parameter(guid);
        }

        foreach (Parameter parameter in owner.Parameters)
        {
            if (parameter.Id == ParameterId)
            {
                return parameter;
            }
        }

        return null;
    }
}

/// <summary>
/// Resolves parameter identifiers, shared parameter GUIDs, and localized display names (EN, FR, or running Revit language)
/// across a document's built-in, shared, and project parameters. Uses category scope to disambiguate when <c>categories</c>
/// is specified.
/// </summary>
internal sealed class DocumentParameterCatalog
{
    private readonly Document _doc;
    private readonly ParameterCatalog _builtInCatalog;
    private readonly IReadOnlyList<BuiltInCategory> _categoryScope;
    private List<ResolvedQueryParameter>? _documentParameters;
    private NameResolver<ResolvedQueryParameter>? _documentParamResolver;
    private HashSet<long>? _filterableCategoryParamIds;
    private bool _filterableLoaded;

    public DocumentParameterCatalog(
        Document doc,
        ParameterCatalog builtInCatalog,
        IReadOnlyList<BuiltInCategory> categoryScope)
    {
        _doc = doc ?? throw new ArgumentNullException(nameof(doc));
        _builtInCatalog = builtInCatalog ?? throw new ArgumentNullException(nameof(builtInCatalog));
        _categoryScope = categoryScope ?? throw new ArgumentNullException(nameof(categoryScope));
    }

    /// <summary>Resolves one parameter query or throws a structured <c>invalid_arguments</c> or <c>ambiguous_name</c> error.</summary>
    /// <param name="rawInput">Raw input string from the request.</param>
    /// <param name="includeBuiltInFieldHints">When true (for <c>fields</c>), includes built-in field names in not-found hints/suggestions.</param>
    /// <returns>The resolved parameter.</returns>
    public ResolvedQueryParameter ResolveOrThrow(string rawInput, bool includeBuiltInFieldHints = false)
    {
        string trimmed = rawInput.Trim();

        // 1. Shared parameter GUID in any standard format.
        if (Guid.TryParse(trimmed, out Guid parsedGuid))
        {
            SharedParameterElement? shared = SharedParameterElement.Lookup(_doc, parsedGuid);
            if (shared is not null)
            {
                return FromParameterElement(shared);
            }

            ResolvedQueryParameter[] sharedParams = GetDocumentParameters()
                .Where(p => p.SharedGuid.HasValue)
                .Take(NameResolver<int>.DefaultMaxSuggestions)
                .ToArray();
            var pairs = new List<(string Key, string Value)> { ("input", rawInput) };
            if (sharedParams.Length > 0)
            {
                pairs.Add(("suggestions", string.Join(", ", sharedParams.Select(FormatResolved))));
            }

            throw new BimproxyException(
                ErrorCodes.InvalidArguments,
                "Unknown shared parameter GUID in the target document.",
                "Verify the shared parameter GUID with 'get_parameters' on a target element, or use a built-in parameter id.",
                ErrorDetails.Technical(pairs.ToArray()));
        }

        // 2. Exact built-in parameter id (case-insensitive) takes immediate precedence over display names.
        NameResolution<BuiltInParameter> builtInResolution = _builtInCatalog.Resolve(trimmed);
        if (builtInResolution is ResolvedName<BuiltInParameter> exactBuiltIn
            && string.Equals(exactBuiltIn.Entry.Id, trimmed, StringComparison.OrdinalIgnoreCase))
        {
            return FromBuiltIn(exactBuiltIn.Entry.Key);
        }

        // 3. Combine normalized label matches from document parameters (shared/project) and built-in parameters.
        NameResolution<ResolvedQueryParameter> docResolution = GetDocumentParamResolver().Resolve(trimmed);
        var candidates = new List<ResolvedQueryParameter>();

        if (docResolution is ResolvedName<ResolvedQueryParameter> docSingle)
        {
            candidates.Add(docSingle.Entry.Key);
        }
        else if (docResolution is AmbiguousName<ResolvedQueryParameter> docAmbiguous)
        {
            candidates.AddRange(docAmbiguous.Candidates.Select(c => c.Key));
        }

        if (builtInResolution is ResolvedName<BuiltInParameter> builtInSingle)
        {
            candidates.Add(FromBuiltIn(builtInSingle.Entry.Key));
        }
        else if (builtInResolution is AmbiguousName<BuiltInParameter> builtInAmbiguous)
        {
            candidates.AddRange(builtInAmbiguous.Candidates.Select(c => FromBuiltIn(c.Key)));
        }

        if (candidates.Count == 1)
        {
            return candidates[0];
        }

        if (candidates.Count > 1)
        {
            // When categories were specified, narrow ambiguous display names to parameters applicable to those categories.
            HashSet<long>? filterable = GetFilterableCategoryParamIds();
            if (filterable is not null && filterable.Count > 0)
            {
                List<ResolvedQueryParameter> narrowed = candidates
                    .Where(c => filterable.Contains(RevitElements.ToInt64(c.ParameterId)))
                    .ToList();
                if (narrowed.Count == 1)
                {
                    return narrowed[0];
                }

                if (narrowed.Count > 1)
                {
                    candidates = narrowed;
                }
            }

            candidates.Sort(static (a, b) => StringComparer.Ordinal.Compare(a.CanonicalId, b.CanonicalId));
            throw new BimproxyException(
                ErrorCodes.AmbiguousName,
                "Ambiguous parameter name: it matches more than one internal identifier.",
                "Retry using one of the exact internal ids or shared GUIDs listed in 'details.candidates'.",
                ErrorDetails.Technical(
                    ("input", rawInput),
                    ("candidates", string.Join(", ", candidates.Select(FormatResolved)))));
        }

        // 4. Not found: gather closest suggestions from document parameters, built-in parameters, and (if fields) built-in field names.
        var suggestions = new List<string>();
        if (includeBuiltInFieldHints)
        {
            string normalizedInput = NameNormalizer.Normalize(trimmed);
            foreach (string builtInField in ElementQueryValidator.BuiltInFieldNames
                .OrderBy(f => NameNormalizer.EditDistance(normalizedInput, NameNormalizer.Normalize(f)))
                .ThenBy(f => f, StringComparer.Ordinal)
                .Take(2))
            {
                if (NameNormalizer.EditDistance(normalizedInput, NameNormalizer.Normalize(builtInField)) <= 3)
                {
                    suggestions.Add(builtInField);
                }
            }
        }

        if (docResolution is NameNotFound<ResolvedQueryParameter> docNotFound)
        {
            foreach (NameEntry<ResolvedQueryParameter> entry in docNotFound.Suggestions.Take(2))
            {
                suggestions.Add(FormatResolved(entry.Key));
            }
        }

        if (builtInResolution is NameNotFound<BuiltInParameter> builtInNotFound)
        {
            foreach (NameEntry<BuiltInParameter> entry in builtInNotFound.Suggestions)
            {
                if (suggestions.Count >= NameResolver<int>.DefaultMaxSuggestions)
                {
                    break;
                }

                string label = entry.GetDisplayLabel("current");
                suggestions.Add(string.Equals(label, entry.Id, StringComparison.Ordinal)
                    ? entry.Id
                    : $"{entry.Id} ({label})");
            }
        }

        var errorDetails = new List<(string Key, string Value)> { ("input", rawInput) };
        if (suggestions.Count > 0)
        {
            errorDetails.Add(("suggestions", string.Join(", ", suggestions)));
        }

        string entityKind = includeBuiltInFieldHints ? "field or parameter" : "parameter";
        string hint = includeBuiltInFieldHints
            ? "Use built-in field names ('name', 'category', 'type', 'level', 'boundingBox', 'location') or one of the suggested parameter ids in 'details.suggestions'."
            : "Retry using one of the exact parameter ids listed in 'details.suggestions', or inspect an element with 'get_parameters'.";

        throw new BimproxyException(
            ErrorCodes.InvalidArguments,
            $"Unknown {entityKind} name or identifier.",
            hint,
            ErrorDetails.Technical(errorDetails.ToArray()));
    }

    /// <summary>Maps a Revit <see cref="StorageType"/> to <see cref="ParameterStorageKind"/>.</summary>
    /// <param name="storageType">Revit storage type.</param>
    /// <returns>Core storage kind.</returns>
    public static ParameterStorageKind MapStorageType(StorageType storageType) => storageType switch
    {
        StorageType.String => ParameterStorageKind.Text,
        StorageType.Integer => ParameterStorageKind.WholeNumber,
        StorageType.Double => ParameterStorageKind.RealNumber,
        StorageType.ElementId => ParameterStorageKind.ElementId,
        _ => ParameterStorageKind.None,
    };

    private ResolvedQueryParameter FromBuiltIn(BuiltInParameter builtIn)
    {
        var paramId = new ElementId(builtIn);
        string displayName = _builtInCatalog.GetCurrentLabel(builtIn);
        ParameterStorageKind? storageKind = TryGetBuiltInStorageKind(builtIn);
        return new ResolvedQueryParameter(
            builtIn.ToString(),
            paramId,
            builtIn,
            SharedGuid: null,
            displayName,
            storageKind,
            KnownDataType: null);
    }

    private ParameterStorageKind? TryGetBuiltInStorageKind(BuiltInParameter builtIn)
    {
        try
        {
            ForgeTypeId paramTypeId = ParameterUtils.GetParameterTypeId(builtIn);
            if (paramTypeId is null || paramTypeId.Empty())
            {
                return null;
            }

            StorageType storageType = _doc.GetTypeOfStorage(paramTypeId);
            return storageType == StorageType.None ? null : MapStorageType(storageType);
        }
        catch (Autodesk.Revit.Exceptions.ArgumentException)
        {
            // Some legacy BuiltInParameter enum values have no ForgeTypeId or document storage type.
            return null;
        }
    }

    private static ResolvedQueryParameter FromParameterElement(ParameterElement element)
    {
        Guid? sharedGuid = element is SharedParameterElement shared ? shared.GuidValue : null;
        string canonicalId = sharedGuid is { } guid
            ? guid.ToString("D")
            : "param:" + RevitElements.ToInt64(element.Id).ToString(CultureInfo.InvariantCulture);

        Definition? definition = element.GetDefinition();
        string displayName = definition?.Name ?? element.Name ?? canonicalId;
        ForgeTypeId? dataType = definition?.GetDataType();
        ParameterStorageKind? storageKind = InferStorageKind(dataType);

        return new ResolvedQueryParameter(
            canonicalId,
            element.Id,
            BuiltInParameter.INVALID,
            sharedGuid,
            displayName,
            storageKind,
            dataType);
    }

    private static ParameterStorageKind? InferStorageKind(ForgeTypeId? dataType)
    {
        if (dataType is null || dataType.Empty())
        {
            return null;
        }

        if (dataType == SpecTypeId.String.Text
            || dataType == SpecTypeId.String.MultilineText
            || dataType == SpecTypeId.String.Url)
        {
            return ParameterStorageKind.Text;
        }

        if (dataType == SpecTypeId.Boolean.YesNo || dataType == SpecTypeId.Int.Integer)
        {
            return ParameterStorageKind.WholeNumber;
        }

        if (UnitUtils.IsMeasurableSpec(dataType))
        {
            return ParameterStorageKind.RealNumber;
        }

        if (dataType == SpecTypeId.Reference.Material
            || dataType == SpecTypeId.Reference.Image
            || dataType == SpecTypeId.Reference.LoadClassification)
        {
            return ParameterStorageKind.ElementId;
        }

        return null;
    }

    private List<ResolvedQueryParameter> GetDocumentParameters()
    {
        if (_documentParameters is not null)
        {
            return _documentParameters;
        }

        var list = new List<ResolvedQueryParameter>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        using var collector = new FilteredElementCollector(_doc);
        foreach (Element element in collector.OfClass(typeof(ParameterElement)))
        {
            if (element is not ParameterElement paramElement)
            {
                continue;
            }

            ResolvedQueryParameter resolved = FromParameterElement(paramElement);
            if (seen.Add(resolved.CanonicalId))
            {
                list.Add(resolved);
            }
        }

        _documentParameters = list;
        return list;
    }

    private NameResolver<ResolvedQueryParameter> GetDocumentParamResolver()
    {
        if (_documentParamResolver is not null)
        {
            return _documentParamResolver;
        }

        List<ResolvedQueryParameter> parameters = GetDocumentParameters();
        var entries = new List<NameEntry<ResolvedQueryParameter>>(parameters.Count);
        foreach (ResolvedQueryParameter param in parameters)
        {
            var labels = new Dictionary<string, string>(StringComparer.Ordinal);
            if (!string.IsNullOrWhiteSpace(param.DisplayName))
            {
                labels["current"] = param.DisplayName;
            }

            entries.Add(new NameEntry<ResolvedQueryParameter>(param, param.CanonicalId, labels));
        }

        _documentParamResolver = new NameResolver<ResolvedQueryParameter>(entries);
        return _documentParamResolver;
    }

    private HashSet<long>? GetFilterableCategoryParamIds()
    {
        if (_filterableLoaded)
        {
            return _filterableCategoryParamIds;
        }

        _filterableLoaded = true;
        if (_categoryScope.Count == 0)
        {
            return null;
        }

        ICollection<ElementId> categoryIds = _categoryScope.Select(c => new ElementId(c)).ToList();
        ICollection<ElementId> filterable = ParameterFilterUtilities.GetFilterableParametersInCommon(_doc, categoryIds);
        _filterableCategoryParamIds = new HashSet<long>(filterable.Select(RevitElements.ToInt64));
        return _filterableCategoryParamIds;
    }

    private static string FormatResolved(ResolvedQueryParameter parameter) =>
        string.Equals(parameter.DisplayName, parameter.CanonicalId, StringComparison.Ordinal)
            ? parameter.CanonicalId
            : $"{parameter.CanonicalId} ({parameter.DisplayName})";
}
