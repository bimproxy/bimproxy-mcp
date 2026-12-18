// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Text.Json;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Contracts.Serialization;

namespace BIMproxy.Contracts.Tests;

/// <summary>The optional <c>internal</c> flag of an IPC tool call: an absent flag means a normal call, no protocol version change.</summary>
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
    public void A_call_outside_a_chain_writes_no_chain_field()
    {
        using JsonDocument empty = JsonDocument.Parse("{}");
        var call = new ToolCallParams("list_levels", empty.RootElement.Clone(), "c3", "claude-code");

        string json = JsonSerializer.Serialize(call, ContractsJsonContext.Default.ToolCallParams);

        json.Should().NotContain("chain", "the chain fields are optional and omitted: an add-in of the same version reads them, nothing else changes");
    }

    [Fact]
    public void The_chain_fields_round_trip()
    {
        using JsonDocument empty = JsonDocument.Parse("{}");
        var call = new ToolCallParams("list_levels", empty.RootElement.Clone(), "c4", "claude-code", ChainId: "chain-1", ChainStep: 2, ChainDefinition: "{\"steps\":[]}");

        string json = JsonSerializer.Serialize(call, ContractsJsonContext.Default.ToolCallParams);
        ToolCallParams? back = JsonSerializer.Deserialize(json, ContractsJsonContext.Default.ToolCallParams);

        back!.ChainId.Should().Be("chain-1");
        back.ChainStep.Should().Be(2);
        back.ChainDefinition.Should().Be("{\"steps\":[]}");
    }

    [Fact]
    public void The_protocol_version_is_3()
    {
        // An add-in of version 2 would ignore ExpectedActiveDocumentId and write to another document without a word.
        IpcProtocol.Version.Should().Be(3, "the add-in checks the active document the server expects");
    }
}
