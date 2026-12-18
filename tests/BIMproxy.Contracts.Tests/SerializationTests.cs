// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools.Changes;
using BIMproxy.Contracts.Tools.Documents;
using BIMproxy.Contracts.Tools.Elements;
using BIMproxy.Contracts.Tools.Families;
using BIMproxy.Contracts.Tools.Grids;
using BIMproxy.Contracts.Tools.Levels;
using BIMproxy.Contracts.Tools.Links;
using BIMproxy.Contracts.Tools.Phases;
using BIMproxy.Contracts.Tools.Selection;
using BIMproxy.Contracts.Tools.Sheets;
using BIMproxy.Contracts.Tools.Views;
using BIMproxy.Contracts.Tools.Worksets;

namespace BIMproxy.Contracts.Tests;

public sealed class SerializationTests
{
    [Fact]
    public void List_levels_response_has_the_documented_shape()
    {
        var response = new ToolResponse<Page<LevelInfo>>(
            new Page<LevelInfo>([new LevelInfo(new ElementRef(311, "u-311"), new ModelText("L00", false), 0, true)], 1, null),
            new DocumentRef("abc", new ModelText("Model", false), true),
            "abc.e.3",
            UnitsInfo.MetresProject,
            ["document.title", "data.items[].name"],
            []);

        using IDisposable egress = ModelTextEgress.Enter(new ClearRenderer());
        string json = JsonSerializer.Serialize(response, ContractsJsonContext.Default.ToolResponsePageLevelInfo);

        json.Should().Be(
            "{\"data\":{\"items\":[{\"element\":{\"id\":311,\"uniqueId\":\"u-311\"},\"name\":\"L00\",\"elevation\":0,\"isBuildingStory\":true}],\"totalCount\":1}," +
            "\"document\":{\"documentId\":\"abc\",\"title\":\"Model\",\"isActive\":true}," +
            "\"modelVersion\":\"abc.e.3\",\"units\":{\"length\":\"m\",\"coordinates\":\"project\"}," +
            "\"untrustedFields\":[\"document.title\",\"data.items[].name\"],\"warnings\":[]}");
    }

    [Fact]
    public void List_grids_response_has_the_documented_shape()
    {
        var response = new ToolResponse<Page<GridInfo>>(
            new Page<GridInfo>([new GridInfo(new ElementRef(401, "u-401"), new ModelText("A", false, DataClass.Technical), false, 20)], 1, null),
            new DocumentRef("abc", new ModelText("Model", false, DataClass.FilePath), true),
            "abc.e.3",
            UnitsInfo.MetresProject,
            ["document.title", "data.items[].name"],
            []);

        using IDisposable egress = ModelTextEgress.Enter(new ClearRenderer());
        string json = JsonSerializer.Serialize(response, ContractsJsonContext.Default.ToolResponsePageGridInfo);

        json.Should().Be(
            "{\"data\":{\"items\":[{\"element\":{\"id\":401,\"uniqueId\":\"u-401\"},\"name\":\"A\",\"isCurved\":false,\"length\":20}],\"totalCount\":1}," +
            "\"document\":{\"documentId\":\"abc\",\"title\":\"Model\",\"isActive\":true}," +
            "\"modelVersion\":\"abc.e.3\",\"units\":{\"length\":\"m\",\"coordinates\":\"project\"}," +
            "\"untrustedFields\":[\"document.title\",\"data.items[].name\"],\"warnings\":[]}");
    }

    [Fact]
    public void List_phases_response_has_the_documented_shape()
    {
        var response = new ToolResponse<ListPhasesResult>(
            new ListPhasesResult([new PhaseInfo(new ElementRef(501, "u-501"), new ModelText("New Construction", false, DataClass.Technical), 1)], 1, null),
            new DocumentRef("abc", new ModelText("Model", false, DataClass.FilePath), true),
            "abc.e.3",
            null,
            ["document.title", "data.items[].name"],
            []);

        using IDisposable egress = ModelTextEgress.Enter(new ClearRenderer());
        string json = JsonSerializer.Serialize(response, ContractsJsonContext.Default.ToolResponseListPhasesResult);

        json.Should().Be(
            "{\"data\":{\"items\":[{\"element\":{\"id\":501,\"uniqueId\":\"u-501\"},\"name\":\"New Construction\",\"sequence\":1}],\"totalCount\":1}," +
            "\"document\":{\"documentId\":\"abc\",\"title\":\"Model\",\"isActive\":true}," +
            "\"modelVersion\":\"abc.e.3\"," +
            "\"untrustedFields\":[\"document.title\",\"data.items[].name\"],\"warnings\":[]}");
    }

    [Fact]
    public void List_worksets_response_has_the_documented_shape()
    {
        var response = new ToolResponse<Page<WorksetInfo>>(
            new Page<WorksetInfo>(
                [new WorksetInfo(0, "11111111-1111-1111-1111-111111111111", new ModelText("Workset1", false, DataClass.Technical), true, false, true, new ModelText("Alice", false, DataClass.Person))],
                1,
                null),
            new DocumentRef("abc", new ModelText("Model", false, DataClass.FilePath), true),
            "abc.e.3",
            null,
            ["document.title", "data.items[].name", "data.items[].owner"],
            []);

        using IDisposable egress = ModelTextEgress.Enter(new ClearRenderer());
        string json = JsonSerializer.Serialize(response, ContractsJsonContext.Default.ToolResponsePageWorksetInfo);

        json.Should().Be(
            "{\"data\":{\"items\":[{\"id\":0,\"uniqueId\":\"11111111-1111-1111-1111-111111111111\",\"name\":\"Workset1\",\"isOpen\":true,\"isEditable\":false,\"isDefault\":true,\"owner\":\"Alice\",\"kind\":\"user\"}],\"totalCount\":1}," +
            "\"document\":{\"documentId\":\"abc\",\"title\":\"Model\",\"isActive\":true}," +
            "\"modelVersion\":\"abc.e.3\"," +
            "\"untrustedFields\":[\"document.title\",\"data.items[].name\",\"data.items[].owner\"],\"warnings\":[]}");
    }

    [Fact]
    public void List_views_response_has_the_documented_shape()
    {
        var response = new ToolResponse<Page<ViewInfo>>(
            new Page<ViewInfo>(
                [
                    new ViewInfo(new ElementRef(601, "u-601"), new ModelText("Level 1", false, DataClass.Technical), "FloorPlan", false, new ElementRef(311, "u-311"), 100),
                    new ViewInfo(new ElementRef(602, "u-602"), new ModelText("Door Schedule", false, DataClass.Technical), "Schedule", false, null, null),
                ],
                2,
                null),
            new DocumentRef("abc", new ModelText("Model", false, DataClass.FilePath), true),
            "abc.e.3",
            null,
            ["document.title", "data.items[].name"],
            []);

        using IDisposable egress = ModelTextEgress.Enter(new ClearRenderer());
        string json = JsonSerializer.Serialize(response, ContractsJsonContext.Default.ToolResponsePageViewInfo);

        json.Should().Be(
            "{\"data\":{\"items\":[" +
            "{\"element\":{\"id\":601,\"uniqueId\":\"u-601\"},\"name\":\"Level 1\",\"viewType\":\"FloorPlan\",\"isTemplate\":false,\"level\":{\"id\":311,\"uniqueId\":\"u-311\"},\"scale\":100}," +
            "{\"element\":{\"id\":602,\"uniqueId\":\"u-602\"},\"name\":\"Door Schedule\",\"viewType\":\"Schedule\",\"isTemplate\":false}]," +
            "\"totalCount\":2}," +
            "\"document\":{\"documentId\":\"abc\",\"title\":\"Model\",\"isActive\":true}," +
            "\"modelVersion\":\"abc.e.3\"," +
            "\"untrustedFields\":[\"document.title\",\"data.items[].name\"],\"warnings\":[]}");
    }

    [Fact]
    public void List_sheets_response_has_the_documented_shape()
    {
        var response = new ToolResponse<Page<SheetListItem>>(
            new Page<SheetListItem>([new SheetListItem(new ElementRef(701, "u-701"), new ModelText("A-101", false, DataClass.Technical), new ModelText("Ground floor plan", false, DataClass.Technical), false, 2)], 1, null),
            new DocumentRef("abc", new ModelText("Model", false, DataClass.FilePath), true),
            "abc.e.3",
            null,
            ["document.title", "data.items[].number", "data.items[].name"],
            []);

        using IDisposable egress = ModelTextEgress.Enter(new ClearRenderer());
        string json = JsonSerializer.Serialize(response, ContractsJsonContext.Default.ToolResponsePageSheetListItem);

        json.Should().Be(
            "{\"data\":{\"items\":[{\"element\":{\"id\":701,\"uniqueId\":\"u-701\"},\"number\":\"A-101\",\"name\":\"Ground floor plan\",\"isPlaceholder\":false,\"placedViewCount\":2}],\"totalCount\":1}," +
            "\"document\":{\"documentId\":\"abc\",\"title\":\"Model\",\"isActive\":true}," +
            "\"modelVersion\":\"abc.e.3\"," +
            "\"untrustedFields\":[\"document.title\",\"data.items[].number\",\"data.items[].name\"],\"warnings\":[]}");
    }

    [Fact]
    public void Get_changes_since_response_has_the_documented_shape()
    {
        var response = new ToolResponse<ChangesSinceResult>(
            new ChangesSinceResult(
                [new ElementRef(801, "u-801")],
                [new ElementRef(802, "u-802")],
                [new DeletedElement(803)],
                [new ModelText("Create Level", false, DataClass.Technical)],
                "abc.e.1",
                "abc.e.3",
                3,
                null),
            new DocumentRef("abc", new ModelText("Model", false, DataClass.FilePath), true),
            "abc.e.3",
            null,
            ["document.title", "data.transactionNames[]"],
            []);

        using IDisposable egress = ModelTextEgress.Enter(new ClearRenderer());
        string json = JsonSerializer.Serialize(response, ContractsJsonContext.Default.ToolResponseChangesSinceResult);

        json.Should().Be(
            "{\"data\":{\"added\":[{\"id\":801,\"uniqueId\":\"u-801\"}],\"modified\":[{\"id\":802,\"uniqueId\":\"u-802\"}],\"deleted\":[{\"id\":803}],\"transactionNames\":[\"Create Level\"],\"fromVersion\":\"abc.e.1\",\"toVersion\":\"abc.e.3\",\"totalCount\":3}," +
            "\"document\":{\"documentId\":\"abc\",\"title\":\"Model\",\"isActive\":true}," +
            "\"modelVersion\":\"abc.e.3\"," +
            "\"untrustedFields\":[\"document.title\",\"data.transactionNames[]\"],\"warnings\":[]}");
    }

    [Fact]
    public void Get_changes_since_request_requires_model_version()
    {
        Action missing = () => JsonSerializer.Deserialize("{}", ContractsJsonContext.Default.GetChangesSinceRequest);
        missing.Should().Throw<JsonException>();

        GetChangesSinceRequest? parsed = JsonSerializer.Deserialize("{\"modelVersion\":\"abc.e.1\",\"limit\":25}", ContractsJsonContext.Default.GetChangesSinceRequest);
        parsed.Should().NotBeNull();
        parsed!.ModelVersion.Should().Be("abc.e.1");
        parsed.Limit.Should().Be(25);
        parsed.Cursor.Should().BeNull();
        parsed.DocumentId.Should().BeNull();
    }

    [Fact]
    public void List_views_request_deserializes_filters_and_defaults()
    {
        ListViewsRequest? empty = JsonSerializer.Deserialize("{}", ContractsJsonContext.Default.ListViewsRequest);
        empty.Should().NotBeNull();
        empty!.ViewType.Should().BeNull();
        empty.IncludeTemplates.Should().BeFalse();

        ListViewsRequest? filtered = JsonSerializer.Deserialize("{\"viewType\":\"FloorPlan\",\"includeTemplates\":true,\"limit\":50}", ContractsJsonContext.Default.ListViewsRequest);
        filtered.Should().NotBeNull();
        filtered!.ViewType.Should().Be("FloorPlan");
        filtered.IncludeTemplates.Should().BeTrue();
        filtered.Limit.Should().Be(50);
    }

    [Fact]
    public void List_links_response_has_the_documented_shape()
    {
        var response = new ToolResponse<Page<LinkInfo>>(
            new Page<LinkInfo>(
                [
                    new LinkInfo(
                        Kind: LinkKinds.Cad,
                        Instance: new ElementRef(910, "u-910"),
                        Name: new ModelText("site-plan.dwg", false, DataClass.FilePath, Aliases.File),
                        IsLinked: true,
                        ViewSpecific: true,
                        OwnerView: new ElementRef(601, "u-601")),
                    new LinkInfo(
                        Kind: LinkKinds.Cad,
                        Instance: new ElementRef(911, "u-911"),
                        Name: new ModelText("survey.dxf", false, DataClass.FilePath, Aliases.File),
                        IsLinked: false,
                        ViewSpecific: false,
                        OwnerView: null),
                    new LinkInfo(
                        Kind: LinkKinds.Revit,
                        Instance: new ElementRef(901, "u-901"),
                        Name: new ModelText("structure.rvt", false, DataClass.FilePath, Aliases.File),
                        Type: new ElementRef(900, "u-900"),
                        LoadState: "loaded",
                        IsNested: false,
                        Transform: new LinkTransform([10, 5, 2], [0.866025404, 0.5, 0], [-0.5, 0.866025404, 0], [0, 0, 1]),
                        SharedPositioning: false),
                ],
                3,
                null),
            new DocumentRef("abc", new ModelText("Model", false, DataClass.FilePath, Aliases.File), true),
            "abc.e.3",
            UnitsInfo.MetresProject,
            ["document.title", "data.items[].name"],
            []);

        using IDisposable egress = ModelTextEgress.Enter(new ClearRenderer());
        string json = JsonSerializer.Serialize(response, ContractsJsonContext.Default.ToolResponsePageLinkInfo);

        json.Should().Be(
            "{\"data\":{\"items\":[" +
            "{\"kind\":\"cad\",\"instance\":{\"id\":910,\"uniqueId\":\"u-910\"},\"name\":\"site-plan.dwg\",\"isLinked\":true,\"viewSpecific\":true,\"ownerView\":{\"id\":601,\"uniqueId\":\"u-601\"}}," +
            "{\"kind\":\"cad\",\"instance\":{\"id\":911,\"uniqueId\":\"u-911\"},\"name\":\"survey.dxf\",\"isLinked\":false,\"viewSpecific\":false}," +
            "{\"kind\":\"revit\",\"instance\":{\"id\":901,\"uniqueId\":\"u-901\"},\"name\":\"structure.rvt\",\"type\":{\"id\":900,\"uniqueId\":\"u-900\"},\"loadState\":\"loaded\",\"isNested\":false,\"transform\":{\"origin\":[10,5,2],\"basisX\":[0.866025404,0.5,0],\"basisY\":[-0.5,0.866025404,0],\"basisZ\":[0,0,1]},\"sharedPositioning\":false}]," +
            "\"totalCount\":3}," +
            "\"document\":{\"documentId\":\"abc\",\"title\":\"Model\",\"isActive\":true}," +
            "\"modelVersion\":\"abc.e.3\",\"units\":{\"length\":\"m\",\"coordinates\":\"project\"}," +
            "\"untrustedFields\":[\"document.title\",\"data.items[].name\"],\"warnings\":[]}");
    }

    [Fact]
    public void List_links_request_deserializes_kind_and_defaults()
    {
        ListLinksRequest? empty = JsonSerializer.Deserialize("{}", ContractsJsonContext.Default.ListLinksRequest);
        empty.Should().NotBeNull();
        empty!.Kind.Should().BeNull();
        empty.Limit.Should().BeNull();
        empty.Cursor.Should().BeNull();

        ListLinksRequest? revit = JsonSerializer.Deserialize("{\"kind\":\"revit\",\"limit\":20}", ContractsJsonContext.Default.ListLinksRequest);
        revit.Should().NotBeNull();
        revit!.Kind.Should().Be("revit");
        revit.Limit.Should().Be(20);

        ListLinksRequest? cad = JsonSerializer.Deserialize("{\"kind\":\"cad\"}", ContractsJsonContext.Default.ListLinksRequest);
        cad.Should().NotBeNull();
        cad!.Kind.Should().Be("cad");

        Action unknown = () => JsonSerializer.Deserialize("{\"kind\":\"revit\",\"extra\":true}", ContractsJsonContext.Default.ListLinksRequest);
        unknown.Should().Throw<JsonException>();
    }

    [Fact]
    public void Request_with_unknown_property_is_rejected()
    {
        string json = "{\"limit\":10,\"dropTables\":true}";

        Action act = () => JsonSerializer.Deserialize(json, ContractsJsonContext.Default.ListLevelsRequest);

        act.Should().Throw<JsonException>();
    }

    [Fact]
    public void Request_with_wrong_type_is_rejected()
    {
        Action act = () => JsonSerializer.Deserialize("{\"limit\":\"ten\"}", ContractsJsonContext.Default.ListLevelsRequest);

        act.Should().Throw<JsonException>();
    }

    [Fact]
    public void Empty_request_uses_defaults()
    {
        ListLevelsRequest? request = JsonSerializer.Deserialize("{}", ContractsJsonContext.Default.ListLevelsRequest);

        request.Should().NotBeNull();
        request!.Limit.Should().BeNull();
        request.Cursor.Should().BeNull();
        request.DocumentId.Should().BeNull();
    }

    [Fact]
    public void Model_text_is_a_plain_json_string()
    {
        using IDisposable egress = ModelTextEgress.Enter(new ClearRenderer());
        string json = JsonSerializer.Serialize(new DocumentRef("d", new ModelText("Say \"hi\"", false), false), ContractsJsonContext.Default.DocumentRef);

        json.Should().Contain("\"title\":\"Say \\u0022hi\\u0022\"");
    }

    [Fact]
    public void Model_text_detects_truncation_marker_on_read()
    {
        DocumentRef? read = JsonSerializer.Deserialize("{\"documentId\":\"d\",\"title\":\"abc" + ModelText.TruncationMarker + "\",\"isActive\":false}", ContractsJsonContext.Default.DocumentRef);

        read!.Title.IsTruncated.Should().BeTrue();
    }

    [Fact]
    public void Default_model_text_is_empty_not_null()
    {
        default(ModelText).Value.Should().BeEmpty();
    }

    [Fact]
    public void Json_rpc_message_round_trips()
    {
        var message = new JsonRpcMessage { Id = 7, Method = IpcProtocol.ToolsCallMethod, Params = JsonDocument.Parse("{\"a\":1}").RootElement };

        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(message, ContractsJsonContext.Default.JsonRpcMessage);
        JsonRpcMessage? back = JsonSerializer.Deserialize(bytes, ContractsJsonContext.Default.JsonRpcMessage);

        back!.Id.Should().Be(7);
        back.Method.Should().Be(IpcProtocol.ToolsCallMethod);
        back.Params!.Value.GetProperty("a").GetInt32().Should().Be(1);
        back.Jsonrpc.Should().Be("2.0");
    }

    [Fact]
    public void Progress_params_round_trips()
    {
        var progress = new ProgressParams("call-123", 200, 500);

        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(progress, ContractsJsonContext.Default.ProgressParams);
        ProgressParams? back = JsonSerializer.Deserialize(bytes, ContractsJsonContext.Default.ProgressParams);

        back.Should().Be(progress);
    }

    [Fact]
    public void Deeply_nested_json_is_rejected()
    {
        string json = "{\"jsonrpc\":\"2.0\",\"params\":" + new string('[', 200) + new string(']', 200) + "}";

        Action act = () => JsonSerializer.Deserialize(json, ContractsJsonContext.Default.JsonRpcMessage);

        act.Should().Throw<JsonException>();
    }

    [Fact]
    public void Get_element_response_has_the_documented_shape()
    {
        var response = new ToolResponse<GetElementResult>(
            new GetElementResult(
                [
                    new ElementInfo(
                        new ElementRef(1001, "u-1001"),
                        new CategoryRef("OST_Walls", new ModelText("Walls", false, DataClass.Technical)),
                        new ModelText("Generic - 200mm", false, DataClass.Technical),
                        200,
                        311,
                        IsElementType: false),
                    new ElementInfo(
                        new ElementRef(200, "u-200"),
                        new CategoryRef("OST_Walls", new ModelText("Walls", false, DataClass.Technical)),
                        new ModelText("Generic - 200mm", false, DataClass.Technical),
                        null,
                        null,
                        IsElementType: true),
                ],
                ["99999"],
                new Dictionary<string, QueryTypeInfo> { ["200"] = new(new ModelText("Generic - 200mm", false, DataClass.Technical), new ModelText("Basic Wall", false, DataClass.Technical)) },
                new Dictionary<string, QueryLevelInfo> { ["311"] = new(new ModelText("L01", false, DataClass.Technical)) }),
            new DocumentRef("abc", new ModelText("Model", false, DataClass.FilePath), true),
            "abc.e.3",
            null,
            ["document.title", "data.elements[].category.name", "data.elements[].name", "data.types.*.name"],
            []);

        using IDisposable egress = ModelTextEgress.Enter(new ClearRenderer());
        string json = JsonSerializer.Serialize(response, ContractsJsonContext.Default.ToolResponseGetElementResult);

        json.Should().Be(
            "{\"data\":{\"elements\":[" +
            "{\"element\":{\"id\":1001,\"uniqueId\":\"u-1001\"},\"category\":{\"builtIn\":\"OST_Walls\",\"name\":\"Walls\"},\"name\":\"Generic - 200mm\",\"typeId\":200,\"levelId\":311,\"isElementType\":false}," +
            "{\"element\":{\"id\":200,\"uniqueId\":\"u-200\"},\"category\":{\"builtIn\":\"OST_Walls\",\"name\":\"Walls\"},\"name\":\"Generic - 200mm\",\"isElementType\":true}]," +
            "\"notFound\":[\"99999\"],\"types\":{\"200\":{\"name\":\"Generic - 200mm\",\"familyName\":\"Basic Wall\"}},\"levels\":{\"311\":{\"name\":\"L01\"}}}," +
            "\"document\":{\"documentId\":\"abc\",\"title\":\"Model\",\"isActive\":true}," +
            "\"modelVersion\":\"abc.e.3\"," +
            "\"untrustedFields\":[\"document.title\",\"data.elements[].category.name\",\"data.elements[].name\",\"data.types.*.name\"],\"warnings\":[]}");
    }

    [Fact]
    public void Get_element_in_a_workshared_model_has_the_workset_and_the_ownership()
    {
        var info = new ElementInfo(
            new ElementRef(1001, "u-1001"),
            null,
            new ModelText("W-01", false, DataClass.Technical),
            null,
            null,
            IsElementType: false,
            WorksetId: 3,
            Worksharing: new ElementWorksharing(CheckoutStates.OwnedByOtherUser, new ModelText("Alice", false, DataClass.Person), CentralStates.Current));
        var result = new GetElementResult(
            [info],
            [],
            Worksets: new Dictionary<string, ElementWorksetInfo> { ["3"] = new(new ModelText("Shell", false, DataClass.Technical)) });

        using IDisposable egress = ModelTextEgress.Enter(new ClearRenderer());
        string json = JsonSerializer.Serialize(result, ContractsJsonContext.Default.GetElementResult);

        json.Should().Be(
            "{\"elements\":[{\"element\":{\"id\":1001,\"uniqueId\":\"u-1001\"},\"name\":\"W-01\",\"isElementType\":false,\"worksetId\":3," +
            "\"worksharing\":{\"checkout\":\"owned_by_other_user\",\"owner\":\"Alice\",\"central\":\"current\"}}]," +
            "\"notFound\":[],\"worksets\":{\"3\":{\"name\":\"Shell\"}}}");
    }

    [Fact]
    public void List_types_response_sends_each_category_once_and_no_unique_id()
    {
        var category = new CategoryRef("OST_Walls", new ModelText("Walls", false, DataClass.Technical));
        var response = new ToolResponse<ListTypesResult>(
            new ListTypesResult(
                [
                    new TypeInfo(new CompactElementRef(200), new ModelText("Generic - 200mm", false, DataClass.Technical), new ModelText("Basic Wall", false, DataClass.Technical), -2000011),
                    new TypeInfo(new CompactElementRef(201), new ModelText("Generic - 300mm", false, DataClass.Technical), new ModelText("Basic Wall", false, DataClass.Technical), -2000011),
                ],
                2,
                null,
                new Dictionary<string, CategoryRef> { ["-2000011"] = category }),
            new DocumentRef("abc", new ModelText("Model", false, DataClass.FilePath), true),
            "abc.e.3",
            null,
            [],
            []);

        using IDisposable egress = ModelTextEgress.Enter(new ClearRenderer());
        string json = JsonSerializer.Serialize(response, ContractsJsonContext.Default.ToolResponseListTypesResult);

        json.Should().Contain("\"items\":[{\"element\":{\"id\":200},\"name\":\"Generic - 200mm\",\"familyName\":\"Basic Wall\",\"categoryId\":-2000011}");
        json.Should().NotContain("uniqueId");
        json.Split("OST_Walls").Length.Should().Be(2, "the category is sent once, in the dictionary");
    }

    [Fact]
    public void Get_element_request_deserializes_ids_and_unique_ids()
    {
        GetElementRequest? byIds = JsonSerializer.Deserialize("{\"ids\":[101,202]}", ContractsJsonContext.Default.GetElementRequest);
        byIds.Should().NotBeNull();
        byIds!.Ids.Should().Equal(101L, 202L);
        byIds.UniqueIds.Should().BeNull();

        GetElementRequest? byUnique = JsonSerializer.Deserialize("{\"uniqueIds\":[\"u-1\",\"u-2\"]}", ContractsJsonContext.Default.GetElementRequest);
        byUnique.Should().NotBeNull();
        byUnique!.Ids.Should().BeNull();
        byUnique.UniqueIds.Should().Equal("u-1", "u-2");
    }

    [Fact]
    public void Get_parameters_response_has_the_documented_shape()
    {
        var response = new ToolResponse<Page<ParameterValue>>(
            new Page<ParameterValue>(
                [
                    new ParameterValue(
                        new ParameterRef("WALL_BASE_OFFSET", null, new ModelText("Base Offset", false, DataClass.Technical)),
                        ParameterStorageTypes.RealNumber,
                        ParameterData.FromDouble(0.25),
                        "autodesk.unit.unit:meters-1.0.1",
                        new ModelText("250", false, DataClass.Technical),
                        IsReadOnly: false,
                        IsShared: false,
                        IsInstance: true),
                    new ParameterValue(
                        new ParameterRef(null, "b1a2c3d4-1010-4a5b-8c9d-0e1f2a3b4c5d", new ModelText("BIMproxy Shared Tag", false, DataClass.Technical)),
                        ParameterStorageTypes.Text,
                        ParameterData.FromText(new ModelText("SP-WALL-01", false, DataClass.FreeText)),
                        null,
                        null,
                        IsReadOnly: false,
                        IsShared: true,
                        IsInstance: true),
                    new ParameterValue(
                        new ParameterRef("WALL_STRUCTURAL_SIGNIFICANT", null, new ModelText("Structural", false, DataClass.Technical)),
                        ParameterStorageTypes.WholeNumber,
                        ParameterData.FromInteger(0),
                        null,
                        new ModelText("No", false, DataClass.Technical),
                        IsReadOnly: false,
                        IsShared: false,
                        IsInstance: true),
                    new ParameterValue(
                        new ParameterRef("WALL_BASE_CONSTRAINT", null, new ModelText("Base Constraint", false, DataClass.Technical)),
                        ParameterStorageTypes.ElementId,
                        ParameterData.FromElement(new ElementRef(311, "u-311")),
                        null,
                        new ModelText("BIMproxy L00", false, DataClass.Technical),
                        IsReadOnly: false,
                        IsShared: false,
                        IsInstance: true),
                    new ParameterValue(
                        new ParameterRef("UNSET_PARAM", null, new ModelText("Unset", false, DataClass.Technical)),
                        ParameterStorageTypes.None,
                        null,
                        null,
                        null,
                        IsReadOnly: true,
                        IsShared: false,
                        IsInstance: false),
                ],
                5,
                null),
            new DocumentRef("abc", new ModelText("Model", false, DataClass.FilePath), true),
            "abc.e.3",
            UnitsInfo.MetresProject,
            ["document.title", "data.items[].parameter.name", "data.items[].value", "data.items[].displayValue"],
            []);

        using IDisposable egress = ModelTextEgress.Enter(new ClearRenderer());
        string json = JsonSerializer.Serialize(response, ContractsJsonContext.Default.ToolResponsePageParameterValue);

        json.Should().Be(
            "{\"data\":{\"items\":[" +
            "{\"parameter\":{\"builtIn\":\"WALL_BASE_OFFSET\",\"name\":\"Base Offset\"},\"storageType\":\"double\",\"value\":0.25,\"unit\":\"autodesk.unit.unit:meters-1.0.1\",\"displayValue\":\"250\",\"isReadOnly\":false,\"isShared\":false,\"isInstance\":true}," +
            "{\"parameter\":{\"sharedGuid\":\"b1a2c3d4-1010-4a5b-8c9d-0e1f2a3b4c5d\",\"name\":\"BIMproxy Shared Tag\"},\"storageType\":\"string\",\"value\":\"SP-WALL-01\",\"isReadOnly\":false,\"isShared\":true,\"isInstance\":true}," +
            "{\"parameter\":{\"builtIn\":\"WALL_STRUCTURAL_SIGNIFICANT\",\"name\":\"Structural\"},\"storageType\":\"integer\",\"value\":0,\"displayValue\":\"No\",\"isReadOnly\":false,\"isShared\":false,\"isInstance\":true}," +
            "{\"parameter\":{\"builtIn\":\"WALL_BASE_CONSTRAINT\",\"name\":\"Base Constraint\"},\"storageType\":\"elementId\",\"value\":{\"id\":311,\"uniqueId\":\"u-311\"},\"displayValue\":\"BIMproxy L00\",\"isReadOnly\":false,\"isShared\":false,\"isInstance\":true}," +
            "{\"parameter\":{\"builtIn\":\"UNSET_PARAM\",\"name\":\"Unset\"},\"storageType\":\"none\",\"isReadOnly\":true,\"isShared\":false,\"isInstance\":false}]," +
            "\"totalCount\":5}," +
            "\"document\":{\"documentId\":\"abc\",\"title\":\"Model\",\"isActive\":true}," +
            "\"modelVersion\":\"abc.e.3\",\"units\":{\"length\":\"m\",\"coordinates\":\"project\"}," +
            "\"untrustedFields\":[\"document.title\",\"data.items[].parameter.name\",\"data.items[].value\",\"data.items[].displayValue\"],\"warnings\":[]}");
    }

    [Fact]
    public void Parameter_data_string_is_fail_closed_outside_egress_and_never_leaks_via_to_string()
    {
        ParameterData textData = ParameterData.FromText(new ModelText("Secret client note", false, DataClass.FreeText));
        var paramValue = new ParameterValue(
            new ParameterRef("ALL_MODEL_INSTANCE_COMMENTS", null, new ModelText("Comments", false, DataClass.Technical)),
            ParameterStorageTypes.Text,
            textData,
            null,
            null,
            false,
            false,
            true);

        textData.ToString().Should().NotContain("Secret client note");

        Action act = () => _ = JsonSerializer.Serialize(paramValue, ContractsJsonContext.Default.ParameterValue);
        act.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void Get_parameters_request_requires_id()
    {
        Action missing = () => JsonSerializer.Deserialize("{}", ContractsJsonContext.Default.GetParametersRequest);
        missing.Should().Throw<JsonException>();

        GetParametersRequest? parsed = JsonSerializer.Deserialize(
            "{\"id\":1001,\"parameters\":[\"WALL_BASE_OFFSET\",\"Base Offset\"],\"includeType\":true,\"limit\":20}",
            ContractsJsonContext.Default.GetParametersRequest);
        parsed.Should().NotBeNull();
        parsed!.Id.Should().Be(1001L);
        parsed.Parameters.Should().Equal("WALL_BASE_OFFSET", "Base Offset");
        parsed.IncludeType.Should().BeTrue();
        parsed.Limit.Should().Be(20);
    }

    [Fact]
    public void Get_selection_response_has_the_documented_shape()
    {
        var response = new ToolResponse<SelectionResult>(
            new SelectionResult([new ElementRef(1001, "u-1001"), new ElementRef(1002, "u-1002")], 2, null),
            new DocumentRef("abc", new ModelText("Model", false, DataClass.FilePath), true),
            "abc.e.3",
            null,
            ["document.title"],
            []);

        using IDisposable egress = ModelTextEgress.Enter(new ClearRenderer());
        string json = JsonSerializer.Serialize(response, ContractsJsonContext.Default.ToolResponseSelectionResult);

        json.Should().Be(
            "{\"data\":{\"items\":[{\"id\":1001,\"uniqueId\":\"u-1001\"},{\"id\":1002,\"uniqueId\":\"u-1002\"}],\"count\":2}," +
            "\"document\":{\"documentId\":\"abc\",\"title\":\"Model\",\"isActive\":true}," +
            "\"modelVersion\":\"abc.e.3\"," +
            "\"untrustedFields\":[\"document.title\"],\"warnings\":[]}");
    }

    [Fact]
    public void Set_selection_request_requires_ids_and_response_has_the_documented_shape()
    {
        Action missing = () => JsonSerializer.Deserialize("{}", ContractsJsonContext.Default.SetSelectionRequest);
        missing.Should().Throw<JsonException>();

        SetSelectionRequest? parsed = JsonSerializer.Deserialize("{\"ids\":[1001,1002]}", ContractsJsonContext.Default.SetSelectionRequest);
        parsed.Should().NotBeNull();
        parsed!.Ids.Should().Equal(1001L, 1002L);

        var response = new ToolResponse<SetSelectionResult>(
            new SetSelectionResult(2),
            new DocumentRef("abc", new ModelText("Model", false, DataClass.FilePath), true),
            "abc.e.3",
            null,
            ["document.title"],
            []);

        using IDisposable egress = ModelTextEgress.Enter(new ClearRenderer());
        string json = JsonSerializer.Serialize(response, ContractsJsonContext.Default.ToolResponseSetSelectionResult);

        json.Should().Be(
            "{\"data\":{\"count\":2}," +
            "\"document\":{\"documentId\":\"abc\",\"title\":\"Model\",\"isActive\":true}," +
            "\"modelVersion\":\"abc.e.3\"," +
            "\"untrustedFields\":[\"document.title\"],\"warnings\":[]}");
    }

    [Fact]
    public void Get_element_geometry_request_requires_ids_and_deserializes_options()
    {
        Action missing = () => JsonSerializer.Deserialize("{}", ContractsJsonContext.Default.GetElementGeometryRequest);
        missing.Should().Throw<JsonException>();

        GetElementGeometryRequest? defaults = JsonSerializer.Deserialize("{\"ids\":[101,102]}", ContractsJsonContext.Default.GetElementGeometryRequest);
        defaults.Should().NotBeNull();
        defaults!.Ids.Should().Equal(101L, 102L);
        defaults.Frame.Should().BeNull();
        defaults.Detail.Should().BeNull();
        defaults.MaxCurvesPerElement.Should().BeNull();

        GetElementGeometryRequest? full = JsonSerializer.Deserialize(
            "{\"ids\":[101],\"frame\":\"shared\",\"detail\":\"curves\",\"maxCurvesPerElement\":50}",
            ContractsJsonContext.Default.GetElementGeometryRequest);
        full.Should().NotBeNull();
        full!.Frame.Should().Be("shared");
        full.Detail.Should().Be("curves");
        full.MaxCurvesPerElement.Should().Be(50);

        Action unknown = () => JsonSerializer.Deserialize("{\"ids\":[101],\"meshes\":true}", ContractsJsonContext.Default.GetElementGeometryRequest);
        unknown.Should().Throw<JsonException>();
    }

    [Fact]
    public void Get_element_geometry_response_has_the_documented_shape_with_explicit_null_geometry()
    {
        var response = new ToolResponse<GetElementGeometryResult>(
            new GetElementGeometryResult(
                CoordinateFrames.Project,
                GeometryUnits.MetresProjectNorth,
                [
                    new ElementGeometryItem(
                        new ElementRef(1001, "u-1001"),
                        new ElementGeometrySummary(
                            Box: new BoundingBox3D(new Point3D(0, 0, 0), new Point3D(6, 0.2, 3)),
                            Location: new LocationSummary(
                                GeometryLocationKinds.Curve,
                                Curve: new CurveSummary(CurveKinds.Line, Points: [new Point3D(0, 0.1, 0), new Point3D(6, 0.1, 0)])),
                            Curves:
                            [
                                new CurveSummary(CurveKinds.Line, Points: [new Point3D(0, 0, 0), new Point3D(6, 0, 0)]),
                                new CurveSummary(CurveKinds.Arc, Center: new Point3D(1, 2, 0), Radius: 3, Start: new Point3D(4, 2, 0), End: new Point3D(1, 5, 0)),
                            ],
                            Truncated: true)),
                    new ElementGeometryItem(
                        new ElementRef(311, "u-311"),
                        Geometry: null,
                        Reason: GeometryUnavailableReasons.NoGeometry),
                ],
                [99999L]),
            new DocumentRef("abc", new ModelText("Model", false, DataClass.FilePath), true),
            "abc.e.3",
            UnitsInfo.MetresProject,
            ["document.title"],
            [new ToolWarning(GetElementGeometryTool.TruncatedWarningCode, "1 element(s) exceeded maxCurvesPerElement (2) and had their curves truncated.")]);

        using IDisposable egress = ModelTextEgress.Enter(new ClearRenderer());
        string json = JsonSerializer.Serialize(response, ContractsJsonContext.Default.ToolResponseGetElementGeometryResult);

        json.Should().Be(
            "{\"data\":{\"frame\":\"project\",\"units\":{\"length\":\"m\",\"angle\":\"deg\",\"angleReference\":\"project_north\"}," +
            "\"elements\":[" +
            "{\"element\":{\"id\":1001,\"uniqueId\":\"u-1001\"},\"geometry\":{" +
            "\"box\":{\"min\":{\"x\":0,\"y\":0,\"z\":0},\"max\":{\"x\":6,\"y\":0.2,\"z\":3}}," +
            "\"location\":{\"kind\":\"curve\",\"curve\":{\"kind\":\"line\",\"points\":[{\"x\":0,\"y\":0.1,\"z\":0},{\"x\":6,\"y\":0.1,\"z\":0}]}}," +
            "\"curves\":[" +
            "{\"kind\":\"line\",\"points\":[{\"x\":0,\"y\":0,\"z\":0},{\"x\":6,\"y\":0,\"z\":0}]}," +
            "{\"kind\":\"arc\",\"center\":{\"x\":1,\"y\":2,\"z\":0},\"radius\":3,\"start\":{\"x\":4,\"y\":2,\"z\":0},\"end\":{\"x\":1,\"y\":5,\"z\":0}}]," +
            "\"truncated\":true}}," +
            "{\"element\":{\"id\":311,\"uniqueId\":\"u-311\"},\"geometry\":null,\"reason\":\"no_geometry\"}]," +
            "\"notFound\":[99999]}," +
            "\"document\":{\"documentId\":\"abc\",\"title\":\"Model\",\"isActive\":true}," +
            "\"modelVersion\":\"abc.e.3\",\"units\":{\"length\":\"m\",\"coordinates\":\"project\"}," +
            "\"untrustedFields\":[\"document.title\"]," +
            "\"warnings\":[{\"code\":\"geometry_truncated\",\"message\":\"1 element(s) exceeded maxCurvesPerElement (2) and had their curves truncated.\"}]}");
    }

    [Fact]
    public void Get_element_geometry_request_accepts_faces_detail_and_a_face_limit()
    {
        GetElementGeometryRequest? request = JsonSerializer.Deserialize(
            "{\"ids\":[101],\"detail\":\"faces\",\"maxFacesPerElement\":400}",
            ContractsJsonContext.Default.GetElementGeometryRequest);

        request!.Detail.Should().Be(GeometryDetailLevels.Faces);
        request.MaxFacesPerElement.Should().Be(400);

        JsonSerializer.Deserialize("{\"ids\":[101]}", ContractsJsonContext.Default.GetElementGeometryRequest)!
            .MaxFacesPerElement.Should().BeNull();
    }

    [Fact]
    public void Get_element_geometry_faces_are_compact_and_keep_a_default_element_under_6_kb()
    {
        var plane = new FaceSummary(
            FaceKinds.Plane, 123.457, -1.235, 12.346,
            Origin: [-12.346, -12.346, -12.346],
            Normal: [-0.7071, -0.7071, 0.0001],
            SlopeDegrees: 89.9999);
        var cylinder = new FaceSummary(
            FaceKinds.Cylinder, 12.346, 0, 3,
            AxisOrigin: [-12.346, -12.346, -12.346],
            AxisDirection: [0, 0, 1],
            Radius: 12.346);
        FaceSummary[] faces = Enumerable.Range(0, 40).Select(i => i % 2 == 0 ? plane : cylinder).ToArray();
        var element = new ElementGeometryItem(
            new ElementRef(1001, "00000000-0000-0000-0000-000000000000-0000ffff"),
            new ElementGeometrySummary(
                Box: new BoundingBox3D(new Point3D(-123.4567, -123.4567, -12.3456), new Point3D(123.4567, 123.4567, 12.3456)),
                Solids: 12,
                Volume: 1234.5678,
                ZMin: -12.3456,
                ZMax: 12.3456,
                Faces: faces,
                FaceCount: 4000,
                SmallFacesSkipped: 30,
                Truncated: true));

        string json = JsonSerializer.Serialize(element, ContractsJsonContext.Default.ElementGeometryItem);

        json.Length.Should().BeLessThan(6 * 1024);
        json.Should().Contain("\"origin\":[-12.346,-12.346,-12.346]").And.Contain("\"slopeDegrees\":89.9999").And.Contain("\"radius\":12.346");
    }

    [Fact]
    public void Get_element_geometry_summary_without_faces_serializes_as_in_0_3()
    {
        var summary = new ElementGeometrySummary(Box: new BoundingBox3D(new Point3D(0, 0, 0), new Point3D(1, 1, 1)));

        string json = JsonSerializer.Serialize(summary, ContractsJsonContext.Default.ElementGeometrySummary);

        json.Should().Be("{\"box\":{\"min\":{\"x\":0,\"y\":0,\"z\":0},\"max\":{\"x\":1,\"y\":1,\"z\":1}}}");
    }

    [Fact]
    public void Get_model_overview_request_accepts_optional_document_id_and_rejects_unknown_properties()
    {
        GetModelOverviewRequest? empty = JsonSerializer.Deserialize("{}", ContractsJsonContext.Default.GetModelOverviewRequest);
        empty.Should().NotBeNull();
        empty!.DocumentId.Should().BeNull();

        GetModelOverviewRequest? targeted = JsonSerializer.Deserialize("{\"documentId\":\"abc123\"}", ContractsJsonContext.Default.GetModelOverviewRequest);
        targeted.Should().NotBeNull();
        targeted!.DocumentId.Should().Be("abc123");

        Action unknown = () => JsonSerializer.Deserialize("{\"includeTemplates\":true}", ContractsJsonContext.Default.GetModelOverviewRequest);
        unknown.Should().Throw<JsonException>();
    }

    [Fact]
    public void Get_model_overview_grids_and_types_serialize_compactly_and_a_curved_grid_has_no_points()
    {
        var result = new ModelOverviewResult(
            Document: null,
            Coordinates: null,
            Levels: null,
            Phases: null,
            Worksharing: null,
            Links: null,
            ElementCounts: null,
            Views: null,
            Sheets: null,
            Rules: null,
            Grids: new OverviewGrids(
                2,
                [
                    new OverviewGridItem(new ElementRef(5, "g5"), new ModelText("A", false, DataClass.Technical), [0.0, 1.5], [10.0, 1.5]),
                    new OverviewGridItem(new ElementRef(6, "g6"), new ModelText("C", false, DataClass.Technical), Curved: true),
                ],
                false),
            Types:
            [
                new OverviewTypeGroup(
                    new CategoryRef("OST_Walls", new ModelText("Walls", false, DataClass.Technical)),
                    [new OverviewTypeItem(900, new ModelText("Generic - 200mm", false, DataClass.Technical), 3)],
                    true),
            ]);

        var response = new ToolResponse<ModelOverviewResult>(
            result,
            new DocumentRef("abc", new ModelText("Model", false, DataClass.FilePath, Aliases.File), true),
            "abc.e.3",
            UnitsInfo.MetresProject,
            GetModelOverviewTool.Descriptor.UntrustedFields,
            []);
        using IDisposable egress = ModelTextEgress.Enter(new ClearRenderer());
        string json = JsonSerializer.Serialize(response, ContractsJsonContext.Default.ToolResponseModelOverviewResult);

        json.Should().Contain(
            "\"data\":{\"grids\":{\"count\":2,\"items\":[{\"element\":{\"id\":5,\"uniqueId\":\"g5\"},\"name\":\"A\",\"start\":[0,1.5],\"end\":[10,1.5]}," +
            "{\"element\":{\"id\":6,\"uniqueId\":\"g6\"},\"name\":\"C\",\"curved\":true}],\"truncated\":false}," +
            "\"types\":[{\"category\":{\"builtIn\":\"OST_Walls\",\"name\":\"Walls\"},\"items\":[{\"id\":900,\"name\":\"Generic - 200mm\",\"count\":3}],\"truncated\":true}]}");
    }

    [Fact]
    public void Get_model_overview_response_has_the_documented_shape_for_project_and_family()
    {
        var projectResponse = new ToolResponse<ModelOverviewResult>(
            new ModelOverviewResult(
                Document: new OverviewDocument(
                    DocumentKindNames.Project,
                    "2027",
                    IsWorkshared: false,
                    IsModified: false,
                    new DocumentLengthUnit("autodesk.unit.unit:millimeters-1.0.1", "mm")),
                Coordinates: new DocumentCoordinates(
                    new DocumentPoint(0, 0, 10),
                    new DocumentPoint(-186.6025, -123.2051, -5),
                    30,
                    SharedCoordinatesAcquired: true),
                Levels: new OverviewLevels(
                    Count: 1,
                    LowestElevation: -10,
                    HighestElevation: -10,
                    Items: [new OverviewLevelItem(new ElementRef(311, "u-311"), new ModelText("L00", false, DataClass.Technical), -10)],
                    Truncated: false),
                Phases: new OverviewPhases(
                    Count: 2,
                    Items:
                    [
                        new ModelText("Existing", false, DataClass.Technical),
                        new ModelText("New Construction", false, DataClass.Technical),
                    ],
                    Truncated: false),
                Worksharing: new OverviewWorksharing(OverviewWorksharingStatus.NotWorkshared),
                Links: new OverviewLinks(new OverviewRevitLinkCounts(1, 0), 2),
                ElementCounts: [new OverviewCategoryCount(new CategoryRef("OST_Walls", new ModelText("Walls", false, DataClass.Technical)), 3)],
                Views: new OverviewViews(Total: 10, Plans: 5, Sections: 1, Elevations: 2, ThreeD: 1, Schedules: 1, Drafting: 0, Legends: 0),
                Sheets: 2,
                Rules: new OverviewRules(Present: false)),
            new DocumentRef("abc", new ModelText("Model", false, DataClass.FilePath, Aliases.File), true),
            "abc.e.3",
            UnitsInfo.MetresProject,
            GetModelOverviewTool.Descriptor.UntrustedFields,
            []);

        var familyResponse = new ToolResponse<ModelOverviewResult>(
            new ModelOverviewResult(
                Document: new OverviewDocument(
                    DocumentKindNames.Family,
                    "2027",
                    IsWorkshared: false,
                    IsModified: false,
                    new DocumentLengthUnit("autodesk.unit.unit:millimeters-1.0.1", "mm")),
                Coordinates: null,
                Levels: new OverviewLevels(0, null, null, [], false),
                Phases: null,
                Worksharing: null,
                Links: null,
                ElementCounts: [],
                Views: null,
                Sheets: null,
                Rules: null),
            new DocumentRef("fam", new ModelText("Door", false, DataClass.FilePath, Aliases.File), true),
            "fam.e.1",
            UnitsInfo.MetresProject,
            GetModelOverviewTool.Descriptor.UntrustedFields,
            [new ToolWarning(GetModelOverviewTool.FamilyDocumentWarningCode, "This is a family document: only document, levels and elementCounts are returned.")]);

        using IDisposable egress = ModelTextEgress.Enter(new ClearRenderer());
        string projectJson = JsonSerializer.Serialize(projectResponse, ContractsJsonContext.Default.ToolResponseModelOverviewResult);
        string familyJson = JsonSerializer.Serialize(familyResponse, ContractsJsonContext.Default.ToolResponseModelOverviewResult);

        projectJson.Should().Be(
            "{\"data\":{\"document\":{\"kind\":\"project\",\"savedInRevitVersion\":\"2027\",\"isWorkshared\":false,\"isModified\":false,\"lengthUnit\":{\"lengthUnitId\":\"autodesk.unit.unit:millimeters-1.0.1\",\"lengthSymbol\":\"mm\"}}," +
            "\"coordinates\":{\"projectBasePoint\":{\"x\":0,\"y\":0,\"z\":10},\"surveyPoint\":{\"x\":-186.6025,\"y\":-123.2051,\"z\":-5},\"angleToTrueNorth\":30,\"sharedCoordinatesAcquired\":true}," +
            "\"levels\":{\"count\":1,\"lowestElevation\":-10,\"highestElevation\":-10,\"items\":[{\"element\":{\"id\":311,\"uniqueId\":\"u-311\"},\"name\":\"L00\",\"elevation\":-10}],\"truncated\":false}," +
            "\"phases\":{\"count\":2,\"items\":[\"Existing\",\"New Construction\"],\"truncated\":false}," +
            "\"worksharing\":{\"status\":\"notWorkshared\"}," +
            "\"links\":{\"revit\":{\"loaded\":1,\"notLoaded\":0},\"cad\":2}," +
            "\"elementCounts\":[{\"category\":{\"builtIn\":\"OST_Walls\",\"name\":\"Walls\"},\"count\":3}]," +
            "\"views\":{\"total\":10,\"plans\":5,\"sections\":1,\"elevations\":2,\"threeD\":1,\"schedules\":1,\"drafting\":0,\"legends\":0}," +
            "\"sheets\":2,\"rules\":{\"present\":false}}," +
            "\"document\":{\"documentId\":\"abc\",\"title\":\"Model\",\"isActive\":true}," +
            "\"modelVersion\":\"abc.e.3\",\"units\":{\"length\":\"m\",\"coordinates\":\"project\"}," +
            "\"untrustedFields\":[\"document.title\",\"data.levels.items[].name\",\"data.rules.errors[]\",\"data.rules.guidance\",\"data.grids.items[].name\",\"data.types[].category.name\",\"data.types[].items[].name\",\"data.phases.items[]\",\"data.elementCounts[].category.name\"],\"warnings\":[]}");

        familyJson.Should().Be(
            "{\"data\":{\"document\":{\"kind\":\"family\",\"savedInRevitVersion\":\"2027\",\"isWorkshared\":false,\"isModified\":false,\"lengthUnit\":{\"lengthUnitId\":\"autodesk.unit.unit:millimeters-1.0.1\",\"lengthSymbol\":\"mm\"}}," +
            "\"levels\":{\"count\":0,\"items\":[],\"truncated\":false}," +
            "\"elementCounts\":[]}," +
            "\"document\":{\"documentId\":\"fam\",\"title\":\"Door\",\"isActive\":true}," +
            "\"modelVersion\":\"fam.e.1\",\"units\":{\"length\":\"m\",\"coordinates\":\"project\"}," +
            "\"untrustedFields\":[\"document.title\",\"data.levels.items[].name\",\"data.rules.errors[]\",\"data.rules.guidance\",\"data.grids.items[].name\",\"data.types[].category.name\",\"data.types[].items[].name\",\"data.phases.items[]\",\"data.elementCounts[].category.name\"]," +
            "\"warnings\":[{\"code\":\"family_document\",\"message\":\"This is a family document: only document, levels and elementCounts are returned.\"}]}");
    }

    [Fact]
    public void Value_change_and_undo_availability_serialize_and_protect_model_text()
    {
        var change = new ValueChange(
            1001,
            "name",
            ParameterData.FromText(new ModelText("Secret Before", false, DataClass.FreeText)),
            ParameterData.FromText(new ModelText("Secret After", false, DataClass.FreeText)));

        Action outsideEgress = () => _ = JsonSerializer.Serialize(change, ContractsJsonContext.Default.ValueChange);
        outsideEgress.Should().Throw<InvalidOperationException>();

        using IDisposable egress = ModelTextEgress.Enter(new ClearRenderer());
        string changeJson = JsonSerializer.Serialize(change, ContractsJsonContext.Default.ValueChange);
        changeJson.Should().Be("{\"elementId\":1001,\"field\":\"name\",\"before\":\"Secret Before\",\"after\":\"Secret After\"}");

        string unavailableJson = JsonSerializer.Serialize(
            UndoAvailability.Unavailable(UndoUnavailableReasons.NotYetSupported),
            ContractsJsonContext.Default.UndoAvailability);
        unavailableJson.Should().Be("{\"available\":false,\"reason\":\"not_yet_supported\"}");

        string availableJson = JsonSerializer.Serialize(
            UndoAvailability.ForCall("call-42"),
            ContractsJsonContext.Default.UndoAvailability);
        availableJson.Should().Be("{\"available\":true,\"callId\":\"call-42\"}");
    }

    [Fact]
    public void Error_codes_and_model_text_input_attribute_are_defined()
    {
        ErrorCodes.ConfirmationRequired.Should().Be("confirmation_required");
        ErrorCodes.ConfirmationDeclined.Should().Be("confirmation_declined");
        ErrorCodes.RevitFailure.Should().Be("revit_failure");
        ErrorCodes.UndoConflict.Should().Be("undo_conflict");
        ErrorCodes.CircuitOpen.Should().Be("circuit_open");

        typeof(ModelTextInputAttribute).Should().BeDecoratedWith<AttributeUsageAttribute>();
    }

    private sealed class ClearRenderer : IModelTextRenderer
    {
        public string Render(ModelText text) => text.Value;
    }
}
