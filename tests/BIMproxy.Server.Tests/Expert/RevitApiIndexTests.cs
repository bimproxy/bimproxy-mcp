// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Expert;
using BIMproxy.Core;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Privacy;
using BIMproxy.Server.Expert;
using BIMproxy.Server.Expert.Api;
using BIMproxy.Server.Revit;
using BIMproxy.Server.Tools;
using BIMproxy.Transport.Discovery;
using Microsoft.Extensions.Logging.Abstractions;

namespace BIMproxy.Server.Tests.Expert;

/// <summary>The Revit API look-up, on the Revit 2027 reference assemblies of the NuGet package the build uses (no Revit running).</summary>
public sealed class RevitApiIndexTests
{
    private static readonly Lazy<RevitApiIndex> Shared = new(() => RevitApiIndex.Create(ScriptTestReferences.Get(), 2027));

    private static RevitApiIndex Index => Shared.Value;

    private static DescribeRevitApiResult Ask(string kind, string query, string? nameContains = null, string? cursor = null, RevitApiIndex? index = null) =>
        (index ?? Index).Answer(new DescribeRevitApiRequest { Kind = kind, Query = query, NameContains = nameContains, Cursor = cursor }).Data;

    private static int Size(DescribeRevitApiResult data) => JsonSerializer.Serialize(data, ContractsJsonContext.Default.DescribeRevitApiResult).Length;

    [Fact]
    public void Type_describes_Wall_from_the_metadata_and_the_documentation()
    {
        DescribeRevitApiResult result = Ask("type", "Wall");

        result.RevitYear.Should().Be(2027);
        ApiTypeInfo type = result.Type!;
        type.FullName.Should().Be("Autodesk.Revit.DB.Wall");
        type.Kind.Should().Be("class");
        type.BaseTypes.Should().StartWith(["HostObject", "Element"]);
        type.Summary.Should().NotBeNullOrWhiteSpace();
        type.Members.Methods.Should().BeGreaterThan(5);
        type.Members.Properties.Should().BeGreaterThan(3);
        type.IsObsolete.Should().BeFalse();
    }

    [Fact]
    public void Type_accepts_the_full_name_in_any_case_and_reports_the_other_types_of_the_same_name()
    {
        Ask("type", "autodesk.revit.db.wall").Type!.FullName.Should().Be("Autodesk.Revit.DB.Wall");

        ApiTypeInfo document = Ask("type", "Document").Type!;
        document.FullName.Should().Be("Autodesk.Revit.DB.Document", "the document of the model wins over the creation factory");
        document.Other.Should().Contain("Autodesk.Revit.Creation.Document");
    }

    [Fact]
    public void Type_of_an_enum_and_a_ui_type_are_found()
    {
        ApiTypeInfo category = Ask("type", "BuiltInCategory").Type!;
        category.Kind.Should().Be("enum");
        category.Members.Fields.Should().BeGreaterThan(500);
        Ask("type", "TaskDialog").Type!.FullName.Should().Be("Autodesk.Revit.UI.TaskDialog");
    }

    [Fact]
    public void Members_of_Wall_filtered_by_Create_group_the_overloads_with_parameter_names()
    {
        DescribeRevitApiResult result = Ask("members", "Wall", "Create");

        result.Owner.Should().Be("Autodesk.Revit.DB.Wall");
        ApiMemberGroup create = result.Members!.Single(m => m.Name == "Create");
        create.Signatures.Should().HaveCountGreaterThanOrEqualTo(4);
        create.Signatures.Should().Contain("static Wall Create(Document document, Curve curve, ElementId levelId, bool structural)");
        create.Signatures.Should().Contain(s => s.Contains("Curve curve, ElementId wallTypeId, ElementId levelId, double height, double offset, bool flip, bool structural", StringComparison.Ordinal));
        create.Signatures.Should().Contain(s => s.Contains("IList<Curve> profile", StringComparison.Ordinal));
        create.Summary.Should().NotBeNullOrWhiteSpace();
        result.Members!.Should().OnlyContain(m => m.Name.Contains("Create", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Members_shows_properties_with_their_accessors_and_constructors_under_the_type_name()
    {
        ApiMemberGroup[] xyz = Ask("members", "XYZ").Members!.ToArray();

        xyz.Single(m => m.Name == "BasisZ").Signatures.Should().Equal("static XYZ BasisZ { get; }");
        xyz.Single(m => m.Name == "X").Signatures.Should().Equal("double X { get; }");
        xyz.Single(m => m.Name == "XYZ").Signatures.Should().Contain("XYZ(double x, double y, double z)");
        xyz.Select(m => m.Name).Should().NotContain(["get_X", ".ctor"]);
    }

    [Fact]
    public void Members_filter_matches_without_case_and_a_miss_is_an_empty_page()
    {
        Ask("members", "Wall", "attach").Members!.Select(m => m.Name).Should().Contain(["AddAttachment", "RemoveAttachment"]);

        DescribeRevitApiResult none = Ask("members", "Wall", "NoSuchMemberAnywhere");
        none.Members.Should().BeEmpty();
        none.TotalCount.Should().Be(0);
        none.NextCursor.Should().BeNull();
    }

    [Fact]
    public void Obsolete_members_are_marked()
    {
        ApiTypeInfo creation = Ask("type", "Autodesk.Revit.Creation.Document").Type!;
        creation.Members.Obsolete.Should().BePositive();

        DescribeRevitApiResult members = Ask("members", "Autodesk.Revit.Creation.Document");
        members.Members!.Count(m => m.IsObsolete).Should().BeGreaterThan(0);
    }

    [Fact]
    public void Search_finds_the_types_and_members_whose_name_has_the_words()
    {
        DescribeRevitApiResult result = Ask("search", "attachment");

        result.TotalCount.Should().BeGreaterThan(20);
        result.Matches!.Should().Contain(m => m.Name == "Autodesk.Revit.DB.ColumnAttachment" && m.Kind == "type");
        result.Matches!.Should().Contain(m => m.Name == "Wall.AddAttachment" && m.Kind == "method");
        result.Matches!.Should().OnlyContain(m => m.Name.Contains("attachment", StringComparison.OrdinalIgnoreCase));
        result.Matches!.Count.Should().BeLessThanOrEqualTo(RevitApiIndex.SearchPerPage);
    }

    [Fact]
    public void Search_with_several_words_needs_all_of_them_and_a_member_matches_by_its_own_name()
    {
        DescribeRevitApiResult result = Ask("search", "wall attach");

        result.Matches!.Select(m => m.Name).Should().Contain(["Wall.AddAttachment", "Wall.RemoveAttachment"]);
        result.Matches!.Should().OnlyContain(m => m.Name.Contains("wall", StringComparison.OrdinalIgnoreCase) && m.Name.Contains("attach", StringComparison.OrdinalIgnoreCase));

        // A member does not match because of its type name alone.
        Ask("search", "ColumnAttachment").Matches!.Should().NotContain(m => m.Name == "ColumnAttachment.Dispose");
    }

    [Fact]
    public void An_unknown_type_answers_with_the_five_closest_names()
    {
        BimproxyException error = Assert.Throws<BimproxyException>(() => Ask("type", "Wal"));

        error.Code.Should().Be(ErrorCodes.InvalidArguments);
        error.Hint.Should().Contain("Autodesk.Revit.DB.Wall");
        string closest = error.Hint!.Split("The five closest names: ")[1].Split(". ")[0];
        closest.Split(", ").Should().HaveCount(5);
        error.Details.Should().ContainKey("closest");
    }

    [Fact]
    public void Wrong_arguments_are_refused_with_a_hint()
    {
        Assert.Throws<BimproxyException>(() => Ask("type", "  ")).Code.Should().Be(ErrorCodes.InvalidArguments);
        Assert.Throws<BimproxyException>(() => Ask("bogus", "Wall")).Code.Should().Be(ErrorCodes.InvalidArguments);
        Assert.Throws<BimproxyException>(() => Ask("members", "Wall", cursor: "abc")).Code.Should().Be(ErrorCodes.InvalidArguments);
        Assert.Throws<BimproxyException>(() => Ask("members", "Wall", cursor: "9999")).Code.Should().Be(ErrorCodes.InvalidArguments);
    }

    [Theory]
    [InlineData("Autodesk.Revit.DB.Document")]
    [InlineData("Autodesk.Revit.DB.BuiltInParameter")]
    [InlineData("Autodesk.Revit.DB.Element")]
    [InlineData("Autodesk.Revit.DB.View")]
    public void Every_page_of_members_is_under_4_KB_and_the_pages_cover_the_type_once(string type)
    {
        var names = new List<string>();
        string? cursor = null;
        int total;
        int pages = 0;
        do
        {
            DescribeRevitApiResult page = Ask("members", type, cursor: cursor);
            Size(page).Should().BeLessThanOrEqualTo(RevitApiIndex.MaxPageCharacters);
            page.Members!.Count.Should().BeInRange(1, RevitApiIndex.MembersPerPage);
            page.Members!.Should().OnlyContain(m => (m.Summary ?? string.Empty).Length <= 200);
            names.AddRange(page.Members!.Select(m => m.Name));
            total = page.TotalCount;
            cursor = page.NextCursor;
            pages++;
        }
        while (cursor is not null && pages < 500);

        names.Should().HaveCount(total);
        names.Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public void Every_page_of_a_search_is_under_4_KB_and_summaries_are_cut_at_200_characters()
    {
        string? cursor = null;
        int seen = 0;
        int total;
        do
        {
            DescribeRevitApiResult page = Ask("search", "get", cursor: cursor);
            Size(page).Should().BeLessThanOrEqualTo(RevitApiIndex.MaxPageCharacters);
            page.Matches!.Should().OnlyContain(m => (m.Summary ?? string.Empty).Length <= 200);
            seen += page.Matches!.Count;
            total = page.TotalCount;
            cursor = page.NextCursor;
        }
        while (cursor is not null && seen < 400);

        seen.Should().BeGreaterThan(100);
        total.Should().BeGreaterThan(seen - 1);
    }

    [Fact]
    public void Without_the_documentation_file_the_summaries_are_null_and_one_warning_says_so()
    {
        string folder = Path.Combine(Path.GetTempPath(), "bimproxy-api-" + Guid.NewGuid().ToString("N")[..8]);
        _ = Directory.CreateDirectory(folder);
        try
        {
            ScriptReferenceSet source = ScriptTestReferences.Get();
            var files = new List<string>();
            foreach (string file in source.Files)
            {
                string name = Path.GetFileName(file);
                if (name is "RevitAPI.dll" or "RevitAPIUI.dll")
                {
                    string copy = Path.Combine(folder, name);
                    File.Copy(file, copy);
                    files.Add(copy);
                }
                else
                {
                    files.Add(file);
                }
            }

            RevitApiIndex bare = RevitApiIndex.Create(ScriptReferenceSet.FromFiles(files), 2027);
            bare.IsFullyDocumented.Should().BeFalse();

            RevitApiAnswer answer = bare.Answer(new DescribeRevitApiRequest { Kind = "members", Query = "Wall", NameContains = "Create" });
            answer.Data.Members!.Should().NotBeEmpty().And.OnlyContain(m => m.Summary == null && m.Since == null);
            answer.Data.Members!.Single(m => m.Name == "Create").Signatures.Should().NotBeEmpty();
            answer.Warnings.Should().ContainSingle().Which.Code.Should().Be("api_documentation_missing");
            bare.Answer(new DescribeRevitApiRequest { Kind = "type", Query = "Wall" }).Data.Type!.Summary.Should().BeNull();
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void With_the_documentation_file_there_is_no_warning()
    {
        RevitApiAnswer answer = Index.Answer(new DescribeRevitApiRequest { Kind = "type", Query = "Wall" });
        answer.Warnings.Should().BeEmpty();
    }

    [Fact]
    public void The_answers_carry_no_model_text_and_the_tool_declares_no_model_field()
    {
        DescribeRevitApiTool.Descriptor.ModelFields.Should().BeEmpty();
        DescribeRevitApiTool.Descriptor.UntrustedFields.Should().BeEmpty();
        DescribeRevitApiTool.Descriptor.Risk.Should().Be(RiskLevel.Read);
        DescribeRevitApiTool.Descriptor.Toolset.Should().Be(Toolsets.Expert);
        DescribeRevitApiTool.Descriptor.ExecutesInServer.Should().BeTrue();
        typeof(DescribeRevitApiRequest).GetProperties().Select(p => p.Name).Should().NotContain("DocumentId");
    }

    [Fact]
    public async Task The_lookup_builds_one_index_per_year_and_keeps_it()
    {
        int built = 0;
        ScriptReferenceSet references = ScriptTestReferences.Get();
        var lookup = new RevitApiLookup(
            _ => Task.FromResult(Session("2027")),
            (_, _) =>
            {
                built++;
                return references;
            });

        RevitApiIndex first = await lookup.GetAsync(TestContext.Current.CancellationToken);
        RevitApiIndex second = await lookup.GetAsync(TestContext.Current.CancellationToken);

        second.Should().BeSameAs(first);
        built.Should().Be(1);
        first.RevitYear.Should().Be(2027);
    }

    [Fact]
    public async Task The_lookup_reports_a_missing_installation_and_tries_again_next_time()
    {
        int calls = 0;
        ScriptReferenceSet references = ScriptTestReferences.Get();
        var lookup = new RevitApiLookup(_ => Task.FromResult(Session("2027")), (_, _) => ++calls == 1 ? null : references);

        BimproxyException error = await Assert.ThrowsAsync<BimproxyException>(() => lookup.GetAsync(TestContext.Current.CancellationToken));
        error.Code.Should().Be(ErrorCodes.RevitUnavailable);

        (await lookup.GetAsync(TestContext.Current.CancellationToken)).TypeCount.Should().BePositive();
    }

    [Fact]
    public async Task The_server_tool_answers_through_the_envelope_with_no_untrusted_field()
    {
        var catalog = new McpToolCatalog();
        string sessions = FakeRevitHost.NewSessionsDirectory();
        try
        {
            EgressFilter egress = EgressFilter.ForServer();
            using var gateway = new RevitGateway(new SessionStore(sessions), BimproxyLimits.Default, egress, NullLogger<RevitGateway>.Instance);
            ScriptReferenceSet references = ScriptTestReferences.Get();
            var executor = new ServerToolExecutor(catalog, egress, gateway, null, new RevitApiLookup(_ => Task.FromResult(Session("2027")), (_, _) => references));
            catalog.TryGet(DescribeRevitApiTool.Name, out ToolDescriptor descriptor).Should().BeTrue();

            ServerToolExecutionResult found = await executor.ExecuteAsync(descriptor, Json("{\"kind\":\"type\",\"query\":\"Wall\"}"), "call", TestContext.Current.CancellationToken);
            found.Result.IsError.Should().BeFalse();
            using JsonDocument ok = JsonDocument.Parse(found.Result.Content.Single().Text!);
            ok.RootElement.GetProperty("data").GetProperty("type").GetProperty("fullName").GetString().Should().Be("Autodesk.Revit.DB.Wall");
            ok.RootElement.GetProperty("untrustedFields").GetArrayLength().Should().Be(0);

            ServerToolExecutionResult unknown = await executor.ExecuteAsync(descriptor, Json("{\"kind\":\"type\",\"query\":\"Wal\"}"), "call", TestContext.Current.CancellationToken);
            unknown.Result.IsError.Should().BeTrue();
            unknown.Result.Content.Single().Text.Should().Contain("Autodesk.Revit.DB.Wall");

            ServerToolExecutionResult missing = await executor.ExecuteAsync(descriptor, Json("{\"query\":\"Wall\"}"), "call", TestContext.Current.CancellationToken);
            missing.Result.IsError.Should().BeTrue();
            missing.Result.Content.Single().Text.Should().Contain(ErrorCodes.InvalidArguments);
        }
        finally
        {
            if (Directory.Exists(sessions))
            {
                Directory.Delete(sessions, recursive: true);
            }
        }
    }

    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement.Clone();

    private static SessionInfo Session(string year) =>
        new(SessionInfo.CurrentSchemaVersion, "instance", "pipe", "token", 4242, DateTime.UtcNow, "revit", year, IpcProtocol.Version);
}
