// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BIMproxy.Core.Presentation;
using BIMproxy.Core.Privacy;
using BIMproxy.Core.Reports;

namespace BIMproxy.Core.Tests.Reports;

public sealed class ReportsPageModelTests
{
    private const string Project = "0123456789abcdef";

    private sealed class Tables : IAliasTableProvider
    {
        public AliasTable Table { get; } = new();

        public AliasTable GetTable(string projectKey) => Table;

        public void Purge(string projectKey)
        {
        }

        public void Flush()
        {
        }
    }

    private sealed class Runner : IReportLinkRunner
    {
        public HashSet<long> Existing { get; } = [];

        public bool Open { get; set; } = true;

        public ReportLinkResult Result { get; set; } = ReportLinkResult.Shown;

        public List<IReadOnlyList<long>> Shown { get; } = [];

        public Task<ReportLinkResult> ShowAsync(string projectKey, IReadOnlyList<long> elementIds, CancellationToken cancellationToken)
        {
            Shown.Add(elementIds);
            return Task.FromResult(Result);
        }

        public Task<ReportElementsState> CheckAsync(string projectKey, IReadOnlyList<long> elementIds, CancellationToken cancellationToken) =>
            Task.FromResult(new ReportElementsState(Open, elementIds.Where(id => !Existing.Contains(id)).ToList()));
    }

    private static (ReportsPageModel Model, ReportStore Store, Runner Runner, Tables Tables) Create()
    {
        var store = new ReportStore(null, 0);
        var runner = new Runner();
        var tables = new Tables();
        return (new ReportsPageModel(store, runner, tables), store, runner, tables);
    }

    [Fact]
    public void Real_names_are_restored_on_screen_and_the_stored_text_is_untouched()
    {
        (ReportsPageModel model, ReportStore store, _, Tables tables) = Create();
        string alias = tables.Table.GetOrAdd("Villa Marguerite", "PROJECT");
        _ = store.Put(Project, "t", "Report on " + alias, ReportOutcome.Completed, alias + " done", "## " + alias + "\n- see [wall of " + alias + "](element:5)");

        model.Rows.Single().Title.Should().Be("Report on Villa Marguerite");
        model.Rows.Single().Summary.Should().Be("Villa Marguerite done");
        ReportDisplay.PlainText(model.Detail!.Document).Should().Contain("Villa Marguerite").And.NotContain(alias);
        store.List().Single().Body.Should().Contain(alias).And.NotContain("Villa");
        store.List().Single().Title.Should().Contain(alias);
    }

    [Fact]
    public void An_unknown_alias_and_an_escaped_alias_are_shown_as_written()
    {
        (_, _, _, Tables tables) = Create();
        _ = tables.Table.GetOrAdd("Real", "PROJECT");

        ReportDisplay.RestoreAliases("PROJECT_99 and \\PROJECT_1 and PROJECT_1", tables.Table).Should().Be("PROJECT_99 and PROJECT_1 and Real");
    }

    [Fact]
    public async Task The_newest_report_opens_first_and_deleted_elements_are_found()
    {
        (ReportsPageModel model, ReportStore store, Runner runner, _) = Create();
        runner.Existing.Add(1);
        _ = store.Put(Project, "t", "T", ReportOutcome.Completed, "s", "[a](element:1) [b](element:2)");
        await model.SelectAsync(model.Rows[0].Id, TestContext.Current.CancellationToken);

        model.Detail!.MissingIds.Should().Equal(2);
        model.Detail.DocumentOpen.Should().BeTrue();
    }

    [Fact]
    public async Task A_model_that_is_not_open_is_said_so_and_nothing_is_struck_through()
    {
        (ReportsPageModel model, ReportStore store, Runner runner, _) = Create();
        runner.Open = false;
        _ = store.Put(Project, "t", "T", ReportOutcome.Completed, "s", "[a](element:1)");
        await model.SelectAsync(model.Rows[0].Id, TestContext.Current.CancellationToken);

        model.Detail!.DocumentOpen.Should().BeFalse();
        model.Detail.MissingIds.Should().NotBeNull();
    }

    [Theory]
    [InlineData(ReportLinkResult.Shown, ReportPageNotice.None)]
    [InlineData(ReportLinkResult.DocumentNotActive, ReportPageNotice.DocumentNotActive)]
    [InlineData(ReportLinkResult.NothingToShow, ReportPageNotice.ElementsMissing)]
    [InlineData(ReportLinkResult.NotShown, ReportPageNotice.NotShown)]
    public async Task A_click_goes_to_the_runner_with_the_ids_of_the_link(ReportLinkResult result, ReportPageNotice notice)
    {
        (ReportsPageModel model, ReportStore store, Runner runner, _) = Create();
        runner.Result = result;
        _ = store.Put(Project, "t", "T", ReportOutcome.Completed, "s", "[a](element:1,2)");

        await model.ShowAsync([1, 2], TestContext.Current.CancellationToken);

        runner.Shown.Should().ContainSingle().Which.Should().Equal(1, 2);
        model.Notice.Should().Be(notice);
    }

    [Fact]
    public async Task A_click_checks_the_elements_again()
    {
        (ReportsPageModel model, ReportStore store, Runner runner, _) = Create();
        runner.Existing.UnionWith([1, 2]);
        _ = store.Put(Project, "t", "T", ReportOutcome.Completed, "s", "[a](element:1) [b](element:2)");
        await model.SelectAsync(model.Rows[0].Id, TestContext.Current.CancellationToken);
        model.Detail!.MissingIds.Should().BeEmpty();

        _ = runner.Existing.Remove(2);
        await model.ShowAsync([1], TestContext.Current.CancellationToken);

        model.Detail!.MissingIds.Should().Equal(2);
    }

    [Fact]
    public void A_replaced_report_updates_the_open_one_and_the_list_is_newest_first()
    {
        (ReportsPageModel model, ReportStore store, _, _) = Create();
        int changed = 0;
        model.Changed += (_, _) => changed++;
        _ = store.Put(Project, "a", "First", ReportOutcome.Completed, "s", "one");
        _ = store.Put(Project, "b", "Second", ReportOutcome.Failed, "s", "two");
        _ = store.Put(Project, "a", "First again", ReportOutcome.Completed, "s", "three");

        model.Rows.Select(r => r.Title).Should().Equal("First again", "Second");
        ReportDisplay.PlainText(model.Detail!.Document).Should().Be("three");
        changed.Should().BeGreaterThanOrEqualTo(3);
    }

    [Fact]
    public async Task With_no_report_there_is_nothing_open()
    {
        (ReportsPageModel model, _, Runner runner, _) = Create();

        await model.ShowAsync([1], TestContext.Current.CancellationToken);

        model.Rows.Should().BeEmpty();
        model.Detail.Should().BeNull();
        runner.Shown.Should().BeEmpty();
    }

    [Fact]
    public void The_time_is_the_hour_today_and_the_date_another_day()
    {
        var now = new DateTimeOffset(2026, 12, 11, 15, 0, 0, TimeSpan.Zero);
        CultureInfo culture = CultureInfo.InvariantCulture;

        ReportPresenter.FormatTime(now, now, culture).Should().Be(now.ToLocalTime().ToString("t", culture));
        ReportPresenter.FormatTime(now.AddDays(-3), now, culture).Should().Be(now.AddDays(-3).ToLocalTime().ToString("g", culture));
    }
}
