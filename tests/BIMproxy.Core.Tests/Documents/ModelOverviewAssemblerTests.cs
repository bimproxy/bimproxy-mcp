// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Tools.Documents;
using BIMproxy.Core.Documents;
using Microsoft.Extensions.Logging;

namespace BIMproxy.Core.Tests.Documents;

public sealed class ModelOverviewAssemblerTests
{
    [Fact]
    public void Project_overview_populates_all_blocks_and_logs_debug_durations()
    {
        var warnings = new List<(string Code, string Message)>();
        var logger = new RecordingLogger();

        ModelOverviewResult result = ModelOverviewAssembler.Build(
            CreateProjectSources(),
            (code, message) => warnings.Add((code, message)),
            logger,
            CancellationToken.None);

        warnings.Should().BeEmpty();
        result.Document.Should().NotBeNull();
        result.Coordinates.Should().NotBeNull();
        result.Levels.Should().NotBeNull();
        result.Phases.Should().NotBeNull();
        result.Worksharing.Should().NotBeNull();
        result.Links.Should().NotBeNull();
        result.ElementCounts.Should().NotBeNull();
        result.Views.Should().NotBeNull();
        result.Sheets.Should().Be(2);
        result.Rules.Should().Be(new OverviewRules(Present: false));
        result.Grids.Should().NotBeNull();
        result.Types.Should().ContainSingle();

        string[] expectedBlocks =
        [
            OverviewBlockNames.Document,
            OverviewBlockNames.Coordinates,
            OverviewBlockNames.Levels,
            OverviewBlockNames.Phases,
            OverviewBlockNames.Worksharing,
            OverviewBlockNames.Links,
            OverviewBlockNames.ElementCounts,
            OverviewBlockNames.Views,
            OverviewBlockNames.Sheets,
            OverviewBlockNames.Rules,
            OverviewBlockNames.Grids,
            OverviewBlockNames.Types,
        ];

        foreach (string block in expectedBlocks)
        {
            logger.Entries.Should().Contain(e => e.Level == LogLevel.Debug && e.Message.Contains("'" + block + "'", StringComparison.Ordinal));
        }
    }

    [Fact]
    public void Family_document_returns_only_document_levels_and_element_counts_with_warning()
    {
        var warnings = new List<(string Code, string Message)>();
        var logger = new RecordingLogger();
        var sources = CreateProjectSources(isFamily: true) with
        {
            ReadCoordinates = () => throw new InvalidOperationException("Must not read coordinates on a family."),
            ReadPhases = () => throw new InvalidOperationException("Must not read phases on a family."),
            ReadWorksharing = () => throw new InvalidOperationException("Must not read worksharing on a family."),
            ReadLinks = () => throw new InvalidOperationException("Must not read links on a family."),
            ReadViews = () => throw new InvalidOperationException("Must not read views on a family."),
            ReadSheets = () => throw new InvalidOperationException("Must not read sheets on a family."),
            ReadRules = () => throw new InvalidOperationException("Must not read rules on a family."),
            ReadGrids = () => throw new InvalidOperationException("Must not read grids on a family."),
            ReadTypes = () => throw new InvalidOperationException("Must not read types on a family."),
        };

        ModelOverviewResult result = ModelOverviewAssembler.Build(
            sources,
            (code, message) => warnings.Add((code, message)),
            logger,
            CancellationToken.None);

        result.Document.Should().NotBeNull();
        result.Document!.Kind.Should().Be(DocumentKindNames.Family);
        result.Levels.Should().NotBeNull();
        result.ElementCounts.Should().NotBeNull();
        result.Coordinates.Should().BeNull();
        result.Phases.Should().BeNull();
        result.Worksharing.Should().BeNull();
        result.Links.Should().BeNull();
        result.Views.Should().BeNull();
        result.Sheets.Should().BeNull();
        result.Rules.Should().BeNull();
        result.Grids.Should().BeNull();
        result.Types.Should().BeNull();

        warnings.Should().ContainSingle().Which.Code.Should().Be(GetModelOverviewTool.FamilyDocumentWarningCode);
    }

    [Fact]
    public void Summarize_levels_handles_empty_exact_limit_and_truncation_above_30()
    {
        OverviewLevels empty = ModelOverviewAssembler.SummarizeLevels([]);
        empty.Count.Should().Be(0);
        empty.LowestElevation.Should().BeNull();
        empty.HighestElevation.Should().BeNull();
        empty.Items.Should().BeEmpty();
        empty.Truncated.Should().BeFalse();

        OverviewLevelItem[] exactlyThirty = Enumerable.Range(0, GetModelOverviewTool.MaxLevels)
            .Select(i => new OverviewLevelItem(new ElementRef(100 + i, "u-" + i.ToString(CultureInfo.InvariantCulture)), new ModelText("L" + i.ToString(CultureInfo.InvariantCulture), false, DataClass.Technical), i * 3.0))
            .ToArray();
        OverviewLevels atLimit = ModelOverviewAssembler.SummarizeLevels(exactlyThirty);
        atLimit.Count.Should().Be(30);
        atLimit.LowestElevation.Should().Be(0.0);
        atLimit.HighestElevation.Should().Be(87.0);
        atLimit.Items.Should().HaveCount(30);
        atLimit.Truncated.Should().BeFalse();

        OverviewLevelItem[] thirtyFive = Enumerable.Range(0, 35)
            .Select(i => new OverviewLevelItem(new ElementRef(100 + i, "u-" + i.ToString(CultureInfo.InvariantCulture)), new ModelText("L" + i.ToString(CultureInfo.InvariantCulture), false, DataClass.Technical), (i - 2) * 3.5))
            .ToArray();
        OverviewLevels overLimit = ModelOverviewAssembler.SummarizeLevels(thirtyFive);
        overLimit.Count.Should().Be(35);
        overLimit.LowestElevation.Should().Be(-7.0);
        overLimit.HighestElevation.Should().Be(112.0);
        overLimit.Items.Should().HaveCount(30);
        overLimit.Items[0].Name.Value.Should().Be("L0");
        overLimit.Items[29].Name.Value.Should().Be("L29");
        overLimit.Truncated.Should().BeTrue();
    }

    [Fact]
    public void Summarize_phases_handles_empty_exact_limit_and_truncation_above_20()
    {
        OverviewPhases empty = ModelOverviewAssembler.SummarizePhases([]);
        empty.Count.Should().Be(0);
        empty.Items.Should().BeEmpty();
        empty.Truncated.Should().BeFalse();

        ModelText[] exactlyTwenty = Enumerable.Range(1, GetModelOverviewTool.MaxPhases)
            .Select(i => new ModelText("Phase " + i.ToString(CultureInfo.InvariantCulture), false, DataClass.Technical))
            .ToArray();
        OverviewPhases atLimit = ModelOverviewAssembler.SummarizePhases(exactlyTwenty);
        atLimit.Count.Should().Be(20);
        atLimit.Items.Should().HaveCount(20);
        atLimit.Truncated.Should().BeFalse();

        ModelText[] twentyFive = Enumerable.Range(1, 25)
            .Select(i => new ModelText("Phase " + i.ToString(CultureInfo.InvariantCulture), false, DataClass.Technical))
            .ToArray();
        OverviewPhases overLimit = ModelOverviewAssembler.SummarizePhases(twentyFive);
        overLimit.Count.Should().Be(25);
        overLimit.Items.Should().HaveCount(20);
        overLimit.Items[0].Value.Should().Be("Phase 1");
        overLimit.Items[19].Value.Should().Be("Phase 20");
        overLimit.Truncated.Should().BeTrue();
    }

    [Fact]
    public void Summarize_views_counts_every_bucket_and_omits_zero_other()
    {
        OverviewViews standard = ModelOverviewAssembler.SummarizeViews(
        [
            OverviewViewKind.Plans,
            OverviewViewKind.Plans,
            OverviewViewKind.Sections,
            OverviewViewKind.Elevations,
            OverviewViewKind.ThreeD,
            OverviewViewKind.Schedules,
            OverviewViewKind.Drafting,
            OverviewViewKind.Legends,
        ]);

        standard.Total.Should().Be(8);
        standard.Plans.Should().Be(2);
        standard.Sections.Should().Be(1);
        standard.Elevations.Should().Be(1);
        standard.ThreeD.Should().Be(1);
        standard.Schedules.Should().Be(1);
        standard.Drafting.Should().Be(1);
        standard.Legends.Should().Be(1);
        standard.Other.Should().BeNull();

        OverviewViews withOther = ModelOverviewAssembler.SummarizeViews([OverviewViewKind.Plans, OverviewViewKind.Other, OverviewViewKind.Other]);
        withOther.Total.Should().Be(3);
        withOther.Plans.Should().Be(1);
        withOther.Other.Should().Be(2);
    }

    [Fact]
    public void Failing_blocks_are_omitted_with_overview_block_failed_warnings_without_failing_the_call()
    {
        var warnings = new List<(string Code, string Message)>();
        var logger = new RecordingLogger();
        var sources = CreateProjectSources() with
        {
            ReadCoordinates = () => throw new InvalidOperationException("Sensitive secret detail should never leak to warning"),
            ReadSheets = () => throw new InvalidOperationException("Sheet collector error"),
        };

        ModelOverviewResult result = ModelOverviewAssembler.Build(
            sources,
            (code, message) => warnings.Add((code, message)),
            logger,
            CancellationToken.None);

        result.Coordinates.Should().BeNull();
        result.Sheets.Should().BeNull();
        result.Document.Should().NotBeNull();
        result.Levels.Should().NotBeNull();
        result.Phases.Should().NotBeNull();
        result.Worksharing.Should().NotBeNull();
        result.Links.Should().NotBeNull();
        result.ElementCounts.Should().NotBeNull();
        result.Views.Should().NotBeNull();
        result.Rules.Should().NotBeNull();

        warnings.Should().HaveCount(2);
        warnings[0].Code.Should().Be(GetModelOverviewTool.BlockFailedWarningCode);
        warnings[0].Message.Should().Contain(OverviewBlockNames.Coordinates).And.NotContain("Sensitive secret");
        warnings[1].Code.Should().Be(GetModelOverviewTool.BlockFailedWarningCode);
        warnings[1].Message.Should().Contain(OverviewBlockNames.Sheets).And.NotContain("Sheet collector error");

        logger.Entries.Should().Contain(e => e.Level == LogLevel.Warning && e.Message.Contains(OverviewBlockNames.Coordinates, StringComparison.Ordinal));
        logger.Entries.Should().Contain(e => e.Level == LogLevel.Warning && e.Message.Contains(OverviewBlockNames.Sheets, StringComparison.Ordinal));
    }

    [Fact]
    public void Failing_grids_and_types_blocks_are_omitted_with_a_warning_and_the_rest_is_intact()
    {
        var warnings = new List<(string Code, string Message)>();
        var sources = CreateProjectSources() with
        {
            ReadGrids = () => throw new InvalidOperationException("grid detail"),
            ReadTypes = () => throw new InvalidOperationException("type detail"),
        };

        ModelOverviewResult result = ModelOverviewAssembler.Build(
            sources,
            (code, message) => warnings.Add((code, message)),
            new RecordingLogger(),
            CancellationToken.None);

        result.Grids.Should().BeNull();
        result.Types.Should().BeNull();
        result.Levels.Should().NotBeNull();
        result.ElementCounts.Should().NotBeNull();
        warnings.Should().HaveCount(2).And.OnlyContain(w => w.Code == GetModelOverviewTool.BlockFailedWarningCode);
        warnings[0].Message.Should().Contain(OverviewBlockNames.Grids).And.NotContain("grid detail");
        warnings[1].Message.Should().Contain(OverviewBlockNames.Types).And.NotContain("type detail");
    }

    [Fact]
    public void Natural_name_order_puts_letters_before_numbers_and_compares_numbers_by_value()
    {
        string[] names = ["10", "2", "B", "1", "A", "A2", "A10", "a1", "01"];

        string[] sorted = names.OrderBy(n => n, NaturalNameComparer.Instance).ThenBy(n => n, StringComparer.Ordinal).ToArray();

        sorted.Should().Equal("A", "a1", "A2", "A10", "B", "01", "1", "2", "10");
    }

    [Fact]
    public void Summarize_grids_sorts_naturally_and_cuts_at_40_with_truncated()
    {
        OverviewGridItem[] fortyFive = Enumerable.Range(1, 45).Select(i => Grid(i.ToString(CultureInfo.InvariantCulture), i)).Reverse().ToArray();

        OverviewGrids cut = ModelOverviewAssembler.SummarizeGrids(fortyFive);

        cut.Count.Should().Be(45);
        cut.Truncated.Should().BeTrue();
        cut.Items.Should().HaveCount(40);
        cut.Items.Select(g => g.Name.Value).Should().Equal(Enumerable.Range(1, 40).Select(i => i.ToString(CultureInfo.InvariantCulture)));

        OverviewGrids exact = ModelOverviewAssembler.SummarizeGrids(fortyFive.Take(40).ToArray());
        exact.Truncated.Should().BeFalse();
        exact.Items.Should().HaveCount(40);

        OverviewGrids empty = ModelOverviewAssembler.SummarizeGrids([]);
        empty.Count.Should().Be(0);
        empty.Items.Should().BeEmpty();
        empty.Truncated.Should().BeFalse();
    }

    [Fact]
    public void Summarize_types_keeps_the_five_largest_breaks_ties_by_name_and_flags_truncation()
    {
        OverviewTypeItem[] six =
        [
            Type(1, "Zeta", 5),
            Type(2, "Alpha", 5),
            Type(3, "Big", 20),
            Type(4, "Small", 1),
            Type(5, "Mid", 9),
            Type(6, "Low", 2),
        ];
        CategoryRef doors = new("OST_Doors", new ModelText("Doors", false, DataClass.Technical));

        IReadOnlyList<OverviewTypeGroup> groups = ModelOverviewAssembler.SummarizeTypes(
            [(WallsRef, six), (doors, []), (doors, [Type(7, "Door", 2)])]);

        groups.Should().HaveCount(2, "a category without type in use has no entry");
        groups[0].Items.Select(t => t.Name.Value).Should().Equal("Big", "Mid", "Alpha", "Zeta", "Low");
        groups[0].Truncated.Should().BeTrue();
        groups[1].Items.Should().ContainSingle();
        groups[1].Truncated.Should().BeNull();

        ModelOverviewAssembler.SummarizeTypes([(WallsRef, six.Take(5).ToArray())])[0].Truncated.Should().BeNull();
    }

    [Fact]
    public void Cancellation_propagates_instead_of_being_swallowed_as_block_failure()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Action act = () => ModelOverviewAssembler.Build(
            CreateProjectSources(),
            (_, _) => { },
            new RecordingLogger(),
            cts.Token);

        act.Should().Throw<OperationCanceledException>();
    }

    private static OverviewSources CreateProjectSources(bool isFamily = false) => new(
        IsFamilyDocument: isFamily,
        ReadDocument: () => new OverviewDocument(
            isFamily ? DocumentKindNames.Family : DocumentKindNames.Project,
            "2027",
            IsWorkshared: false,
            IsModified: false,
            new DocumentLengthUnit("autodesk.unit.unit:millimeters-1.0.1", "mm")),
        ReadCoordinates: () => new DocumentCoordinates(
            new DocumentPoint(0, 0, 0),
            new DocumentPoint(0, 0, 0),
            0,
            SharedCoordinatesAcquired: false),
        ReadLevels: () => [new OverviewLevelItem(new ElementRef(311, "u-311"), new ModelText("L00", false, DataClass.Technical), 0)],
        ReadPhases: () => [new ModelText("New Construction", false, DataClass.Technical)],
        ReadWorksharing: () => new OverviewWorksharing(OverviewWorksharingStatus.NotWorkshared),
        ReadLinks: () => new OverviewLinks(new OverviewRevitLinkCounts(0, 0), 0),
        ReadElementCounts: () => [new OverviewCategoryCount(new CategoryRef("OST_Walls", new ModelText("Walls", false, DataClass.Technical)), 3)],
        ReadViews: () => new OverviewViews(4, 2, 0, 1, 1, 0, 0, 0),
        ReadSheets: () => 2,
        ReadRules: () => new OverviewRules(Present: false),
        ReadGrids: () => [Grid("A", 1), Grid("B", 2)],
        ReadTypes: () => [(WallsRef, [Type(900, "Generic - 200mm", 3)])]);

    private static readonly CategoryRef WallsRef = new("OST_Walls", new ModelText("Walls", false, DataClass.Technical));

    private static OverviewGridItem Grid(string name, long id, bool curved = false) => new(
        new ElementRef(id, "g-" + id.ToString(CultureInfo.InvariantCulture)),
        new ModelText(name, false, DataClass.Technical),
        curved ? null : [0.0, id],
        curved ? null : [10.0, id],
        curved ? true : null);

    private static OverviewTypeItem Type(long id, string name, int count) =>
        new(id, new ModelText(name, false, DataClass.Technical), count);

    private sealed class RecordingLogger : ILogger
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception)));
    }
}
