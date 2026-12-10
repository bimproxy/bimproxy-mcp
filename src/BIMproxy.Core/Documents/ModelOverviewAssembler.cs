// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Tools.Documents;
using Microsoft.Extensions.Logging;

namespace BIMproxy.Core.Documents;

/// <summary>Stable block names reported in <c>overview_block_failed</c> warnings and Debug duration logs.</summary>
public static class OverviewBlockNames
{
    /// <summary>Document metadata block.</summary>
    public const string Document = "document";

    /// <summary>Project coordinates block.</summary>
    public const string Coordinates = "coordinates";

    /// <summary>Levels summary block.</summary>
    public const string Levels = "levels";

    /// <summary>Grids summary block.</summary>
    public const string Grids = "grids";

    /// <summary>Types in use block.</summary>
    public const string Types = "types";

    /// <summary>Phases summary block.</summary>
    public const string Phases = "phases";

    /// <summary>Worksharing summary block.</summary>
    public const string Worksharing = "worksharing";

    /// <summary>Links summary block.</summary>
    public const string Links = "links";

    /// <summary>Main category element counts block.</summary>
    public const string ElementCounts = "elementCounts";

    /// <summary>Views count-by-kind block.</summary>
    public const string Views = "views";

    /// <summary>Sheets count block.</summary>
    public const string Sheets = "sheets";

    /// <summary>Project rules presence block.</summary>
    public const string Rules = "rules";
}

/// <summary>View kind buckets summarized by <c>get_model_overview</c>.</summary>
public enum OverviewViewKind
{
    /// <summary>Floor, ceiling, area, and engineering plan views.</summary>
    Plans,

    /// <summary>Section views.</summary>
    Sections,

    /// <summary>Elevation views.</summary>
    Elevations,

    /// <summary>3D views.</summary>
    ThreeD,

    /// <summary>Schedule views (regular, column, panel).</summary>
    Schedules,

    /// <summary>Drafting views.</summary>
    Drafting,

    /// <summary>Legend views.</summary>
    Legends,

    /// <summary>Other non-template, non-sheet, non-internal views (e.g. detail, rendering, walkthrough, report).</summary>
    Other,
}

/// <summary>Delegates supplying raw blocks to <see cref="ModelOverviewAssembler"/>.</summary>
/// <param name="IsFamilyDocument">True when the targeted document is a family document.</param>
/// <param name="ReadDocument">Reads the <c>document</c> block.</param>
/// <param name="ReadCoordinates">Reads the <c>coordinates</c> block (projects only).</param>
/// <param name="ReadLevels">Reads all levels sorted by elevation ascending then element id ascending.</param>
/// <param name="ReadPhases">Reads all phase names in chronological sequence order (projects only).</param>
/// <param name="ReadWorksharing">Reads the <c>worksharing</c> block (projects only).</param>
/// <param name="ReadLinks">Reads the <c>links</c> block (projects only).</param>
/// <param name="ReadElementCounts">Reads non-zero instance counts of the main categories.</param>
/// <param name="ReadViews">Reads the <c>views</c> block (projects only).</param>
/// <param name="ReadSheets">Reads the <c>sheets</c> count (projects only).</param>
/// <param name="ReadRules">Reads the <c>rules</c> block (projects only).</param>
/// <param name="ReadGrids">Reads every grid (projects only); sorting and truncation are done by the assembler.</param>
/// <param name="ReadTypes">Reads, per drawing category with instances, all types in use with their counts (projects only); ranking and truncation are done by the assembler.</param>
public sealed record OverviewSources(
    bool IsFamilyDocument,
    Func<OverviewDocument> ReadDocument,
    Func<DocumentCoordinates> ReadCoordinates,
    Func<IReadOnlyList<OverviewLevelItem>> ReadLevels,
    Func<IReadOnlyList<ModelText>> ReadPhases,
    Func<OverviewWorksharing> ReadWorksharing,
    Func<OverviewLinks> ReadLinks,
    Func<IReadOnlyList<OverviewCategoryCount>> ReadElementCounts,
    Func<OverviewViews> ReadViews,
    Func<int> ReadSheets,
    Func<OverviewRules> ReadRules,
    Func<IReadOnlyList<OverviewGridItem>> ReadGrids,
    Func<IReadOnlyList<(CategoryRef Category, IReadOnlyList<OverviewTypeItem> Types)>> ReadTypes);

/// <summary>
/// Pure, Revit-independent assembly of <see cref="ModelOverviewResult"/>: family-document filtering,
/// level/phase truncation, view-kind aggregation, per-block timing at Debug level, and fault isolation
/// (<c>overview_block_failed</c> warning instead of failing the call).
/// </summary>
public static partial class ModelOverviewAssembler
{
    /// <summary>Assembles a <see cref="ModelOverviewResult"/> from the supplied block readers.</summary>
    /// <param name="sources">Block readers for the targeted document.</param>
    /// <param name="warn">Warning sink <c>(code, message)</c>.</param>
    /// <param name="logger">Logger receiving per-block Debug durations and failure warnings.</param>
    /// <param name="cancellationToken">Cancellation token observed between blocks.</param>
    /// <returns>The assembled overview result.</returns>
    public static ModelOverviewResult Build(
        OverviewSources sources,
        Action<string, string> warn,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        if (sources is null)
        {
            throw new ArgumentNullException(nameof(sources));
        }

        if (warn is null)
        {
            throw new ArgumentNullException(nameof(warn));
        }

        if (logger is null)
        {
            throw new ArgumentNullException(nameof(logger));
        }

        if (sources.IsFamilyDocument)
        {
            warn(
                GetModelOverviewTool.FamilyDocumentWarningCode,
                "This is a family document: only document, levels and elementCounts are returned.");
        }

        OverviewDocument? document = RunBlock(OverviewBlockNames.Document, sources.ReadDocument, warn, logger, cancellationToken);
        DocumentCoordinates? coordinates = sources.IsFamilyDocument
            ? null
            : RunBlock(OverviewBlockNames.Coordinates, sources.ReadCoordinates, warn, logger, cancellationToken);
        OverviewLevels? levels = RunBlock(
            OverviewBlockNames.Levels,
            () => SummarizeLevels(sources.ReadLevels()),
            warn,
            logger,
            cancellationToken);
        OverviewPhases? phases = sources.IsFamilyDocument
            ? null
            : RunBlock(
                OverviewBlockNames.Phases,
                () => SummarizePhases(sources.ReadPhases()),
                warn,
                logger,
                cancellationToken);
        OverviewWorksharing? worksharing = sources.IsFamilyDocument
            ? null
            : RunBlock(OverviewBlockNames.Worksharing, sources.ReadWorksharing, warn, logger, cancellationToken);
        OverviewLinks? links = sources.IsFamilyDocument
            ? null
            : RunBlock(OverviewBlockNames.Links, sources.ReadLinks, warn, logger, cancellationToken);
        IReadOnlyList<OverviewCategoryCount>? elementCounts = RunBlock(
            OverviewBlockNames.ElementCounts,
            sources.ReadElementCounts,
            warn,
            logger,
            cancellationToken);
        OverviewViews? views = sources.IsFamilyDocument
            ? null
            : RunBlock(OverviewBlockNames.Views, sources.ReadViews, warn, logger, cancellationToken);
        int? sheets = sources.IsFamilyDocument
            ? null
            : RunValueBlock(OverviewBlockNames.Sheets, sources.ReadSheets, warn, logger, cancellationToken);
        OverviewRules? rules = sources.IsFamilyDocument
            ? null
            : RunBlock(OverviewBlockNames.Rules, sources.ReadRules, warn, logger, cancellationToken);
        OverviewGrids? grids = sources.IsFamilyDocument
            ? null
            : RunBlock(
                OverviewBlockNames.Grids,
                () => SummarizeGrids(sources.ReadGrids()),
                warn,
                logger,
                cancellationToken);
        IReadOnlyList<OverviewTypeGroup>? types = sources.IsFamilyDocument
            ? null
            : RunBlock(
                OverviewBlockNames.Types,
                () => SummarizeTypes(sources.ReadTypes()),
                warn,
                logger,
                cancellationToken);

        return new ModelOverviewResult(
            document,
            coordinates,
            levels,
            phases,
            worksharing,
            links,
            elementCounts,
            views,
            sheets,
            rules,
            grids,
            types);
    }

    /// <summary>Summarizes grids sorted by name in natural order, truncating beyond <paramref name="maxItems"/>.</summary>
    /// <param name="grids">All grids, in any order.</param>
    /// <param name="maxItems">Maximum number of inline items (defaults to <see cref="GetModelOverviewTool.MaxGrids"/>).</param>
    /// <returns>The grids summary block.</returns>
    public static OverviewGrids SummarizeGrids(
        IReadOnlyList<OverviewGridItem> grids,
        int maxItems = GetModelOverviewTool.MaxGrids)
    {
        if (grids is null)
        {
            throw new ArgumentNullException(nameof(grids));
        }

        if (maxItems < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxItems));
        }

        OverviewGridItem[] sorted = grids
            .OrderBy(g => g.Name.Value, NaturalNameComparer.Instance)
            .ThenBy(g => g.Name.Value, StringComparer.Ordinal)
            .ThenBy(g => g.Element.Id)
            .ToArray();
        bool truncated = sorted.Length > maxItems;
        return new OverviewGrids(sorted.Length, truncated ? sorted.Take(maxItems).ToArray() : sorted, truncated);
    }

    /// <summary>
    /// Keeps, per category, the types with the most instances (ties broken by name then id), and drops categories
    /// without any type in use.
    /// </summary>
    /// <param name="groups">Per category, every type in use with its instance count.</param>
    /// <param name="maxItems">Maximum types per category (defaults to <see cref="GetModelOverviewTool.MaxTypesPerCategory"/>).</param>
    /// <returns>One entry per category that has instances, in input order.</returns>
    public static IReadOnlyList<OverviewTypeGroup> SummarizeTypes(
        IReadOnlyList<(CategoryRef Category, IReadOnlyList<OverviewTypeItem> Types)> groups,
        int maxItems = GetModelOverviewTool.MaxTypesPerCategory)
    {
        if (groups is null)
        {
            throw new ArgumentNullException(nameof(groups));
        }

        if (maxItems < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxItems));
        }

        var result = new List<OverviewTypeGroup>(groups.Count);
        foreach ((CategoryRef category, IReadOnlyList<OverviewTypeItem> types) in groups)
        {
            if (types.Count == 0)
            {
                continue;
            }

            OverviewTypeItem[] ranked = types
                .OrderByDescending(t => t.Count)
                .ThenBy(t => t.Name.Value, StringComparer.Ordinal)
                .ThenBy(t => t.Id)
                .Take(maxItems)
                .ToArray();
            result.Add(new OverviewTypeGroup(category, ranked, types.Count > maxItems ? true : null));
        }

        return result;
    }

    /// <summary>Summarizes levels sorted by elevation ascending, truncating beyond <paramref name="maxItems"/>.</summary>
    /// <param name="sortedLevels">Levels sorted by elevation ascending then element id ascending.</param>
    /// <param name="maxItems">Maximum number of inline items (defaults to <see cref="GetModelOverviewTool.MaxLevels"/>).</param>
    /// <returns>The levels summary block.</returns>
    public static OverviewLevels SummarizeLevels(
        IReadOnlyList<OverviewLevelItem> sortedLevels,
        int maxItems = GetModelOverviewTool.MaxLevels)
    {
        if (sortedLevels is null)
        {
            throw new ArgumentNullException(nameof(sortedLevels));
        }

        if (maxItems < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxItems));
        }

        int count = sortedLevels.Count;
        if (count == 0)
        {
            return new OverviewLevels(0, null, null, [], false);
        }

        double lowest = sortedLevels[0].Elevation;
        double highest = sortedLevels[count - 1].Elevation;
        bool truncated = count > maxItems;
        IReadOnlyList<OverviewLevelItem> items = truncated
            ? sortedLevels.Take(maxItems).ToArray()
            : sortedLevels;

        return new OverviewLevels(count, lowest, highest, items, truncated);
    }

    /// <summary>Summarizes phase names in sequence order, truncating beyond <paramref name="maxItems"/>.</summary>
    /// <param name="orderedPhaseNames">Phase names in chronological sequence order.</param>
    /// <param name="maxItems">Maximum number of inline items (defaults to <see cref="GetModelOverviewTool.MaxPhases"/>).</param>
    /// <returns>The phases summary block.</returns>
    public static OverviewPhases SummarizePhases(
        IReadOnlyList<ModelText> orderedPhaseNames,
        int maxItems = GetModelOverviewTool.MaxPhases)
    {
        if (orderedPhaseNames is null)
        {
            throw new ArgumentNullException(nameof(orderedPhaseNames));
        }

        if (maxItems < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxItems));
        }

        int count = orderedPhaseNames.Count;
        bool truncated = count > maxItems;
        IReadOnlyList<ModelText> items = truncated
            ? orderedPhaseNames.Take(maxItems).ToArray()
            : orderedPhaseNames;

        return new OverviewPhases(count, items, truncated);
    }

    /// <summary>Aggregates view kinds into an <see cref="OverviewViews"/> summary.</summary>
    /// <param name="kinds">Sequence of classified non-template view kinds.</param>
    /// <returns>The aggregated view counts.</returns>
    public static OverviewViews SummarizeViews(IEnumerable<OverviewViewKind> kinds)
    {
        if (kinds is null)
        {
            throw new ArgumentNullException(nameof(kinds));
        }

        int plans = 0;
        int sections = 0;
        int elevations = 0;
        int threeD = 0;
        int schedules = 0;
        int drafting = 0;
        int legends = 0;
        int other = 0;

        foreach (OverviewViewKind kind in kinds)
        {
            switch (kind)
            {
                case OverviewViewKind.Plans:
                    plans++;
                    break;
                case OverviewViewKind.Sections:
                    sections++;
                    break;
                case OverviewViewKind.Elevations:
                    elevations++;
                    break;
                case OverviewViewKind.ThreeD:
                    threeD++;
                    break;
                case OverviewViewKind.Schedules:
                    schedules++;
                    break;
                case OverviewViewKind.Drafting:
                    drafting++;
                    break;
                case OverviewViewKind.Legends:
                    legends++;
                    break;
                default:
                    other++;
                    break;
            }
        }

        int total = plans + sections + elevations + threeD + schedules + drafting + legends + other;
        return new OverviewViews(
            total,
            plans,
            sections,
            elevations,
            threeD,
            schedules,
            drafting,
            legends,
            other > 0 ? other : null);
    }

    private static T? RunBlock<T>(
        string blockName,
        Func<T> read,
        Action<string, string> warn,
        ILogger logger,
        CancellationToken cancellationToken)
        where T : class
    {
        cancellationToken.ThrowIfCancellationRequested();
        var clock = Stopwatch.StartNew();
        try
        {
            T result = read();
            clock.Stop();
            LogBlockDuration(logger, blockName, clock.Elapsed.TotalMilliseconds, "ok");
            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
#pragma warning disable CA1031 // Individual overview blocks are fault-isolated: failure omits the block with a structured warning instead of failing the whole overview call.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            clock.Stop();
            LogBlockDuration(logger, blockName, clock.Elapsed.TotalMilliseconds, "failed");
            LogBlockFailure(logger, ex, blockName);
            warn(
                GetModelOverviewTool.BlockFailedWarningCode,
                "Overview block '" + blockName + "' could not be read and was omitted.");
            return null;
        }
    }

    private static T? RunValueBlock<T>(
        string blockName,
        Func<T> read,
        Action<string, string> warn,
        ILogger logger,
        CancellationToken cancellationToken)
        where T : struct
    {
        cancellationToken.ThrowIfCancellationRequested();
        var clock = Stopwatch.StartNew();
        try
        {
            T result = read();
            clock.Stop();
            LogBlockDuration(logger, blockName, clock.Elapsed.TotalMilliseconds, "ok");
            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
#pragma warning disable CA1031 // Individual overview blocks are fault-isolated: failure omits the block with a structured warning instead of failing the whole overview call.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            clock.Stop();
            LogBlockDuration(logger, blockName, clock.Elapsed.TotalMilliseconds, "failed");
            LogBlockFailure(logger, ex, blockName);
            warn(
                GetModelOverviewTool.BlockFailedWarningCode,
                "Overview block '" + blockName + "' could not be read and was omitted.");
            return null;
        }
    }

    [LoggerMessage(EventId = 3101, Level = LogLevel.Debug, Message = "Overview block '{Block}' finished in {DurationMs:F2} ms ({Status}).")]
    private static partial void LogBlockDuration(ILogger logger, string block, double durationMs, string status);

    [LoggerMessage(EventId = 3102, Level = LogLevel.Warning, Message = "Overview block '{Block}' failed and was omitted.")]
    private static partial void LogBlockFailure(ILogger logger, Exception exception, string block);
}
