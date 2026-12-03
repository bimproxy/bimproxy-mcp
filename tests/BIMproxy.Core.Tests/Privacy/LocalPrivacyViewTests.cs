// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Text.Json;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools.Elements;
using BIMproxy.Core.Audit;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Presentation;
using BIMproxy.Core.Privacy;
using BIMproxy.Core.Query;

namespace BIMproxy.Core.Tests.Privacy;

public sealed class LocalPrivacyViewTests
{
    [Fact]
    public void Audit_entries_without_a_project_key_keep_their_serialized_form()
    {
        var entry = new AuditEntry
        {
            Timestamp = DateTimeOffset.UnixEpoch,
            SessionId = "s",
            CallId = "c",
            Tool = "list_levels",
            ToolVersion = 1,
            Risk = "Read",
            Approval = "direct",
            ArgumentsJson = "{}",
            ResponseJson = "{}",
            IsError = false,
            DurationMs = 1,
        };

        JsonSerializer.Serialize(entry).Should().NotContain("ProjectKey");
        JsonSerializer.Serialize(entry with { ProjectKey = "abc" }).Should().Contain("\"ProjectKey\":\"abc\"");
    }

    [Fact]
    public void What_the_ai_sees_puts_the_real_value_next_to_each_alias_and_never_invents_masked_values()
    {
        var table = new AliasTable();
        string project = table.GetOrAdd("Canary Tower", Aliases.Project);
        string envelope = "{\"data\":{\"items\":[{\"name\":{\"value\":\"L01 " + project + "\"}},{\"name\":{\"value\":\"Level 2\"}}]," +
            "\"note\":\"[MASKED:FreeText:12]\"},\"document\":{\"title\":\"FILE_9\"}}";
        string response = JsonSerializer.Serialize(
            new ToolCallResult([ContentBlock.FromText(envelope)], IsError: false),
            ContractsJsonContext.Default.ToolCallResult);

        AiViewPreview preview = AiViewPreviewBuilder.Build(response, alias => table.TryResolve(alias, out string value) ? value : null);

        preview.Items.Should().HaveCount(3);
        preview.Items[0].Path.Should().Be("data.items[0].name.value");
        preview.Items[0].Segments.Should().Equal(
            new AiViewSegment(AiViewSegmentKind.Text, "L01 ", null),
            new AiViewSegment(AiViewSegmentKind.Alias, project, "Canary Tower"));
        preview.Items[1].Segments.Should().ContainSingle().Which.Should().Be(new AiViewSegment(AiViewSegmentKind.Masked, "[MASKED:FreeText:12]", null));
        preview.Items[2].Segments.Should().ContainSingle().Which.RealValue.Should().BeNull("FILE_9 was never issued by this table");
        preview.UnchangedValues.Should().Be(1);
        AiViewPreviewBuilder.Build("not json", null).Should().Be(AiViewPreview.Empty);
    }

    [Fact]
    public void Query_criteria_written_with_aliases_search_the_real_values()
    {
        var table = new AliasTable();
        string project = table.GetOrAdd("Canary Tower", Aliases.Project);
        var request = new QueryElementsRequest
        {
            FamilyName = "Family " + project,
            ParameterFilters =
            [
                new ParameterFilterSpec { Parameter = "Comments", Op = "contains", Value = JsonSerializer.SerializeToElement(project) },
                new ParameterFilterSpec { Parameter = "Mark", Op = "eq", Value = JsonSerializer.SerializeToElement(3) },
            ],
        };

        QueryElementsRequest real = QueryAliasRehydrator.Rehydrate(request, PrivacyLevel.Protected, table);

        real.FamilyName.Should().Be("Family Canary Tower");
        real.ParameterFilters![0].Value!.Value.GetString().Should().Be("Canary Tower");
        real.ParameterFilters[1].Should().BeSameAs(request.ParameterFilters[1]);
        QueryAliasRehydrator.Rehydrate(new QueryElementsRequest { TypeName = "Generic 200" }, PrivacyLevel.Protected, table).TypeName.Should().Be("Generic 200");

        Action unknown = () => QueryAliasRehydrator.Rehydrate(new QueryElementsRequest { TypeName = "PERSON_42" }, PrivacyLevel.Protected, table);
        unknown.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.UnknownAlias);
    }
}
