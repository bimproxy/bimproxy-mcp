// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.IO;
using BIMproxy.Core.Updates;

namespace BIMproxy.Core.Tests.Updates;

public sealed class UpdateNoticeTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "bimproxy-updates-" + Guid.NewGuid().ToString("N"));
    private DateTimeOffset _now = new(2026, 12, 4, 9, 0, 0, TimeSpan.Zero);

    private string StatePath => Path.Combine(_folder, "updates.json");

    public void Dispose()
    {
        if (Directory.Exists(_folder))
        {
            Directory.Delete(_folder, recursive: true);
        }
    }

    [Theory]
    [InlineData("v0.2.0", 0, 2, 0)]
    [InlineData("0.2.0", 0, 2, 0)]
    [InlineData("v10.20.30", 10, 20, 30)]
    public void A_release_tag_is_three_plain_numbers(string tag, int major, int minor, int patch)
    {
        ReleaseVersion.TryParseTag(tag, out ReleaseVersion? version).Should().BeTrue();
        version!.Major.Should().Be(major);
        version.Minor.Should().Be(minor);
        version.Patch.Should().Be(patch);
        version.IsPreRelease.Should().BeFalse();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("v0.2")]
    [InlineData("v0.2.0-beta")]
    [InlineData("v0.2.0+build")]
    [InlineData("0.2.0.1")]
    [InlineData("v0.2.0 ")]
    [InlineData("v0.2.0/../../evil")]
    [InlineData("v0.2.0?x=https://evil.example")]
    [InlineData("v123456.0.0")]
    [InlineData("v０.2.0")]
    [InlineData("latest")]
    public void Anything_else_is_not_a_release_tag(string? tag)
    {
        ReleaseVersion.TryParseTag(tag, out ReleaseVersion? version).Should().BeFalse();
        version.Should().BeNull();
    }

    [Theory]
    [InlineData("0.1.0", false)]
    [InlineData("0.1.0+13135f6", false)]
    [InlineData("0.1.0-dev+13135f6", true)]
    [InlineData("0.1.0-dev", true)]
    public void The_installed_version_ignores_build_metadata_and_marks_development_builds(string text, bool preRelease)
    {
        ReleaseVersion.TryParseInstalled(text, out ReleaseVersion? version).Should().BeTrue();
        version!.ToString().Should().Be("0.1.0");
        version.IsPreRelease.Should().Be(preRelease);
    }

    [Theory]
    [InlineData("0.2.0", "0.1.0", true)]
    [InlineData("0.1.1", "0.1.0", true)]
    [InlineData("1.0.0", "0.99.99", true)]
    [InlineData("0.10.0", "0.9.0", true)]
    [InlineData("0.1.0", "0.1.0", false)]
    [InlineData("0.1.0", "0.2.0", false)]
    [InlineData("0.1.0", "0.1.0-dev", true)]
    public void Versions_compare_by_number_and_a_development_build_is_older(string latest, string installed, bool newer)
    {
        ReleaseVersion.TryParseTag(latest, out ReleaseVersion? l).Should().BeTrue();
        ReleaseVersion.TryParseInstalled(installed, out ReleaseVersion? i).Should().BeTrue();

        l!.IsNewerThan(i!).Should().Be(newer);
        (l > i).Should().Be(newer);
    }

    [Fact]
    public void The_latest_release_is_read_from_tag_name_only()
    {
        const string json = """
            { "url": "https://evil.example/x", "html_url": "https://evil.example/download.exe", "tag_name": "v0.2.0",
              "name": "BIMproxy 0.2.0", "draft": false, "prerelease": false, "body": "Notes", "assets": [ { "browser_download_url": "https://evil.example/a.exe" } ] }
            """;

        UpdateEndpoint.TryReadLatest(json, out ReleaseVersion? version).Should().BeTrue();
        version!.ToString().Should().Be("0.2.0");

        // The link the user opens is built from a constant and the validated version, never from the answer.
        UpdateEndpoint.ReleasePage(version).Should().Be("https://github.com/bimproxy/bimproxy-mcp/releases/tag/v0.2.0");
    }

    [Theory]
    [InlineData("""{ "tag_name": "v0.2.0", "draft": true }""")]
    [InlineData("""{ "tag_name": "v0.2.0", "prerelease": true }""")]
    [InlineData("""{ "tag_name": "v0.2.0-rc1" }""")]
    [InlineData("""{ "tag_name": 2 }""")]
    [InlineData("""{ "name": "v0.2.0" }""")]
    [InlineData("""[ { "tag_name": "v0.2.0" } ]""")]
    [InlineData("""{ "message": "API rate limit exceeded" }""")]
    [InlineData("not json")]
    [InlineData("")]
    [InlineData(null)]
    public void A_draft_a_pre_release_or_an_unexpected_answer_is_refused(string? json)
    {
        UpdateEndpoint.TryReadLatest(json, out ReleaseVersion? version).Should().BeFalse();
        version.Should().BeNull();
    }

    [Fact]
    public void A_deeply_nested_or_oversized_answer_is_refused_without_throwing()
    {
        string deep = new string('[', 200) + new string(']', 200);
        string large = """{ "tag_name": "v0.2.0", "body": " """ + new string('x', UpdateEndpoint.MaxResponseBytes) + """ " }""";

        UpdateEndpoint.TryReadLatest(deep, out _).Should().BeFalse();
        UpdateEndpoint.TryReadLatest(large, out _).Should().BeFalse();
    }

    [Fact]
    public void The_endpoint_is_one_fixed_https_address_on_the_api_host()
    {
        var uri = new Uri(UpdateEndpoint.LatestReleaseApi);

        uri.Scheme.Should().Be("https");
        uri.Host.Should().Be(UpdateEndpoint.ApiHost);
        UpdateEndpoint.UserAgent.Should().Be("BIMproxy");
    }

    [Fact]
    public void Without_a_choice_nothing_is_checked()
    {
        UpdateNoticeStore store = Store("0.1.0");

        store.IsOn.Should().BeFalse();
        store.IsDue.Should().BeFalse();
        store.Available.Should().BeNull();
        File.Exists(StatePath).Should().BeFalse();
    }

    [Fact]
    public void Turned_on_a_check_is_due_at_once_then_once_a_day()
    {
        UpdateNoticeStore store = Store("0.1.0");
        store.SetNotify(true).Should().BeTrue();
        store.IsDue.Should().BeTrue();

        Release(store, "0.1.0", "\"abc\"");
        store.IsDue.Should().BeFalse();
        store.Available.Should().BeNull();

        _now = _now.AddHours(23);
        store.IsDue.Should().BeFalse();
        _now = _now.AddHours(1);
        store.IsDue.Should().BeTrue();

        store.RecordUnchanged().Should().BeTrue();
        store.IsDue.Should().BeFalse();
    }

    [Fact]
    public void A_clock_put_back_does_not_stop_the_checks()
    {
        UpdateNoticeStore store = Store("0.1.0");
        store.SetNotify(true);
        Release(store, "0.1.0", null);

        _now = _now.AddDays(-3);

        store.IsDue.Should().BeTrue();
    }

    [Fact]
    public void A_newer_version_shows_the_notice_until_later_then_a_newer_one_shows_it_again()
    {
        UpdateNoticeStore store = Store("0.1.0");
        store.SetNotify(true);
        Release(store, "0.2.0", null);

        store.Available!.ToString().Should().Be("0.2.0");
        store.ShowsNotice.Should().BeTrue();

        store.DismissAvailable().Should().BeTrue();
        store.ShowsNotice.Should().BeFalse();
        store.Available.Should().NotBeNull("Settings still says a version is available");

        Release(store, "0.3.0", null);
        store.ShowsNotice.Should().BeTrue();
    }

    [Fact]
    public void Turned_off_nothing_is_shown_or_checked_even_with_a_known_newer_version()
    {
        UpdateNoticeStore store = Store("0.1.0");
        store.SetNotify(true);
        Release(store, "0.2.0", null);

        store.SetNotify(false);

        store.IsDue.Should().BeFalse();
        store.Available.Should().BeNull();
        store.ShowsNotice.Should().BeFalse();
    }

    [Fact]
    public void An_administrator_policy_keeps_it_off_whatever_the_file_says()
    {
        Store("0.1.0").SetNotify(true);

        UpdateNoticeStore managed = Store("0.1.0", managedOff: true);
        Release(managed, "0.2.0", null);

        managed.IsOn.Should().BeFalse();
        managed.IsDue.Should().BeFalse();
        managed.Available.Should().BeNull();
    }

    [Fact]
    public void The_choice_and_the_last_answer_survive_a_restart()
    {
        UpdateNoticeStore store = Store("0.1.0");
        store.SetNotify(true);
        Release(store, "0.2.0", "W/\"etag-1\"");
        store.DismissAvailable();

        UpdateNoticeState reloaded = UpdateNoticeState.Load(StatePath);

        reloaded.Should().Be(new UpdateNoticeState(true, _now, "0.2.0", "0.2.0", "W/\"etag-1\""));
        File.ReadAllText(StatePath).Should().Contain("\"notify\": true").And.Contain("\"etag\"");
    }

    [Fact]
    public void The_setup_file_with_only_the_choice_is_read()
    {
        Directory.CreateDirectory(_folder);
        File.WriteAllText(StatePath, "{ \"notify\": true }\n");

        UpdateNoticeState.Load(StatePath).Should().Be(new UpdateNoticeState(Notify: true));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("""{ "notify": "yes" }""")]
    [InlineData("[]")]
    public void A_damaged_file_means_never_chosen(string text)
    {
        Directory.CreateDirectory(_folder);
        File.WriteAllText(StatePath, text);

        UpdateNoticeState.Load(StatePath).Should().Be(UpdateNoticeState.Empty);
    }

    [Fact]
    public void Invalid_parts_of_the_file_are_dropped()
    {
        UpdateNoticeState state = UpdateNoticeState.Parse("""
            { "notify": true, "lastCheckUtc": "yesterday", "latestVersion": "v9.9.9/../x", "dismissedVersion": "0.2.0", "etag": "bad\nvalue" }
            """);

        state.Should().Be(new UpdateNoticeState(Notify: true, DismissedVersion: "0.2.0"));
    }

    [Fact]
    public void An_oversized_file_is_ignored()
    {
        Directory.CreateDirectory(_folder);
        File.WriteAllText(StatePath, "{ \"notify\": true, \"x\": \"" + new string('x', UpdateNoticeState.MaxFileBytes) + "\" }");

        UpdateNoticeState.Load(StatePath).Should().Be(UpdateNoticeState.Empty);
    }

    private UpdateNoticeStore Store(string installed, bool managedOff = false)
    {
        ReleaseVersion.TryParseInstalled(installed, out ReleaseVersion? version).Should().BeTrue();
        return new UpdateNoticeStore(version!, managedOff, StatePath, () => _now);
    }

    private static void Release(UpdateNoticeStore store, string latest, string? etag)
    {
        ReleaseVersion.TryParseTag(latest, out ReleaseVersion? version).Should().BeTrue();
        store.RecordAnswer(version!, etag).Should().BeTrue();
    }
}
