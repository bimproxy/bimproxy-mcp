// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Linq;
using System.Text.Json;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools.Analysis;
using BIMproxy.Contracts.Tools.Elements;
using BIMproxy.Contracts.Tools.Links;

namespace BIMproxy.Contracts.Tests;

/// <summary>The read tools that accept a link instance, and the link id that marks each element of a link.</summary>
public sealed class LinkedElementsContractTests
{
    [Fact]
    public void The_element_read_tools_accept_a_link_instance()
    {
        const string link = "\"linkInstanceId\":42";

        JsonSerializer.Deserialize("{" + link + "}", ContractsJsonContext.Default.QueryElementsRequest)!.LinkInstanceId.Should().Be(42);
        JsonSerializer.Deserialize("{\"ids\":[1]," + link + "}", ContractsJsonContext.Default.GetElementRequest)!.LinkInstanceId.Should().Be(42);
        JsonSerializer.Deserialize("{\"id\":1," + link + "}", ContractsJsonContext.Default.GetParametersRequest)!.LinkInstanceId.Should().Be(42);
        JsonSerializer.Deserialize("{\"ids\":[1]," + link + "}", ContractsJsonContext.Default.GetElementGeometryRequest)!.LinkInstanceId.Should().Be(42);
        FindClashesRequest clashes = JsonSerializer.Deserialize(
            "{\"a\":{\"categories\":[\"OST_Walls\"]},\"b\":{\"categories\":[\"OST_Walls\"]," + link + "}}",
            ContractsJsonContext.Default.FindClashesRequest)!;
        clashes.A.LinkInstanceId.Should().BeNull();
        clashes.B!.LinkInstanceId.Should().Be(42);
    }

    [Fact]
    public void A_host_element_has_no_link_id_and_an_element_of_a_link_carries_it()
    {
        string host = JsonSerializer.Serialize(new QueryElementItem(new CompactElementRef(5)), ContractsJsonContext.Default.QueryElementItem);
        string linked = JsonSerializer.Serialize(new QueryElementItem(new CompactElementRef(5), LinkInstanceId: 42), ContractsJsonContext.Default.QueryElementItem);
        string geometry = JsonSerializer.Serialize(
            new ElementGeometryItem(new ElementRef(5, "u"), null, GeometryUnavailableReasons.NoGeometry, 42),
            ContractsJsonContext.Default.ElementGeometryItem);

        host.Should().Be("{\"element\":{\"id\":5}}");
        linked.Should().Be("{\"element\":{\"id\":5},\"" + LinkedElements.ArgumentName + "\":42}");
        geometry.Should().Contain("\"linkInstanceId\":42");
    }

    [Fact]
    public void The_link_fields_are_ids_never_model_text()
    {
        Type[] owners = [typeof(QueryElementItem), typeof(ElementInfo), typeof(ElementGeometryItem), typeof(ClashPair)];

        owners.SelectMany(t => t.GetProperties()).Where(p => p.Name.StartsWith("LinkInstanceId", StringComparison.Ordinal))
            .Select(p => p.PropertyType).Should().HaveCount(5).And.OnlyContain(t => t == typeof(long?));
    }
}
