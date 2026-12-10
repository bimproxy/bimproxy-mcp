// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Linq;
using System.Text.Json;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools.Elements;
using BIMproxy.Core.Content;
using BIMproxy.Core.Privacy;

namespace BIMproxy.Core.Tests.Privacy;

/// <summary>The name returned by <c>get_element</c> is free text for a room, an area or a space (ADR 0016).</summary>
public sealed class ElementNameClassTests
{
    private const string RoomName = "Bureau Dupont";

    private static string Name(string builtInCategory, string name, PrivacyLevel level = PrivacyLevel.Protected)
    {
        var table = new AliasTable();
        _ = table.GetOrAdd("Dupont", Aliases.Person);
        return Rendered(new EgressFilter(level, table), builtInCategory, name);
    }

    private static string Rendered(EgressFilter filter, string builtInCategory, string name)
    {
        var factory = new ModelTextFactory(new BimproxyLimits());
        var info = new ElementInfo(
            new ElementRef(10, "u10"),
            new CategoryRef(builtInCategory, new ModelText(builtInCategory, false, DataClass.Technical)),
            factory.Create(name, ElementNameClass.For(builtInCategory)),
            null,
            null,
            false);
        var response = new ToolResponse<GetElementResult>(
            new GetElementResult([info], []),
            new DocumentRef("doc", new ModelText("model.rvt", false, DataClass.FilePath, Aliases.File), true),
            "doc.e.0",
            UnitsInfo.MetresProject,
            GetElementTool.Descriptor.UntrustedFields,
            []);
        string json = filter.Success(response, ContractsJsonContext.Default.ToolResponseGetElementResult).Content.Single().Text!;
        return JsonDocument.Parse(json).RootElement.GetProperty("data").GetProperty("elements")[0].GetProperty("name").GetString()!;
    }

    [Theory]
    [InlineData("OST_Rooms")]
    [InlineData("OST_Areas")]
    [InlineData("OST_MEPSpaces")]
    public void A_room_area_or_space_name_is_free_text_and_comes_out_as_an_alias_at_protected(string category)
    {
        ElementNameClass.For(category).Should().Be(DataClass.FreeText);

        string rendered = Name(category, RoomName);

        rendered.Should().Be("Bureau PERSON_1");
        Name(category, RoomName, PrivacyLevel.Strict).Should().StartWith(Aliases.MaskPrefix + "FreeText:");
    }

    [Theory]
    [InlineData("OST_Walls", "Generic - 200mm")]
    [InlineData("OST_Levels", "Level 02")]
    [InlineData("", "Basic Wall")]
    public void The_name_of_any_other_element_stays_technical_and_in_clear(string category, string name)
    {
        ElementNameClass.For(category).Should().Be(DataClass.Technical);

        Name(category, name).Should().Be(name);
        Name(category, name, PrivacyLevel.Strict).Should().Be(name);
    }

    [Fact]
    public void The_alias_sent_back_by_the_ai_is_accepted_as_input()
    {
        var table = new AliasTable();
        _ = table.GetOrAdd("Dupont", Aliases.Person);
        var filter = new EgressFilter(PrivacyLevel.Protected, table);
        string alias = Rendered(filter, "OST_Rooms", RoomName);

        alias.Should().Be("Bureau PERSON_1");
        AliasRehydrator.RehydrateText(alias, PrivacyLevel.Protected, table).Should().Be(RoomName);
    }

    [Fact]
    public void The_descriptor_declares_the_name_as_free_text()
    {
        GetElementTool.Descriptor.ModelFields.Single(f => f.Path == "data.elements[].name").Class.Should().Be(DataClass.FreeText);
    }
}
