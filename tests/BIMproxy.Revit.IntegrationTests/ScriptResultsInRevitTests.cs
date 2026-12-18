// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Contracts.Tools.Expert;
using BIMproxy.Transport.Hosting;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using static BIMproxy.Revit.IntegrationTests.AcceptanceSupport;
using static BIMproxy.Revit.IntegrationTests.VerificationSupport;

namespace BIMproxy.Revit.IntegrationTests;

/// <summary>
/// Revit 2027: what <c>execute_csharp</c> gives back after ADR 0037 section 3: the Revit failures of its transactions (a warning is
/// kept, an error rolls back), the changes by category, the input with its aliases, the unit helpers, trust per document and the guard
/// on large deletions. Runs on <c>BIMproxy-Test-Building.rvt</c>, far from the building; everything created is removed. Failures are
/// found by their GUID or their name in <c>BuiltInFailures</c>, never by Revit's text, so the tests do not depend on Revit's language.
/// </summary>
public sealed class ScriptResultsInRevitTests
{
    private const string L00 = "B L00";
    private const string ExpertModeMethod = IpcProtocol.DevMethodPrefix + "expertMode";
    private const string ApprovalModeMethod = IpcProtocol.DevMethodPrefix + "approvalMode";
    private const string WallsOverlapName = "OverlapFailures.WallsOverlap";
    private const string CannotFixProblemName = "GeneralFailures.CannotFixProblem";

    // Two walls on the same line: Revit raises OverlapFailures.WallsOverlap at the commit.
    private const string TwoOverlappingWalls = """
        Level level = new FilteredElementCollector(ctx.Document).OfClass(typeof(Level)).Cast<Level>().OrderBy(l => l.Elevation).First();
        WallType type = new FilteredElementCollector(ctx.Document).OfClass(typeof(WallType)).Cast<WallType>().First(t => t.Kind == WallKind.Basic);
        var ids = new List<long>();
        using (var transaction = new Transaction(ctx.Document, "Two overlapping walls"))
        {
            transaction.Start();
            for (int i = 0; i < 2; i++)
            {
                Line line = Line.CreateBound(new XYZ(ctx.Metres(600), ctx.Metres(200), level.Elevation), new XYZ(ctx.Metres(605), ctx.Metres(200), level.Elevation));
                ids.Add(Wall.Create(ctx.Document, line, type.Id, level.Id, ctx.Metres(3), 0, false, false).Id.Value);
            }

            transaction.Commit();
        }

        ctx.Return(ids);
        """;

    [Fact]
    public async Task Two_overlapping_walls_return_the_warning_by_name_and_keep_it()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        var cleanup = new List<long>();
        await SetUpAsync(client, dev);
        try
        {
            JsonElement response = await RunAsync(client, TwoOverlappingWalls, "write");
            cleanup.AddRange(Created(response));
            JsonElement data = DataOf(response);

            JsonElement warning = data.GetProperty("failures").EnumerateArray().Single(f => f.GetProperty("failureName").GetString() == WallsOverlapName);
            warning.GetProperty("severity").GetString().Should().Be("Warning");
            warning.GetProperty("action").GetString().Should().Be("kept");
            warning.GetProperty("failureId").GetString().Should().Be(await ReturnedAsync(client, "ctx.Return(BuiltInFailures.OverlapFailures.WallsOverlap.Guid.ToString(\"D\"));"));
            warning.GetProperty("elementIds").EnumerateArray().Select(e => e.GetInt64()).Should().Contain(cleanup, "the warning names both walls");
            data.GetProperty("failures").EnumerateArray().Should().OnlyContain(f => f.GetProperty("action").GetString() == "kept", "no other failure is expected");
            cleanup.Should().HaveCount(2);

            // The walls are in the model, and no dialog waits for the user: the next call works.
            (await WallIdsAsync(dev)).Should().Contain(cleanup);
            _ = await ReturnedAsync(client, "ctx.Return(1);");
        }
        finally
        {
            await StopAsync(dev);
            await DeleteAsync(client, cleanup);
        }
    }

    [Fact]
    public async Task With_rollback_nothing_is_left_and_an_accepted_name_keeps_the_walls()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        var cleanup = new List<long>();
        await SetUpAsync(client, dev);
        try
        {
            long[] before = await WallIdsAsync(dev);

            JsonElement strict = await RunAsync(client, TwoOverlappingWalls, "write", onWarning: "rollback");
            JsonElement failure = DataOf(strict).GetProperty("failures").EnumerateArray().Single(f => f.GetProperty("failureName").GetString() == WallsOverlapName);
            failure.GetProperty("action").GetString().Should().Be("rolled_back", failure.GetRawText());
            (await WallIdsAsync(dev)).Should().Equal(before, "the transaction of the script was cancelled");
            DataOf(strict).GetProperty("changes").GetArrayLength().Should().Be(0);

            JsonElement accepted = await RunAsync(client, TwoOverlappingWalls, "write", onWarning: "rollback", acceptWarnings: [WallsOverlapName]);
            cleanup.AddRange(Created(accepted));
            DataOf(accepted).GetProperty("failures").EnumerateArray().Single().GetProperty("action").GetString().Should().Be("kept");
            (await WallIdsAsync(dev)).Should().Contain(cleanup);
        }
        finally
        {
            await StopAsync(dev);
            await DeleteAsync(client, cleanup);
        }
    }

    [Fact]
    public async Task A_script_error_returns_its_name_and_its_elements_and_rolls_its_transaction_back()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        var cleanup = new List<long>();
        await SetUpAsync(client, dev);
        try
        {
            // The first transaction commits a wall; the second posts an error on it and is rolled back by Revit.
            const string Code = """
                Level level = new FilteredElementCollector(ctx.Document).OfClass(typeof(Level)).Cast<Level>().OrderBy(l => l.Elevation).First();
                WallType type = new FilteredElementCollector(ctx.Document).OfClass(typeof(WallType)).Cast<WallType>().First(t => t.Kind == WallKind.Basic);
                Wall wall;
                using (var first = new Transaction(ctx.Document, "Wall"))
                {
                    first.Start();
                    Line line = Line.CreateBound(new XYZ(ctx.Metres(620), ctx.Metres(200), level.Elevation), new XYZ(ctx.Metres(624), ctx.Metres(200), level.Elevation));
                    wall = Wall.Create(ctx.Document, line, type.Id, level.Id, ctx.Metres(3), 0, false, false);
                    first.Commit();
                }

                using (var second = new Transaction(ctx.Document, "Error"))
                {
                    second.Start();
                    var message = new FailureMessage(BuiltInFailures.GeneralFailures.CannotFixProblem);
                    message.SetFailingElement(wall.Id);
                    ctx.Document.PostFailure(message);
                    second.Commit();
                }

                ctx.Return(wall.Id.Value);
                """;

            JsonElement response = await RunAsync(client, Code, "write");
            cleanup.AddRange(Created(response));
            JsonElement data = DataOf(response);

            JsonElement error = data.GetProperty("failures").EnumerateArray().Single(f => f.GetProperty("failureName").GetString() == CannotFixProblemName);
            error.GetProperty("severity").GetString().Should().BeOneOf(["Error", "DocumentCorruption"], "a posted failure that is not a warning");
            error.GetProperty("action").GetString().Should().Be("rolled_back");
            error.GetProperty("elementIds").EnumerateArray().Select(e => e.GetInt64()).Should().Contain(cleanup.Single());
            response.GetProperty("warnings").EnumerateArray().Should().Contain(w => w.GetProperty("code").GetString() == "revit_error_rolled_back");
            (await WallIdsAsync(dev)).Should().Contain(cleanup.Single(), "the first transaction was committed");
        }
        finally
        {
            await StopAsync(dev);
            await DeleteAsync(client, cleanup);
        }
    }

    [Fact]
    public async Task Changes_count_the_walls_and_the_doors_a_script_created()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        var cleanup = new List<long>();
        await SetUpAsync(client, dev);
        try
        {
            const string Code = """
                Level level = new FilteredElementCollector(ctx.Document).OfClass(typeof(Level)).Cast<Level>().OrderBy(l => l.Elevation).First();
                WallType type = new FilteredElementCollector(ctx.Document).OfClass(typeof(WallType)).Cast<WallType>().First(t => t.Kind == WallKind.Basic);
                FamilySymbol door = new FilteredElementCollector(ctx.Document).OfCategory(BuiltInCategory.OST_Doors).OfClass(typeof(FamilySymbol)).Cast<FamilySymbol>().First();
                using (var transaction = new Transaction(ctx.Document, "Walls and a door"))
                {
                    transaction.Start();
                    if (!door.IsActive)
                    {
                        door.Activate();
                    }

                    Wall first = null;
                    for (int i = 0; i < 2; i++)
                    {
                        double y = ctx.Metres(230 + i * 10);
                        Line line = Line.CreateBound(new XYZ(ctx.Metres(600), y, level.Elevation), new XYZ(ctx.Metres(606), y, level.Elevation));
                        Wall wall = Wall.Create(ctx.Document, line, type.Id, level.Id, ctx.Metres(3), 0, false, false);
                        first = first ?? wall;
                    }

                    ctx.Document.Create.NewFamilyInstance(new XYZ(ctx.Metres(603), ctx.Metres(230), level.Elevation), door, first, level, Autodesk.Revit.DB.Structure.StructuralType.NonStructural);
                    transaction.Commit();
                }
                """;

            JsonElement response = await RunAsync(client, Code, "write");
            cleanup.AddRange(Created(response));
            JsonElement changes = DataOf(response).GetProperty("changes");

            ChangeOf(changes, "OST_Walls").GetProperty("created").GetInt32().Should().Be(2);
            ChangeOf(changes, "OST_Doors").GetProperty("created").GetInt32().Should().Be(1);
            ChangeOf(changes, "OST_Walls").GetProperty("deleted").GetInt32().Should().Be(0);
        }
        finally
        {
            await StopAsync(dev);
            await DeleteAsync(client, cleanup);
        }
    }

    [Fact]
    public async Task An_input_alias_reaches_revit_as_the_real_value_and_comes_back_as_the_alias()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        try
        {
            await using ProjectInfoScope projectInfo = await ProjectInfoScope.SetAsync(dev, "{\"projectName\":\"Canary Tower\"}");
            await StartAsync(dev);
            string alias = await ReturnedAsync(client, "ctx.Return(ctx.Document.ProjectInformation.Name);");
            alias.Should().MatchRegex("^PROJECT_[0-9]+$");

            JsonElement response = await RunAsync(
                client,
                "var names = ctx.Input.GetProperty(\"names\"); ctx.Return(new { same = ctx.Document.ProjectInformation.Name == ctx.Input.GetProperty(\"project\").GetString(), nested = ctx.Document.ProjectInformation.Name == names[0].GetProperty(\"n\").GetString(), echo = ctx.Input.GetProperty(\"project\").GetString(), unknown = ctx.Input.GetProperty(\"other\").GetString() });",
                "read",
                input: new Dictionary<string, object?> { ["project"] = alias, ["names"] = new object[] { new Dictionary<string, object?> { ["n"] = alias } }, ["other"] = "PERSON_999" });

            using JsonDocument result = JsonDocument.Parse(DataOf(response).GetProperty("result").GetString()!);
            result.RootElement.GetProperty("same").GetBoolean().Should().BeTrue("the alias of the input was replaced by the real name inside Revit");
            result.RootElement.GetProperty("nested").GetBoolean().Should().BeTrue();
            result.RootElement.GetProperty("echo").GetString().Should().Be(alias, "the real value leaves as its alias");
            result.RootElement.GetProperty("unknown").GetString().Should().NotBe("Canary Tower");
            response.GetRawText().Should().NotContain("Canary Tower");
        }
        finally
        {
            await StopAsync(dev);
        }
    }

    [Fact]
    public async Task The_unit_helpers_convert_between_metres_degrees_and_what_the_api_uses()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        await StartAsync(dev);
        try
        {
            JsonElement response = await RunAsync(
                client,
                "ctx.Return(new { feet = ctx.Metres(1.0), same = UnitUtils.ConvertToInternalUnits(1.0, UnitTypeId.Meters), metres = ctx.ToMetres(ctx.Metres(2.5)), radians = ctx.Degrees(180.0), degrees = ctx.ToDegrees(Math.PI / 2) });",
                "read");

            using JsonDocument result = JsonDocument.Parse(DataOf(response).GetProperty("result").GetString()!);
            result.RootElement.GetProperty("feet").GetDouble().Should().BeApproximately(result.RootElement.GetProperty("same").GetDouble(), 1e-9);
            result.RootElement.GetProperty("metres").GetDouble().Should().BeApproximately(2.5, 1e-9);
            result.RootElement.GetProperty("radians").GetDouble().Should().BeApproximately(Math.PI, 1e-9);
            result.RootElement.GetProperty("degrees").GetDouble().Should().BeApproximately(90.0, 1e-9);
        }
        finally
        {
            await StopAsync(dev);
        }
    }

    [Fact]
    public async Task Trust_on_one_document_does_not_cover_another_which_asks_again()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        JsonElement documents = await CallSuccessAsync(client, "list_documents", new Dictionary<string, object?>());
        JsonElement[] projects = documents.GetProperty("data").GetProperty("items").EnumerateArray().Where(i => i.GetProperty("kind").GetString() == "project").ToArray();
        Assert.SkipUnless(projects.Length >= 2, "Needs two project documents open in Revit.");
        string active = projects.Single(p => p.GetProperty("isActive").GetBoolean()).GetProperty("documentId").GetString()!;
        string other = projects.First(p => p.GetProperty("documentId").GetString() != active).GetProperty("documentId").GetString()!;
        await StartAsync(dev);
        try
        {
            JsonElement trusted = await RunAsync(client, "ctx.Return(1);", "read");
            DataOf(trusted).GetProperty("approval").GetString().Should().Be("trusted", "trust was given while this document was in front");

            Task<CallToolResult> asking = client.CallToolRoutedAsync(ExecuteCsharpTool.Name, ScriptArguments("ctx.Return(2);", "read", documentId: other), cancellationToken: TestContext.Current.CancellationToken).AsTask();
            JsonElement pending = await WaitForPendingApprovalAsync(dev);
            pending.GetProperty("activeTool").GetString().Should().Be(ExecuteCsharpTool.Name);
            _ = await dev.Connection.SendRequestAsync(ApprovalModeMethod, Parse("{\"action\":\"refuse\"}"), TestContext.Current.CancellationToken);
            CallToolResult refused = await asking;
            refused.IsError.Should().BeTrue();
            refused.Content.OfType<TextContentBlock>().Single().Text.Should().Contain("user_refused");
        }
        finally
        {
            await StopAsync(dev);
        }
    }

    [Fact]
    public async Task Sixty_deletions_of_elements_the_session_did_not_create_ask_for_confirmation_in_trust_mode_and_own_ones_do_not()
    {
        await using McpClient creator = await StartServerAsync();
        await using McpClient other = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        var cleanup = new List<long>();
        await SetUpAsync(creator, dev);
        try
        {
            const string Make = """
                Level level = new FilteredElementCollector(ctx.Document).OfClass(typeof(Level)).Cast<Level>().OrderBy(l => l.Elevation).First();
                WallType type = new FilteredElementCollector(ctx.Document).OfClass(typeof(WallType)).Cast<WallType>().First(t => t.Kind == WallKind.Basic);
                var ids = new List<long>();
                using (var transaction = new Transaction(ctx.Document, "Sixty walls"))
                {
                    transaction.Start();
                    for (int i = 0; i < 60; i++)
                    {
                        double y = ctx.Metres(300 + i * 3);
                        Line line = Line.CreateBound(new XYZ(ctx.Metres(600), y, level.Elevation), new XYZ(ctx.Metres(602), y, level.Elevation));
                        ids.Add(Wall.Create(ctx.Document, line, type.Id, level.Id, ctx.Metres(3), 0, false, false).Id.Value);
                    }

                    transaction.Commit();
                }

                ctx.Return(ids);
                """;
            const string Remove = """
                var ids = ctx.Input.GetProperty("ids").EnumerateArray().Select(e => new ElementId(e.GetInt64())).ToList();
                using (var transaction = new Transaction(ctx.Document, "Delete walls"))
                {
                    transaction.Start();
                    ctx.Document.Delete(ids);
                    transaction.Commit();
                }
                """;

            JsonElement made = await RunAsync(creator, Make, "write");
            cleanup.AddRange(Created(made));
            cleanup.Should().HaveCount(60);
            var input = new Dictionary<string, object?> { ["ids"] = cleanup.ToArray() };

            // Another session did not create them: the user's elements as far as it can tell.
            (bool isError, JsonElement error) = await RunRawAsync(other, Remove, "write", input);
            isError.Should().BeTrue();
            error.GetProperty("error").GetProperty("code").GetString().Should().Be("confirmation_required");
            error.GetProperty("error").GetProperty("details").GetProperty("deleteCount").GetString().Should().Be("60");
            error.GetProperty("error").GetProperty("details").GetProperty("ownDeleteCount").GetString().Should().Be("0");
            (await WallIdsAsync(dev)).Should().Contain(cleanup, "the group was rolled back");

            // The session that created them deletes them freely.
            JsonElement removed = await RunAsync(creator, Remove, "write", input);
            ChangeOf(DataOf(removed).GetProperty("changes"), "OST_Walls").GetProperty("deleted").GetInt32().Should().Be(60);
            (await WallIdsAsync(dev)).Should().NotIntersectWith(cleanup);
            cleanup.Clear();
        }
        finally
        {
            await StopAsync(dev);
            await DeleteAsync(creator, cleanup);
        }
    }

    [Fact]
    public async Task At_the_strict_level_the_result_and_the_text_of_a_failure_are_masked_and_numbers_survive()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        var cleanup = new List<long>();
        await SetUpAsync(client, dev);
        try
        {
            JsonElement probe = await RunAsync(client, "ctx.Return(new { text = \"visible words\", number = 42 });", "read");
            Assert.SkipUnless(probe.GetProperty("privacy").GetString() == "strict", "The privacy level of this Revit session is not Strict.");
            using JsonDocument result = JsonDocument.Parse(DataOf(probe).GetProperty("result").GetString()!);
            result.RootElement.GetProperty("text").GetString().Should().NotBe("visible words");
            result.RootElement.GetProperty("number").GetInt32().Should().Be(42);

            JsonElement walls = await RunAsync(client, TwoOverlappingWalls, "write");
            cleanup.AddRange(Created(walls));
            JsonElement failure = DataOf(walls).GetProperty("failures")[0];
            failure.GetProperty("failureName").GetString().Should().Be(WallsOverlapName, "names, ids and severity are technical");
            failure.GetProperty("text").GetString().Should().NotContain("overlap", "Revit's text is free text, masked as a whole at Strict");
        }
        finally
        {
            await StopAsync(dev);
            await DeleteAsync(client, cleanup);
        }
    }

    [Fact]
    public async Task A_canary_in_the_model_reaches_neither_the_failures_nor_the_changes()
    {
        await using McpClient client = await StartServerAsync();
        using ClientSession dev = await ConnectDevAsync();
        var cleanup = new List<long>();
        await SetUpAsync(client, dev);
        try
        {
            await using ProjectInfoScope projectInfo = await ProjectInfoScope.SetAsync(dev, "{\"projectName\":\"Canary Tower\",\"clientName\":\"Canary Client\"}");
            JsonElement response = await RunAsync(client, TwoOverlappingWalls, "write");
            cleanup.AddRange(Created(response));
            Assert.SkipWhen(response.GetProperty("privacy").GetString() == "open", "The Open privacy level shows real names.");

            response.GetRawText().Should().NotContain("Canary Tower").And.NotContain("Canary Client");
        }
        finally
        {
            await StopAsync(dev);
            await DeleteAsync(client, cleanup);
        }
    }

    private static JsonElement DataOf(JsonElement response) => response.GetProperty("data").GetProperty("data");

    private static JsonElement ChangeOf(JsonElement changes, string category) =>
        changes.EnumerateArray().Single(c => c.GetProperty("category").GetString() == category);

    private static Dictionary<string, object?> ScriptArguments(string code, string mode, Dictionary<string, object?>? input = null, string? onWarning = null, string[]? acceptWarnings = null, string? documentId = null)
    {
        var arguments = new Dictionary<string, object?>
        {
            ["code"] = code,
            ["purpose"] = "Check what a script gives back.",
            ["mode"] = mode,
            ["idempotencyKey"] = NewKey("script"),
        };
        if (input is not null)
        {
            arguments["input"] = input;
        }

        if (onWarning is not null)
        {
            arguments["onWarning"] = onWarning;
        }

        if (acceptWarnings is not null)
        {
            arguments["acceptWarnings"] = acceptWarnings;
        }

        if (documentId is not null)
        {
            arguments["documentId"] = documentId;
        }

        return arguments;
    }

    private static Task<JsonElement> RunAsync(McpClient client, string code, string mode, Dictionary<string, object?>? input = null, string? onWarning = null, string[]? acceptWarnings = null) =>
        CallSuccessAsync(client, ExecuteCsharpTool.Name, ScriptArguments(code, mode, input, onWarning, acceptWarnings));

    private static async Task<(bool IsError, JsonElement Json)> RunRawAsync(McpClient client, string code, string mode, Dictionary<string, object?>? input = null)
    {
        CallToolResult result = await client.CallToolRoutedAsync(ExecuteCsharpTool.Name, ScriptArguments(code, mode, input), cancellationToken: TestContext.Current.CancellationToken);
        using JsonDocument document = JsonDocument.Parse(result.Content.OfType<TextContentBlock>().Single().Text);
        return (result.IsError == true, document.RootElement.Clone());
    }

    private static async Task<string> ReturnedAsync(McpClient client, string code)
    {
        JsonElement response = await RunAsync(client, code, "read");
        using JsonDocument returned = JsonDocument.Parse(DataOf(response).GetProperty("result").GetString()!);
        return returned.RootElement.ValueKind == JsonValueKind.String ? returned.RootElement.GetString()! : returned.RootElement.GetRawText();
    }

    private static async Task SetUpAsync(McpClient client, ClientSession dev)
    {
        Dictionary<string, (long Id, double Elevation)> levels = await LevelsAsync(client);
        Assert.SkipUnless(levels.ContainsKey(L00), "Requires BIMproxy-Test-Building.rvt (level B L00).");
        await StartAsync(dev);
    }

    private static async Task StartAsync(ClientSession dev) =>
        _ = await dev.Connection.SendRequestAsync(ExpertModeMethod, Parse("{\"mode\":\"trust\"}"), TestContext.Current.CancellationToken);

    private static async Task StopAsync(ClientSession dev) =>
        _ = await dev.Connection.SendRequestAsync(ExpertModeMethod, Parse("{\"mode\":\"off\"}"), TestContext.Current.CancellationToken);

    private static async Task<JsonElement> WaitForPendingApprovalAsync(ClientSession dev)
    {
        for (int attempt = 0; attempt < 100; attempt++)
        {
            JsonElement status = await dev.Connection.SendRequestAsync(ApprovalModeMethod, Parse("{\"action\":\"status\"}"), TestContext.Current.CancellationToken);
            if (status.GetProperty("pendingCount").GetInt32() > 0)
            {
                return status;
            }

            await Task.Delay(300, TestContext.Current.CancellationToken);
        }

        throw new TimeoutException("No approval card appeared.");
    }
}
