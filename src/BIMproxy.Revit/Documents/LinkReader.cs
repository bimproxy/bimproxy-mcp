// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using Autodesk.Revit.DB;
using BIMproxy.Contracts.Tools.Documents;

namespace BIMproxy.Revit.Documents;

/// <summary>
/// Shared reader for Revit links (<see cref="RevitLinkInstance"/>) and CAD links/imports (<see cref="ImportInstance"/>),
/// used by <c>list_links</c> and <c>get_model_overview</c>. Main thread only.
/// </summary>
internal static class LinkReader
{
    /// <summary>Collects all Revit link instances with their resolved link type and load status.</summary>
    /// <param name="document">The project document.</param>
    /// <returns>Revit link instances with optional <see cref="RevitLinkType"/> and <see cref="LinkedFileStatus"/>.</returns>
    public static List<(RevitLinkInstance Instance, RevitLinkType? LinkType, LinkedFileStatus Status)> ReadRevitLinks(Document document)
    {
        if (document is null)
        {
            throw new ArgumentNullException(nameof(document));
        }

        var results = new List<(RevitLinkInstance, RevitLinkType?, LinkedFileStatus)>();
        using var collector = new FilteredElementCollector(document);
        foreach (Element element in collector.OfClass(typeof(RevitLinkInstance)).WhereElementIsNotElementType())
        {
            if (element is not RevitLinkInstance revitLink)
            {
                continue;
            }

            ElementId typeId = revitLink.GetTypeId();
            RevitLinkType? linkType = typeId != ElementId.InvalidElementId
                ? document.GetElement(typeId) as RevitLinkType
                : null;
            results.Add((revitLink, linkType, GetLinkStatus(linkType)));
        }

        return results;
    }

    /// <summary>Collects all CAD link/import instances.</summary>
    /// <param name="document">The project document.</param>
    /// <returns>CAD link/import instances.</returns>
    public static List<ImportInstance> ReadCadLinks(Document document)
    {
        if (document is null)
        {
            throw new ArgumentNullException(nameof(document));
        }

        var results = new List<ImportInstance>();
        using var collector = new FilteredElementCollector(document);
        foreach (Element element in collector.OfClass(typeof(ImportInstance)).WhereElementIsNotElementType())
        {
            if (element is ImportInstance cadLink)
            {
                results.Add(cadLink);
            }
        }

        return results;
    }

    /// <summary>Counts Revit links (loaded vs not loaded) and CAD links/imports for <c>get_model_overview</c>.</summary>
    /// <param name="document">The project document.</param>
    /// <returns>Link counts summary.</returns>
    public static OverviewLinks ReadCounts(Document document)
    {
        if (document is null)
        {
            throw new ArgumentNullException(nameof(document));
        }

        int loaded = 0;
        int notLoaded = 0;
        foreach ((RevitLinkInstance _, RevitLinkType? _, LinkedFileStatus status) in ReadRevitLinks(document))
        {
            if (status == LinkedFileStatus.Loaded)
            {
                loaded++;
            }
            else
            {
                notLoaded++;
            }
        }

        using var cadCollector = new FilteredElementCollector(document);
        int cadCount = cadCollector.OfClass(typeof(ImportInstance)).WhereElementIsNotElementType().GetElementCount();

        return new OverviewLinks(new OverviewRevitLinkCounts(loaded, notLoaded), cadCount);
    }

    /// <summary>Returns the <see cref="LinkedFileStatus"/> of a Revit link type, or <c>LinkedFileStatus.Invalid</c> when null.</summary>
    /// <param name="linkType">The link type, or null.</param>
    /// <returns>The link status.</returns>
    public static LinkedFileStatus GetLinkStatus(RevitLinkType? linkType) =>
        linkType is not null ? linkType.GetLinkedFileStatus() : LinkedFileStatus.Invalid;

    /// <summary>Formats a <see cref="LinkedFileStatus"/> as a camelCase string (e.g. <c>loaded</c>, <c>notFound</c>).</summary>
    /// <param name="status">The Revit link status.</param>
    /// <returns>CamelCase status string.</returns>
    public static string FormatLoadState(LinkedFileStatus status)
    {
        string name = status.ToString();
        if (string.IsNullOrEmpty(name))
        {
            return "invalid";
        }

        return char.ToLowerInvariant(name[0]) + name.Substring(1);
    }
}
