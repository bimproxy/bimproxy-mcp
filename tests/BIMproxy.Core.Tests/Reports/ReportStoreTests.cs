// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.IO;
using System.Linq;
using BIMproxy.Core.Reports;

namespace BIMproxy.Core.Tests.Reports;

public sealed class ReportStoreTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "bimproxy-reports-" + Guid.NewGuid().ToString("N"));
    private DateTimeOffset _now = new(2026, 12, 11, 10, 0, 0, TimeSpan.Zero);

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    private ReportStore Create(int retentionDays = 90) => new(_directory, retentionDays, () => _now);

    [Fact]
    public void Reports_are_listed_newest_first()
    {
        ReportStore store = Create();
        _ = store.Put("p1", "a", "A", ReportOutcome.Completed, "s", "b");
        _now = _now.AddMinutes(5);
        _ = store.Put("p1", "b", "B", ReportOutcome.Failed, "s", "b");

        store.List().Select(r => r.Title).Should().Equal("B", "A");
    }

    [Fact]
    public void The_same_task_id_replaces_the_report_and_keeps_its_id()
    {
        ReportStore store = Create();
        TaskReport first = store.Put("p1", "task", "One", ReportOutcome.Completed, "s", "old");
        _now = _now.AddMinutes(1);
        TaskReport second = store.Put("p1", "task", "Two", ReportOutcome.Failed, "s", "new");

        second.Id.Should().Be(first.Id);
        store.List().Should().ContainSingle().Which.Body.Should().Be("new");
        Directory.GetFiles(_directory, "*.json").Should().HaveCount(1);
    }

    [Fact]
    public void The_same_task_id_in_two_projects_gives_two_reports()
    {
        ReportStore store = Create();
        _ = store.Put("p1", "task", "A", ReportOutcome.Completed, "s", "b");
        _ = store.Put("p2", "task", "B", ReportOutcome.Completed, "s", "b");

        store.List().Should().HaveCount(2);
    }

    [Fact]
    public void Reports_survive_a_restart_with_their_text_as_received()
    {
        _ = Create().Put("p1", "task", "Plan of PROJECT_1", ReportOutcome.Cancelled, "PERSON_2 stopped", "- [wall](element:7) at ADDRESS_1");

        TaskReport report = Create().List().Single();

        report.Title.Should().Be("Plan of PROJECT_1");
        report.Summary.Should().Be("PERSON_2 stopped");
        report.Body.Should().Be("- [wall](element:7) at ADDRESS_1");
        report.Outcome.Should().Be(ReportOutcome.Cancelled);
        File.ReadAllText(Directory.GetFiles(_directory, "*.json").Single()).Should().Contain("PROJECT_1");
    }

    [Fact]
    public void Reports_older_than_the_retention_are_removed_when_the_store_opens()
    {
        _ = Create().Put("p1", "old", "Old", ReportOutcome.Completed, "s", "b");
        _now = _now.AddDays(60);
        _ = Create().Put("p1", "recent", "Recent", ReportOutcome.Completed, "s", "b");
        _now = _now.AddDays(45);

        Create(retentionDays: 90).List().Select(r => r.Title).Should().Equal("Recent");
        Directory.GetFiles(_directory, "*.json").Should().HaveCount(1);
    }

    [Fact]
    public void A_damaged_or_foreign_file_is_ignored()
    {
        _ = Create().Put("p1", "task", "Kept", ReportOutcome.Completed, "s", "b");
        File.WriteAllText(Path.Combine(_directory, "rpt-000000000000.json"), "{ not json");
        File.WriteAllText(Path.Combine(_directory, "rpt-111111111111.json"), "{\"version\":1,\"taskId\":\"x\",\"projectKey\":\"y\",\"outcome\":\"completed\",\"at\":\"2026-12-11T10:00:00+00:00\"}");

        Create().List().Select(r => r.Title).Should().Equal("Kept");
    }

    [Fact]
    public void The_oldest_reports_go_first_above_the_cap()
    {
        ReportStore store = new(null, 0, () => _now);
        for (int i = 0; i < ReportStore.MaxReports + 3; i++)
        {
            _now = _now.AddSeconds(1);
            _ = store.Put("p", "t" + i, "T" + i, ReportOutcome.Completed, "s", "b");
        }

        store.List().Should().HaveCount(ReportStore.MaxReports);
        store.List().Select(r => r.TaskId).Should().NotContain("t0");
    }

    [Fact]
    public void Changed_is_raised_for_each_put()
    {
        ReportStore store = new(null, 0);
        int raised = 0;
        store.Changed += (_, _) => raised++;

        _ = store.Put("p", "t", "T", ReportOutcome.Completed, "s", "b");
        _ = store.Put("p", "t", "T2", ReportOutcome.Completed, "s", "b");

        raised.Should().Be(2);
    }
}
