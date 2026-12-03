// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Core.Audit;
using BIMproxy.Core.LiveView;
using BIMproxy.Core.Settings;

namespace BIMproxy.Core.Tests.LiveView;

public sealed class LiveViewSelectorTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "bimproxy-liveview-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public void Write_selection_combines_created_then_modified_and_deduplicates()
    {
        ElementRef[] created =
        [
            new(10, "uid-10"),
            new(11, "uid-11"),
            new(10, "uid-10"),
        ];
        ElementRef[] modified =
        [
            new(11, "uid-11"),
            new(12, "uid-12"),
        ];

        IReadOnlyList<ElementRef> selected = LiveViewSelector.SelectForWrite(created, modified, isDryRun: false);

        selected.Select(static e => e.UniqueId).Should().Equal("uid-10", "uid-11", "uid-12");
    }

    [Fact]
    public void Write_selection_returns_empty_on_dry_run()
    {
        ElementRef[] created = [new(10, "uid-10")];
        ElementRef[] modified = [new(12, "uid-12")];

        LiveViewSelector.SelectForWrite(created, modified, isDryRun: true).Should().BeEmpty();
    }

    [Fact]
    public void Write_selection_caps_at_200_preserving_first_elements()
    {
        ElementRef[] created = Enumerable.Range(1, 150)
            .Select(i => new ElementRef(i, "created-" + i))
            .ToArray();
        ElementRef[] modified = Enumerable.Range(151, 100)
            .Select(i => new ElementRef(i, "modified-" + i))
            .ToArray();

        IReadOnlyList<ElementRef> selected = LiveViewSelector.SelectForWrite(created, modified, isDryRun: false);

        selected.Should().HaveCount(LiveViewSelector.MaxHighlightedElements);
        selected[0].UniqueId.Should().Be("created-1");
        selected[149].UniqueId.Should().Be("created-150");
        selected[150].UniqueId.Should().Be("modified-151");
        selected[199].UniqueId.Should().Be("modified-200");
    }

    [Fact]
    public void Write_selection_handles_null_empty_and_invalid_entries()
    {
        LiveViewSelector.SelectForWrite(null, null, isDryRun: false).Should().BeEmpty();
        LiveViewSelector.SelectForWrite([], [], isDryRun: false).Should().BeEmpty();

        ElementRef[] mixed =
        [
            new(0, ""),
            new(-1, "   "),
            new(42, ""),
            new(42, ""),
            new(43, "uid-43"),
        ];

        IReadOnlyList<ElementRef> selected = LiveViewSelector.SelectForWrite(mixed, null, isDryRun: false);
        selected.Should().HaveCount(2);
        selected[0].Id.Should().Be(42);
        selected[1].UniqueId.Should().Be("uid-43");
    }

    [Theory]
    [InlineData("get_element", true)]
    [InlineData("get_element_geometry", true)]
    [InlineData("set_selection", true)]
    [InlineData("list_levels", false)]
    [InlineData("list_views", false)]
    [InlineData("list_grids", false)]
    [InlineData("query_elements", false)]
    [InlineData("get_parameters", false)]
    [InlineData("get_selection", false)]
    [InlineData("get_model_overview", false)]
    [InlineData("capture_view", false)]
    [InlineData("GET_ELEMENT", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Only_get_element_get_element_geometry_and_set_selection_are_eligible_reads(string? toolName, bool expected)
    {
        LiveViewSelector.IsEligibleReadTool(toolName).Should().Be(expected);

        ElementRef[] sample = [new(1, "uid-1"), new(2, "uid-2")];
        IReadOnlyList<ElementRef> selected = LiveViewSelector.SelectForRead(toolName, sample);

        if (expected)
        {
            selected.Select(static e => e.UniqueId).Should().Equal("uid-1", "uid-2");
        }
        else
        {
            selected.Should().BeEmpty();
        }
    }

    [Fact]
    public void Read_selection_deduplicates_and_caps_at_200()
    {
        ElementRef[] input = Enumerable.Range(1, 250)
            .Select(i => new ElementRef(i, "uid-" + i))
            .Prepend(new ElementRef(1, "uid-1"))
            .ToArray();

        IReadOnlyList<ElementRef> selected = LiveViewSelector.SelectForRead("get_element", input);

        selected.Should().HaveCount(200);
        selected[0].UniqueId.Should().Be("uid-1");
        selected[199].UniqueId.Should().Be("uid-200");
    }

    [Fact]
    public void History_selection_uses_affected_elements_and_caps_at_200()
    {
        ElementRef[] affected = Enumerable.Range(1, 220)
            .Select(i => new ElementRef(i, "hist-" + i))
            .ToArray();
        AuditEntry entry = CreateEntry("create_wall", affectedElements: affected);

        IReadOnlyList<string> selected = LiveViewSelector.SelectForHistory(entry);

        selected.Should().HaveCount(200);
        selected[0].Should().Be("hist-1");
        selected[199].Should().Be("hist-200");
    }

    [Fact]
    public void History_selection_returns_empty_for_null_or_error_entries()
    {
        LiveViewSelector.SelectForHistory(null).Should().BeEmpty();

        AuditEntry failed = CreateEntry(
            "create_wall",
            isError: true,
            affectedElements: [new ElementRef(1, "uid-1")]);
        LiveViewSelector.SelectForHistory(failed).Should().BeEmpty();
    }

    [Fact]
    public void History_selection_falls_back_to_response_json_for_legacy_write_and_read_entries()
    {
        string writePayload = """{"data":{"dryRun":false,"created":[{"id":1,"uniqueId":"w-1"}],"modified":[{"id":2,"uniqueId":"w-2"}]}}""";
        string writeResponseJson = """{"isError":false,"content":[{"type":"text","text":""" + System.Text.Json.JsonSerializer.Serialize(writePayload) + "}]}";
        AuditEntry legacyWrite = CreateEntry("create_wall", responseJson: writeResponseJson);

        LiveViewSelector.SelectForHistory(legacyWrite).Should().Equal("w-1", "w-2");

        string dryPayload = """{"data":{"dryRun":true,"created":[{"id":1,"uniqueId":"w-1"}],"modified":[]}}""";
        string dryResponseJson = """{"isError":false,"content":[{"type":"text","text":""" + System.Text.Json.JsonSerializer.Serialize(dryPayload) + "}]}";
        AuditEntry legacyDryWrite = CreateEntry("create_wall", responseJson: dryResponseJson);

        LiveViewSelector.SelectForHistory(legacyDryWrite).Should().BeEmpty();

        string readPayload = """{"data":{"elements":[{"element":{"id":5,"uniqueId":"r-5"}}]}}""";
        string readResponseJson = """{"isError":false,"content":[{"type":"text","text":""" + System.Text.Json.JsonSerializer.Serialize(readPayload) + "}]}";
        AuditEntry legacyRead = CreateEntry("get_element", responseJson: readResponseJson);
        AuditEntry legacyList = CreateEntry("list_levels", responseJson: readResponseJson);

        LiveViewSelector.SelectForHistory(legacyRead).Should().Equal("r-5");
        LiveViewSelector.SelectForHistory(legacyList).Should().BeEmpty();
    }

    [Fact]
    public void Select_unique_ids_skips_blank_deduplicates_and_caps_at_200()
    {
        string[] raw = Enumerable.Range(1, 230)
            .Select(i => "u-" + i)
            .Prepend("  ")
            .Prepend("")
            .Append("u-1")
            .ToArray();

        IReadOnlyList<string> selected = LiveViewSelector.SelectUniqueIds(raw);

        selected.Should().HaveCount(200);
        selected[0].Should().Be("u-1");
        selected[199].Should().Be("u-200");
    }

    [Fact]
    public void Settings_live_view_defaults_to_true_and_round_trips_through_store()
    {
        BimproxySettings.Default.LiveViewEnabled.Should().BeTrue();
        BimproxySettings.Parse("{}", out string? warning).LiveViewEnabled.Should().BeTrue();
        warning.Should().BeNull();

        BimproxySettings parsedOff = BimproxySettings.Parse("""{"liveViewEnabled":false}""", out string? offWarning);
        parsedOff.LiveViewEnabled.Should().BeFalse();
        offWarning.Should().BeNull();

        string settingsPath = Path.Combine(_tempDir, "settings.json");
        var store = new BimproxySettingsStore(BimproxySettings.Default, settingsPath);
        var events = new List<bool>();
        store.Changed += (_, updated) => events.Add(updated.LiveViewEnabled);

        store.UpdateLiveViewEnabled(false).Should().BeTrue();
        store.UpdateLiveViewEnabled(false).Should().BeTrue(); // no-op should not raise duplicate event
        store.Current.LiveViewEnabled.Should().BeFalse();
        events.Should().Equal(false);

        BimproxySettings reloadedOff = BimproxySettings.Load(settingsPath, out string? reloadWarning);
        reloadWarning.Should().BeNull();
        reloadedOff.LiveViewEnabled.Should().BeFalse();
        reloadedOff.PrivacyLevel.Should().Be(PrivacyLevel.Protected);

        store.UpdateLiveViewEnabled(true).Should().BeTrue();
        events.Should().Equal(false, true);
        BimproxySettings.Load(settingsPath, out _).LiveViewEnabled.Should().BeTrue();
    }

    private static AuditEntry CreateEntry(
        string tool,
        bool isError = false,
        IReadOnlyList<ElementRef>? affectedElements = null,
        string responseJson = "{}") => new()
        {
            Timestamp = new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero),
            SessionId = "s1",
            CallId = "call-" + Guid.NewGuid().ToString("N"),
            Tool = tool,
            ToolVersion = 1,
            Risk = "Write",
            Approval = "direct",
            DocumentId = "doc-1",
            ArgumentsJson = "{}",
            ResponseJson = responseJson,
            IsError = isError,
            AffectedElements = affectedElements ?? [],
            DurationMs = 10,
        };
}
