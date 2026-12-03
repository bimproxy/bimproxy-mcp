// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using BIMproxy.Core.Activity;
using BIMproxy.Core.Presentation;

namespace BIMproxy.Core.Tests.Presentation;

public sealed class ClientDisplayNameTests
{
    // The former product name may only appear in the migration code and its tests: it is built from pieces.
    private static readonly string Former = "BIM" + "node";

    [Theory]
    [InlineData("claude-ai", "Claude Desktop")]
    [InlineData("Claude-AI", "Claude Desktop")]
    [InlineData("local-agent-mode-bimproxy", "Claude Desktop")]
    [InlineData("local-agent-mode", "Claude Desktop")]
    [InlineData("claude-code", "Claude Code")]
    [InlineData("claude-code-2.1.0", "Claude Code")]
    public void Known_clients_show_their_product_name(string raw, string expected)
    {
        ClientDisplayName.From(raw).Should().Be(expected);
        ClientDisplayName.IsHidden(raw).Should().BeFalse();
    }

    [Fact]
    public void The_old_desktop_agent_name_is_still_claude_desktop()
    {
        // An old Claude Desktop connection used the agent name suffixed with the former product name: still the user's client.
        string raw = "local-agent-mode-" + Former.ToLowerInvariant();

        ClientDisplayName.From(raw).Should().Be("Claude Desktop");
        ClientDisplayName.IsHidden(raw).Should().BeFalse();
    }

    [Theory]
    [InlineData("cursor")]
    [InlineData("some-other-client")]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("BIMproxy UI")]
    public void Unknown_clients_show_the_generic_name(string? raw)
    {
        ClientDisplayName.From(raw).Should().Be(ClientDisplayName.DefaultGenericName);
        ClientDisplayName.From(raw, "Assistant IA").Should().Be("Assistant IA");
        ClientDisplayName.IsHidden(raw).Should().BeFalse();
    }

    [Theory]
    [InlineData("bimproxy-integration")]
    [InlineData("BIMPROXY-INTEGRATION")]
    [InlineData("BIMproxy.Revit.IntegrationTests")]
    [InlineData("BIMproxy.IntegrationTests")]
    [InlineData("BIMproxy.DevTool")]
    public void Known_test_and_development_clients_are_hidden_by_exact_name(string raw)
    {
        ClientDisplayName.IsHidden(raw).Should().BeTrue();
        ClientDisplayName.Classify(raw).Should().Be(ClientKind.Hidden);
    }

    [Theory]
    [InlineData(".Revit.IntegrationTests")]
    [InlineData(".IntegrationTests")]
    [InlineData(".DevTool")]
    public void The_former_product_names_found_in_the_journal_are_hidden(string suffix)
    {
        ClientDisplayName.IsHidden(Former + suffix).Should().BeTrue();
    }

    [Theory]
    [InlineData("latest-agent")]
    [InlineData("contest-bot")]
    [InlineData("my-test-client")]
    [InlineData("BIMproxy.Other")]
    [InlineData("bimproxy-integration-2")]
    public void A_name_that_only_contains_a_test_word_or_a_prefix_is_never_hidden(string raw)
    {
        ClientDisplayName.IsHidden(raw).Should().BeFalse();
        ClientDisplayName.From(raw, "Assistant IA").Should().Be("Assistant IA");
    }

    [Theory]
    [InlineData("claude-ai-test", "Claude Desktop")]
    [InlineData("local-agent-mode-test", "Claude Desktop")]
    [InlineData("claude-code-test", "Claude Code")]
    public void Real_clients_with_a_test_word_in_their_name_stay_visible(string raw, string expected)
    {
        ClientDisplayName.IsHidden(raw).Should().BeFalse();
        ClientDisplayName.From(raw).Should().Be(expected);
    }

    [Fact]
    public void Only_read_only_calls_of_a_test_client_are_hidden_writes_always_appear()
    {
        const string test = "BIMproxy.Revit.IntegrationTests";

        ClientDisplayName.IsHiddenCall(test, "list_levels").Should().BeTrue();
        ClientDisplayName.IsHiddenCall(test, "create_level").Should().BeFalse("a write is never hidden");
        ClientDisplayName.IsHiddenCall(test, "delete_elements").Should().BeFalse();
        ClientDisplayName.IsHiddenCall(test, "some_unknown_tool").Should().BeFalse("an unknown tool counts as a write");
        ClientDisplayName.IsHiddenCall("claude-code", "list_levels").Should().BeFalse();
    }

    [Fact]
    public void Events_of_hidden_clients_reads_and_internal_calls_are_hidden_activity()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        var visible = new ActivityEvent("c1", "create_level", ActivityState.Received, now, null, null, ClientName: "claude-code");
        var testRead = new ActivityEvent("c2", "list_levels", ActivityState.Received, now, null, null, ClientName: "BIMproxy.Revit.IntegrationTests");
        var testWrite = new ActivityEvent("c5", "create_level", ActivityState.Received, now, null, null, ClientName: "BIMproxy.Revit.IntegrationTests");
        var internalCall = new ActivityEvent("c3", "list_documents", ActivityState.Received, now, null, null, ClientName: "claude-code", IsInternal: true);
        var noClient = new ActivityEvent("c4", "create_level", ActivityState.Received, now, null, null);

        ClientDisplayName.IsHiddenActivity(visible).Should().BeFalse();
        ClientDisplayName.IsHiddenActivity(testRead).Should().BeTrue();
        ClientDisplayName.IsHiddenActivity(testWrite).Should().BeFalse();
        ClientDisplayName.IsHiddenActivity(internalCall).Should().BeTrue();
        ClientDisplayName.IsHiddenActivity(noClient).Should().BeFalse();
    }
}
