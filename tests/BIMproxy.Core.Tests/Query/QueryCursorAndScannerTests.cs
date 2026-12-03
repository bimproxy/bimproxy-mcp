// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools.Elements;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Query;

namespace BIMproxy.Core.Tests.Query;

public sealed class QueryCursorAndScannerTests
{
    [Theory]
    [InlineData(0L)]
    [InlineData(1L)]
    [InlineData(42_000_000_000L)]
    [InlineData(-1L)]
    public void Cursor_round_trips_any_64_bit_id(long id)
    {
        string cursor = QueryCursor.Encode(id);

        cursor.Should().NotContain("+").And.NotContain("/").And.NotContain("=");
        QueryCursor.Decode(cursor).Should().Be(id);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-base64!!!")]
    [InlineData("bzE6MA")] // Paginator cursor ("o1:0") must be rejected by QueryCursor
    public void Invalid_or_foreign_cursor_is_a_structured_error(string badCursor)
    {
        Action act = () => QueryCursor.Decode(badCursor);

        act.Should().Throw<BimproxyException>().Which.Code.Should().Be(ErrorCodes.InvalidArguments);
    }

    [Fact]
    public void Keyset_pagination_visits_every_element_once_and_survives_deletions_between_pages()
    {
        long[] allIds = [10, 20, 30, 40, 50, 60, 70];
        var visited = new List<long>();

        // Page 1: limit 3 -> 10, 20, 30.
        QueryScanResult<string> page1 = QueryPageScanner.Scan(
            allIds,
            new QueryPageWindow(null, 3),
            hasInMemoryFilter: false,
            () => TimeSpan.Zero,
            TimeSpan.FromSeconds(2),
            id => id.ToString(System.Globalization.CultureInfo.InvariantCulture),
            CancellationToken.None);
        page1.Items.Should().Equal("10", "20", "30");
        page1.TotalCount.Should().Be(7);
        page1.PartialScan.Should().BeFalse();
        page1.NextCursor.Should().NotBeNull();
        visited.AddRange(page1.Items.Select(long.Parse));

        // Simulate element 20 being deleted before page 2: keyset cursor (afterId = 30) must NOT skip 40!
        long[] afterDelete = [10, 30, 40, 50, 60, 70];
        long afterId = QueryCursor.Decode(page1.NextCursor!);
        QueryScanResult<string> page2 = QueryPageScanner.Scan(
            afterDelete,
            new QueryPageWindow(afterId, 3),
            hasInMemoryFilter: false,
            () => TimeSpan.Zero,
            TimeSpan.FromSeconds(2),
            id => id.ToString(System.Globalization.CultureInfo.InvariantCulture),
            CancellationToken.None);
        page2.Items.Should().Equal("40", "50", "60");
        page2.TotalCount.Should().Be(6);
        page2.PartialScan.Should().BeFalse();
        page2.NextCursor.Should().NotBeNull();
        visited.AddRange(page2.Items.Select(long.Parse));

        // Page 3: final item 70 -> nextCursor null.
        QueryScanResult<string> page3 = QueryPageScanner.Scan(
            afterDelete,
            new QueryPageWindow(QueryCursor.Decode(page2.NextCursor!), 3),
            hasInMemoryFilter: false,
            () => TimeSpan.Zero,
            TimeSpan.FromSeconds(2),
            id => id.ToString(System.Globalization.CultureInfo.InvariantCulture),
            CancellationToken.None);
        page3.Items.Should().Equal("70");
        page3.TotalCount.Should().Be(6);
        page3.PartialScan.Should().BeFalse();
        page3.NextCursor.Should().BeNull();
        visited.AddRange(page3.Items.Select(long.Parse));

        visited.Should().Equal(10, 20, 30, 40, 50, 60, 70);
    }

    [Fact]
    public void Time_budget_stops_scan_with_partial_scan_and_resumes_without_duplicates_or_gaps()
    {
        long[] ids = Enumerable.Range(1, 20).Select(i => (long)(i * 10)).ToArray();
        var collected = new List<long>();
        int partialCount = 0;
        string? cursor = null;

        do
        {
            int ticksInCall = 0;
            QueryScanResult<string> page = QueryPageScanner.Scan(
                ids,
                new QueryPageWindow(cursor is null ? null : QueryCursor.Decode(cursor), 100),
                hasInMemoryFilter: true,
                () => TimeSpan.FromMilliseconds(ticksInCall * 600),
                budget: TimeSpan.FromSeconds(2),
                id =>
                {
                    ticksInCall++;
                    return id % 20 == 0 ? id.ToString(System.Globalization.CultureInfo.InvariantCulture) : null;
                },
                CancellationToken.None);

            if (page.PartialScan)
            {
                partialCount++;
                page.TotalCount.Should().BeNull("totalCount must be null on partial_scan");
                page.NextCursor.Should().NotBeNull();
            }

            collected.AddRange(page.Items.Select(long.Parse));
            cursor = page.NextCursor;
        }
        while (cursor is not null);

        partialCount.Should().BeGreaterThan(0);
        collected.Should().Equal(20, 40, 60, 80, 100, 120, 140, 160, 180, 200);
    }

    [Fact]
    public void Scanner_always_makes_forward_progress_even_when_budget_is_already_elapsed()
    {
        long[] ids = [100, 200, 300];
        QueryScanResult<string> page = QueryPageScanner.Scan(
            ids,
            new QueryPageWindow(null, 10),
            hasInMemoryFilter: false,
            () => TimeSpan.FromSeconds(5),
            budget: TimeSpan.FromSeconds(2),
            id => id.ToString(System.Globalization.CultureInfo.InvariantCulture),
            CancellationToken.None);

        page.Items.Should().Equal("100");
        page.PartialScan.Should().BeTrue();
        page.TotalCount.Should().BeNull();
        QueryCursor.Decode(page.NextCursor!).Should().Be(100);
    }

    [Fact]
    public void In_memory_filter_omits_total_count_when_not_cheaply_known()
    {
        long[] ids = [1, 2, 3, 4, 5];
        QueryScanResult<string> page1 = QueryPageScanner.Scan(
            ids,
            new QueryPageWindow(null, 2),
            hasInMemoryFilter: true,
            () => TimeSpan.Zero,
            TimeSpan.FromSeconds(2),
            id => id.ToString(System.Globalization.CultureInfo.InvariantCulture),
            CancellationToken.None);

        page1.Items.Should().Equal("1", "2");
        page1.TotalCount.Should().BeNull();
        page1.NextCursor.Should().NotBeNull();

        // When all candidates fit in page 1 from start, exact totalCount is known cheaply.
        QueryScanResult<string> allInOne = QueryPageScanner.Scan(
            ids,
            new QueryPageWindow(null, 10),
            hasInMemoryFilter: true,
            () => TimeSpan.Zero,
            TimeSpan.FromSeconds(2),
            id => id % 2 == 1 ? id.ToString(System.Globalization.CultureInfo.InvariantCulture) : null,
            CancellationToken.None);

        allInOne.Items.Should().Equal("1", "3", "5");
        allInOne.TotalCount.Should().Be(3);
        allInOne.NextCursor.Should().BeNull();
    }

    [Fact]
    public void Scanner_observes_cancellation_token()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Action act = () => QueryPageScanner.Scan(
            [1, 2, 3],
            new QueryPageWindow(null, 10),
            hasInMemoryFilter: false,
            () => TimeSpan.Zero,
            TimeSpan.FromSeconds(2),
            id => id.ToString(System.Globalization.CultureInfo.InvariantCulture),
            cts.Token);

        act.Should().Throw<OperationCanceledException>();
    }

    [Fact]
    public void Query_elements_contract_serializes_with_documented_shape()
    {
        var response = new ToolResponse<QueryElementsResult>(
            new QueryElementsResult(
                [
                    new QueryElementItem(
                        new CompactElementRef(1001),
                        Name: new ModelText("Generic - 200mm", false, DataClass.Technical),
                        CategoryId: -2000011,
                        TypeId: 200,
                        LevelId: 311,
                        IsElementType: null,
                        BoundingBox: new ElementBoundingBox([0, -0.1, 0], [6, 0.1, 3.25]),
                        Location: new ElementLocation(ElementLocationKinds.Curve, Start: [0, 0, 0], End: [6, 0, 0], Length: 6),
                        Parameters:
                        [
                            new ParameterValue(
                                new ParameterRef("ALL_MODEL_INSTANCE_COMMENTS", null, new ModelText("Comments", false, DataClass.Technical)),
                                ParameterStorageTypes.Text,
                                ParameterData.FromText(new ModelText("Wall note", false, DataClass.FreeText)),
                                null,
                                null,
                                IsReadOnly: false,
                                IsShared: false,
                                IsInstance: true),
                        ]),
                ],
                TotalCount: null,
                NextCursor: QueryCursor.Encode(1001),
                Types: new Dictionary<string, QueryTypeInfo>
                {
                    ["200"] = new(new ModelText("Generic - 200mm", false, DataClass.Technical), new ModelText("Basic Wall", false, DataClass.Technical)),
                },
                Levels: new Dictionary<string, QueryLevelInfo> { ["311"] = new(new ModelText("L01", false, DataClass.Technical)) },
                Categories: new Dictionary<string, CategoryRef> { ["-2000011"] = new("OST_Walls", new ModelText("Walls", false, DataClass.Technical)) }),
            new DocumentRef("abc", new ModelText("Model", false, DataClass.FilePath), true),
            "abc.e.3",
            UnitsInfo.MetresProject,
            QueryElementsTool.Descriptor.UntrustedFields,
            [new ToolWarning(QueryElementsTool.PartialScanWarningCode, "Partial scan.")]);

        using IDisposable egress = ModelTextEgress.Enter(new ClearRenderer());
        string json = JsonSerializer.Serialize(response, ContractsJsonContext.Default.ToolResponseQueryElementsResult);

        using JsonDocument doc = JsonDocument.Parse(json);
        JsonElement data = doc.RootElement.GetProperty("data");
        data.TryGetProperty("totalCount", out _).Should().BeFalse("null totalCount is omitted");
        data.GetProperty("nextCursor").GetString().Should().Be(QueryCursor.Encode(1001));
        JsonElement item = data.GetProperty("items")[0];
        item.GetProperty("element").GetProperty("id").GetInt64().Should().Be(1001);
        item.GetProperty("element").TryGetProperty("uniqueId", out _).Should().BeFalse("the uniqueId is opt-in");
        item.GetProperty("categoryId").GetInt64().Should().Be(-2000011);
        item.TryGetProperty("category", out _).Should().BeFalse();
        data.GetProperty("categories").GetProperty("-2000011").GetProperty("builtIn").GetString().Should().Be("OST_Walls");
        item.GetProperty("typeId").GetInt64().Should().Be(200);
        item.GetProperty("levelId").GetInt64().Should().Be(311);
        item.TryGetProperty("type", out _).Should().BeFalse();
        item.TryGetProperty("level", out _).Should().BeFalse();
        data.GetProperty("types").GetProperty("200").GetProperty("familyName").GetString().Should().Be("Basic Wall");
        data.GetProperty("types").GetProperty("200").GetProperty("name").GetString().Should().Be("Generic - 200mm");
        data.GetProperty("levels").GetProperty("311").GetProperty("name").GetString().Should().Be("L01");
        item.GetProperty("boundingBox").GetProperty("max")[2].GetDouble().Should().Be(3.25);
        item.GetProperty("location").GetProperty("kind").GetString().Should().Be("curve");
        item.GetProperty("parameters")[0].GetProperty("value").GetString().Should().Be("Wall note");
        doc.RootElement.GetProperty("warnings")[0].GetProperty("code").GetString().Should().Be("partial_scan");
    }

    private sealed class ClearRenderer : IModelTextRenderer
    {
        public string Render(ModelText text) => text.Value;
    }
}
