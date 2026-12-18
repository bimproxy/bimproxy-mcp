// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Text.Json;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools.Elements;

namespace BIMproxy.Contracts.Tests;

public sealed class WriteAuthorizationContractTests
{
    [Fact]
    public void The_four_values_are_the_documented_wire_strings()
    {
        WriteAuthorization.Direct.Should().Be("direct");
        WriteAuthorization.ApprovedInRevit.Should().Be("approved_in_revit");
        WriteAuthorization.ConfirmedInChat.Should().Be("confirmed_in_chat");
        WriteAuthorization.OwnElements.Should().Be("own_elements");
    }

    [Fact]
    public void Authorization_is_written_in_camel_case_when_set_and_left_out_when_absent()
    {
        Json(Result(authorization: WriteAuthorization.OwnElements)).Should().Contain("\"authorization\":\"own_elements\"");
        Json(Result(authorization: null)).Should().NotContain("authorization");
    }

    [Fact]
    public void A_write_result_can_be_stamped_once_the_call_is_over()
    {
        var stamped = (WriteResult<DeleteElementsResult>)((IAuthorizedWriteResult)Result(null)).WithAuthorization(WriteAuthorization.ConfirmedInChat);
        stamped.Authorization.Should().Be(WriteAuthorization.ConfirmedInChat);
        Json(stamped).Should().Contain("\"authorization\":\"confirmed_in_chat\"");
    }

    private static WriteResult<DeleteElementsResult> Result(string? authorization) =>
        new(
            new DeleteElementsResult([1], 1),
            DryRun: false,
            Summary: "Delete 1 element(s).",
            Created: [],
            Modified: [],
            Deleted: [],
            Changes: [],
            TotalChanges: 0,
            Undo: UndoAvailability.Unavailable(UndoUnavailableReasons.ContainsDeletions),
            Authorization: authorization);

    private static string Json(WriteResult<DeleteElementsResult> result)
    {
        var response = new ToolResponse<WriteResult<DeleteElementsResult>>(
            result,
            new DocumentRef("d1", new ModelText("Model", false, DataClass.FilePath), true),
            "d1.e.1",
            UnitsInfo.MetresProject,
            DeleteElementsTool.Descriptor.UntrustedFields,
            []);
        using IDisposable egress = ModelTextEgress.Enter(new ClearRenderer());
        return JsonSerializer.Serialize(response, ContractsJsonContext.Default.ToolResponseWriteResultDeleteElementsResult);
    }

    private sealed class ClearRenderer : IModelTextRenderer
    {
        public string Render(ModelText text) => text.Value;
    }
}
