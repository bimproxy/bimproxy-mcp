// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using BIMproxy.Core.Activity;
using BIMproxy.Core.Audit;
using BIMproxy.Core.Documents;
using BIMproxy.Core.Idempotency;

namespace BIMproxy.Core.Tests;

public sealed class AuditHashChainTests
{
    private static AuditEntry Entry(string callId) => new()
    {
        Timestamp = new DateTimeOffset(2026, 11, 26, 10, 0, 0, TimeSpan.Zero),
        SessionId = "s",
        CallId = callId,
        Tool = "list_levels",
        ToolVersion = 1,
        Risk = "Read",
        Approval = "direct",
        ArgumentsJson = "{}",
        ResponseJson = "[]",
        IsError = false,
        DurationMs = 3,
    };

    private static List<AuditRecord> Chain(int count)
    {
        var journal = new InMemoryAuditJournal();
        for (int i = 0; i < count; i++)
        {
            journal.Append(Entry("c" + i));
        }

        return journal.Snapshot().ToList();
    }

    [Fact]
    public void Intact_chain_verifies()
    {
        AuditHashChain.Verify(Chain(5)).Should().BeNull();
    }

    [Fact]
    public void Modified_entry_is_detected()
    {
        List<AuditRecord> records = Chain(5);
        records[2] = records[2] with { Entry = records[2].Entry with { ResponseJson = "[\"tampered\"]" } };

        AuditHashChain.Verify(records).Should().Be(3);
    }

    [Fact]
    public void Deleted_record_is_detected()
    {
        List<AuditRecord> records = Chain(5);
        records.RemoveAt(1);

        AuditHashChain.Verify(records).Should().Be(3);
    }

    [Fact]
    public void Rewritten_hash_is_detected_by_the_next_record()
    {
        List<AuditRecord> records = Chain(5);
        AuditRecord forged = AuditHashChain.Chain(records[0], records[1].Entry with { CallId = "forged" });
        records[1] = forged;

        AuditHashChain.Verify(records).Should().Be(3);
    }

    [Fact]
    public void Recent_records_are_newest_first()
    {
        var journal = new InMemoryAuditJournal();
        journal.Append(Entry("a"));
        journal.Append(Entry("b"));

        journal.GetRecent(5).Select(r => r.Entry.CallId).Should().Equal("b", "a");
    }
}

public sealed class IdentityTokenTests
{
    [Fact]
    public void Model_version_token_round_trips()
    {
        var token = new ModelVersionToken("0123456789abcdef", "e1", 42);

        ModelVersionToken.TryParse(token.ToString(), out ModelVersionToken parsed).Should().BeTrue();
        parsed.Should().Be(token);
        parsed.IsStaleComparedTo(token).Should().BeFalse();
        parsed.IsStaleComparedTo(token with { Counter = 43 }).Should().BeTrue();
        parsed.IsStaleComparedTo(token with { Epoch = "e2" }).Should().BeTrue();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("a.b")]
    [InlineData("a.b.c")]
    [InlineData("a..1")]
    [InlineData("a.b.-1")]
    public void Malformed_model_version_tokens_are_refused(string? value)
    {
        ModelVersionToken.TryParse(value, out _).Should().BeFalse();
    }

    [Fact]
    public void Document_ids_are_stable_case_insensitive_and_distinct()
    {
        var guid = Guid.Parse("0f8fad5b-d9cb-469f-a165-70867728950e");

        string id = DocumentIds.Compute(guid, @"C:\Models\A.rvt", "A");

        id.Should().HaveLength(16).And.MatchRegex("^[0-9a-f]+$");
        DocumentIds.Compute(guid, @"c:\models\a.RVT", "A").Should().Be(id);
        DocumentIds.Compute(guid, @"C:\Models\Copy of A.rvt", "A").Should().NotBe(id);
        DocumentIds.Compute(guid, "", "Project1").Should().NotBe(DocumentIds.Compute(guid, "", "Project2"));
    }

    [Theory]
    [InlineData("a", true)]
    [InlineData("550e8400-e29b-41d4-a716-446655440000", true)]
    [InlineData("", false)]
    [InlineData(null, false)]
    [InlineData("has space", false)]
    [InlineData("é", false)]
    public void Idempotency_key_validation(string? key, bool valid)
    {
        IdempotencyKeys.IsValid(key).Should().Be(valid);
    }

    [Fact]
    public void Idempotency_key_longer_than_the_limit_is_invalid()
    {
        IdempotencyKeys.IsValid(new string('k', IdempotencyKeys.MaxLength + 1)).Should().BeFalse();
    }

    [Fact]
    public void Derived_keys_depend_on_tool_arguments_and_window()
    {
        var now = new DateTimeOffset(2026, 11, 26, 10, 0, 1, TimeSpan.Zero);
        TimeSpan window = TimeSpan.FromSeconds(30);

        string key = IdempotencyKeys.Derive("set_parameters", "{\"a\":1}", now, window);

        key.Should().StartWith("auto:").And.HaveLength(37);
        IdempotencyKeys.Derive("set_parameters", "{\"a\":1}", now.AddSeconds(5), window).Should().Be(key);
        IdempotencyKeys.Derive("set_parameters", "{\"a\":2}", now, window).Should().NotBe(key);
        IdempotencyKeys.Derive("create_wall", "{\"a\":1}", now, window).Should().NotBe(key);
        IdempotencyKeys.Derive("set_parameters", "{\"a\":1}", now.AddMinutes(1), window).Should().NotBe(key);
    }
}

public sealed class ActivityFeedTests
{
    [Fact]
    public void Connection_changes_are_raised_once_per_transition()
    {
        var feed = new ActivityFeed();
        var states = new List<ConnectionState>();
        feed.ConnectionChanged += (_, s) => states.Add(s);

        feed.ReportConnections(1);
        feed.ReportConnections(2);
        feed.ReportConnections(0);

        states.Should().Equal(ConnectionState.Ready, ConnectionState.Disconnected);
        feed.Connection.Should().Be(ConnectionState.Disconnected);
    }
}
