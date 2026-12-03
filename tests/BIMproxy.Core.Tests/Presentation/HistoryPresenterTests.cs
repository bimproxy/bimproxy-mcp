// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using BIMproxy.Contracts.Responses;
using BIMproxy.Core.Audit;
using BIMproxy.Core.Presentation;

namespace BIMproxy.Core.Tests.Presentation;

public sealed class HistoryPresenterTests
{
    [Fact]
    public void Filters_by_tool_name_and_error_code_case_insensitively()
    {
        IReadOnlyList<AuditRecord> records =
        [
            MakeRecord(3, "list_levels", isError: false, errorCode: null, new DateTimeOffset(2026, 11, 27, 14, 0, 0, TimeSpan.Zero)),
            MakeRecord(2, "get_parameters", isError: true, errorCode: ErrorCodes.AiAccessOff, new DateTimeOffset(2026, 11, 27, 13, 0, 0, TimeSpan.Zero)),
            MakeRecord(1, "list_views", isError: true, errorCode: ErrorCodes.InvalidArguments, new DateTimeOffset(2026, 11, 26, 12, 0, 0, TimeSpan.Zero)),
        ];

        HistoryPresenter.Filter(records, null).Should().HaveCount(3);
        HistoryPresenter.Filter(records, "  ").Should().HaveCount(3);
        HistoryPresenter.Filter(records, "LEVELS").Should().ContainSingle().Which.Entry.Tool.Should().Be("list_levels");
        HistoryPresenter.Filter(records, "ai_access").Should().ContainSingle().Which.Entry.ErrorCode.Should().Be(ErrorCodes.AiAccessOff);
        HistoryPresenter.Filter(records, "not_found_anything").Should().BeEmpty();
    }

    [Fact]
    public void Groups_records_by_local_calendar_day()
    {
        TimeSpan parisOffset = TimeSpan.FromHours(1);
        DateTimeOffset now = new(2026, 11, 27, 15, 0, 0, parisOffset);
        IReadOnlyList<AuditRecord> records =
        [
            MakeRecord(4, "list_levels", false, null, new DateTimeOffset(2026, 11, 27, 14, 30, 0, parisOffset)),
            MakeRecord(3, "list_grids", false, null, new DateTimeOffset(2026, 11, 27, 9, 0, 0, parisOffset)),
            MakeRecord(2, "list_views", false, null, new DateTimeOffset(2026, 11, 26, 18, 0, 0, parisOffset)),
            MakeRecord(1, "list_sheets", false, null, new DateTimeOffset(2026, 11, 24, 11, 0, 0, parisOffset)),
        ];

        IReadOnlyList<HistoryDayGroup> groups = HistoryPresenter.GroupByDay(records, now);

        groups.Should().HaveCount(3);
        groups[0].Kind.Should().Be(DayGroupKind.Today);
        groups[0].Records.Should().HaveCount(2);
        groups[1].Kind.Should().Be(DayGroupKind.Yesterday);
        groups[1].Records.Should().ContainSingle();
        groups[2].Kind.Should().Be(DayGroupKind.Date);
        groups[2].Date.Should().Be(new DateTime(2026, 11, 24));
    }

    [Fact]
    public void Computes_relative_time_buckets()
    {
        DateTimeOffset now = new(2026, 11, 27, 15, 0, 0, TimeSpan.FromHours(1));

        HistoryPresenter.ComputeRelativeTime(now.AddSeconds(-25), now).Unit.Should().Be(RelativeTimeUnit.JustNow);

        RelativeTimeValue mins = HistoryPresenter.ComputeRelativeTime(now.AddMinutes(-7), now);
        mins.Unit.Should().Be(RelativeTimeUnit.Minutes);
        mins.Count.Should().Be(7);

        RelativeTimeValue hrs = HistoryPresenter.ComputeRelativeTime(now.AddHours(-3), now);
        hrs.Unit.Should().Be(RelativeTimeUnit.Hours);
        hrs.Count.Should().Be(3);

        HistoryPresenter.ComputeRelativeTime(now.AddDays(-1), now).Unit.Should().Be(RelativeTimeUnit.Yesterday);
        HistoryPresenter.ComputeRelativeTime(now.AddDays(-3), now).Unit.Should().Be(RelativeTimeUnit.Date);
    }

    [Fact]
    public void Formats_durations_and_json_safely()
    {
        HistoryPresenter.FormatDuration(38).Should().Be("38 ms");
        HistoryPresenter.FormatDuration(1450).Should().Be("1.5 s");
        HistoryPresenter.FormatDuration(-5).Should().Be("0 ms");

        HistoryPresenter.FormatJson("{\"limit\":10}").Should().Contain("\"limit\": 10");
        HistoryPresenter.FormatJson("not-json").Should().Be("not-json");
        HistoryPresenter.FormatJson(string.Empty).Should().Be("{}");
    }

    [Fact]
    public void Ui_preferences_round_trip_and_clamp_minimum_window_size()
    {
        string tempPath = Path.Combine(Path.GetTempPath(), "bimproxy-ui-test-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            var saved = new UiPreferences(120, 80, 1120, 700, IsExpanded: true, ExpandedPage.Status, NotificationsEnabled: false);
            saved.TrySave(tempPath).Should().BeTrue();

            UiPreferences loaded = UiPreferences.Load(tempPath);
            loaded.Should().Be(saved);

            UiPreferences clamped = UiPreferences.Parse("{\"windowWidth\":400,\"windowHeight\":200,\"selectedPage\":\"settings\"}");
            clamped.WindowWidth.Should().Be(UiPreferences.MinWindowWidth);
            clamped.WindowHeight.Should().Be(UiPreferences.MinWindowHeight);
            clamped.SelectedPage.Should().Be(ExpandedPage.Settings);

            UiPreferences.Parse("{broken json").Should().Be(UiPreferences.Default);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }
    }

    private static AuditRecord MakeRecord(long seq, string tool, bool isError, string? errorCode, DateTimeOffset timestamp)
    {
        var entry = new AuditEntry
        {
            Timestamp = timestamp,
            SessionId = "session-1",
            CallId = "call-" + seq,
            ClientName = "Claude Desktop",
            Tool = tool,
            ToolVersion = 1,
            Risk = "Read",
            Approval = "direct",
            ArgumentsJson = "{}",
            ResponseJson = "{}",
            IsError = isError,
            ErrorCode = errorCode,
            DurationMs = 42,
            PrivacyLevel = "protected",
        };
        return new AuditRecord(seq, new string('0', 64), new string('a', 64), entry);
    }
}
