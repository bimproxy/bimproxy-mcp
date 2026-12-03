// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Text.Json;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Contracts.Serialization;

namespace BIMproxy.Contracts.Tests;

/// <summary>The optional <c>internal</c> flag of an IPC tool call: backward compatible, no protocol version change.</summary>
public sealed class ToolCallParamsTests
{
    [Fact]
    public void An_old_server_that_omits_the_flag_means_not_internal()
    {
        const string json = "{\"tool\":\"list_levels\",\"arguments\":{},\"callId\":\"c1\",\"clientName\":\"claude-code\"}";

        ToolCallParams? call = JsonSerializer.Deserialize(json, ContractsJsonContext.Default.ToolCallParams);

        call.Should().NotBeNull();
        call!.Internal.Should().BeFalse();
        call.ClientName.Should().Be("claude-code");
    }

    [Fact]
    public void The_flag_round_trips()
    {
        using JsonDocument empty = JsonDocument.Parse("{}");
        var call = new ToolCallParams("list_documents", empty.RootElement.Clone(), "c2", "claude-code", Internal: true);

        string json = JsonSerializer.Serialize(call, ContractsJsonContext.Default.ToolCallParams);
        ToolCallParams? back = JsonSerializer.Deserialize(json, ContractsJsonContext.Default.ToolCallParams);

        json.Should().Contain("\"internal\":true");
        back!.Internal.Should().BeTrue();
    }

    [Fact]
    public void The_protocol_version_did_not_change()
    {
        IpcProtocol.Version.Should().Be(2, "the flag is optional: old servers omit it, so no version bump");
    }
}
