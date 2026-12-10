// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Privacy;
using Microsoft.Extensions.Logging;

namespace BIMproxy.Core.Tests.Privacy;

/// <summary>
/// The egress tripwire (ADR 0016): a known sensitive value found in a string the filter did not
/// render (a field declared as a plain <c>string</c> by mistake) is replaced by its alias and counted, never sent.
/// </summary>
public sealed partial class EgressTripwireTests
{
    private const string Client = "Canary Client SA";

    // A response type with fields that carry model values without a data class (the defect the tripwire catches).
    internal sealed record LeakyData(
        string Note,
        IReadOnlyList<string> Notes,
        IReadOnlyDictionary<string, string> ByName,
        JsonElement Payload,
        ModelText? Label);

    [JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonSerializable(typeof(ToolResponse<LeakyData>))]
    internal sealed partial class LeakyContext : JsonSerializerContext
    {
    }

    public static TheoryData<PrivacyLevel> ProtectedAndStrict() => [PrivacyLevel.Protected, PrivacyLevel.Strict];

    private static (EgressFilter Filter, string Alias) NewFilter(PrivacyLevel level, bool reveal = false)
    {
        var table = new AliasTable();
        string alias = table.GetOrAdd(Client, Aliases.Client);
        return (new EgressFilter(level, table, reveal ? [alias] : null), alias);
    }

    private static LeakyData Data(
        string note = "x",
        IReadOnlyList<string>? notes = null,
        IReadOnlyDictionary<string, string>? byName = null,
        string payload = "{}",
        ModelText? label = null)
    {
        using JsonDocument document = JsonDocument.Parse(payload);
        return new LeakyData(note, notes ?? [], byName ?? new Dictionary<string, string>(), document.RootElement.Clone(), label);
    }

    private static string Run(EgressFilter filter, LeakyData data)
    {
        var response = new ToolResponse<LeakyData>(data, null, "v1", null, [], [], null);
        return filter.Success(response, LeakyContext.Default.ToolResponseLeakyData).Content[0].Text!;
    }

    [Theory]
    [MemberData(nameof(ProtectedAndStrict))]
    public void A_plain_string_field_holding_a_known_value_is_repaired_and_counted(PrivacyLevel level)
    {
        (EgressFilter filter, string alias) = NewFilter(level);

        string json = Run(filter, Data(note: Client));

        json.Should().NotContain(Client).And.Contain(alias);
        filter.TripwireCatches.Should().Be(1);
    }

    [Fact]
    public void At_the_open_level_the_value_is_sent_and_nothing_is_counted()
    {
        (EgressFilter filter, _) = NewFilter(PrivacyLevel.Open);

        string json = Run(filter, Data(note: Client));

        json.Should().Contain(Client);
        filter.TripwireCatches.Should().Be(0);
    }

    [Theory]
    [MemberData(nameof(ProtectedAndStrict))]
    public void The_value_is_caught_inside_a_sentence_a_list_a_dictionary_key_and_a_json_payload(PrivacyLevel level)
    {
        (EgressFilter filter, string alias) = NewFilter(level);
        LeakyData data = Data(
            note: "Please call " + Client + " tomorrow.",
            notes: ["fine", "see " + Client],
            byName: new Dictionary<string, string> { [Client] = "ok" },
            payload: "{\"owner\":\"" + Client + "\",\"items\":[\"a " + Client + " b\"]}");

        string json = Run(filter, data);

        json.Should().NotContain(Client);
        json.Split(alias).Length.Should().Be(6, "five tokens carry the alias: sentence, list item, key, payload value, payload array item");
        filter.TripwireCatches.Should().Be(5);
        using JsonDocument parsed = JsonDocument.Parse(json);
        parsed.RootElement.GetProperty("data").GetProperty("payload").GetProperty("owner").GetString().Should().Be(alias);
        parsed.RootElement.GetProperty("data").GetProperty("byName").EnumerateObject().Single().Name.Should().Be(alias);
    }

    [Fact]
    public void A_known_value_that_is_only_part_of_a_longer_word_is_not_replaced()
    {
        (EgressFilter filter, _) = NewFilter(PrivacyLevel.Protected);

        string json = Run(filter, Data(note: Client + "S and x" + Client));

        json.Should().Contain(Client + "S");
        filter.TripwireCatches.Should().Be(0);
    }

    [Fact]
    public void A_revit_ui_text_equal_to_a_known_value_stays_in_clear_and_is_not_counted()
    {
        (EgressFilter filter, _) = NewFilter(PrivacyLevel.Protected);

        string json = Run(filter, Data(label: new ModelText(Client, false, DataClass.RevitUi)));

        json.Should().Contain(Client);
        filter.TripwireCatches.Should().Be(0);
    }

    [Fact]
    public void A_revealed_alias_stays_in_clear_and_is_not_counted()
    {
        (EgressFilter filter, _) = NewFilter(PrivacyLevel.Protected, reveal: true);

        string json = Run(filter, Data(note: "for " + Client));

        json.Should().Contain(Client);
        filter.TripwireCatches.Should().Be(0);
    }

    [Theory]
    [MemberData(nameof(ProtectedAndStrict))]
    public void A_response_without_known_value_is_identical_with_and_without_the_tripwire(PrivacyLevel level)
    {
        // An empty alias table switches the tripwire off: the output is what the filter produced alone.
        LeakyData data = Data(note: "Level 1 \"quoted\" é", notes: ["a", "b"], byName: new Dictionary<string, string> { ["k"] = "v" }, payload: "{\"n\":1.50,\"b\":true}");
        (EgressFilter withTripwire, _) = NewFilter(level);
        var without = new EgressFilter(level, new AliasTable());

        Run(withTripwire, data).Should().Be(Run(without, data));
        withTripwire.TripwireCatches.Should().Be(0);
    }

    [Fact]
    public void Escaped_characters_do_not_hide_a_value()
    {
        const string value = "Café \"Étoile\" 東京 Ünï";
        var table = new AliasTable();
        string alias = table.GetOrAdd(value, Aliases.Client);
        var filter = new EgressFilter(PrivacyLevel.Protected, table);

        // The serialized form holds é, \" and 東 escapes; the scan reads the decoded strings.
        string json = Run(filter, Data(note: "for " + value + "."));

        json.Should().NotContain("Caf").And.Contain(alias);
        filter.TripwireCatches.Should().Be(1);
    }

    [Fact]
    public void A_failing_tripwire_sends_the_internal_error_never_the_unscanned_response()
    {
        (EgressFilter filter, _) = NewFilter(PrivacyLevel.Protected);
        filter.TripwireFault = () => throw new InvalidOperationException("boom");

        ToolCallResult result = filter.Success(new ToolResponse<LeakyData>(Data(note: Client), null, "v1", null, [], [], null), LeakyContext.Default.ToolResponseLeakyData);

        result.IsError.Should().BeTrue();
        result.Content[0].Text.Should().Contain(ErrorCodes.InternalError).And.NotContain(Client);
    }

    [Fact]
    public void An_error_response_with_a_known_value_in_a_plain_string_is_repaired()
    {
        (EgressFilter filter, string alias) = NewFilter(PrivacyLevel.Protected);
        var exception = new BimproxyException(ErrorCodes.InvalidArguments, "Bad argument.", null);

        ToolCallResult result = filter.Failure(exception, "id-" + Client);

        result.IsError.Should().BeTrue();
        result.Content[0].Text.Should().NotContain(Client).And.Contain("id-" + alias);
        filter.TripwireCatches.Should().Be(1);
    }

    [Fact]
    public void A_catch_is_logged_once_per_field_with_the_alias_and_never_the_value()
    {
        var logger = new CapturingLogger();
        EgressTripwire.ResetLogRateLimit();
        EgressFilter.UseTripwireLogger(logger);
        try
        {
            (EgressFilter filter, string alias) = NewFilter(PrivacyLevel.Protected);
            _ = Run(filter, Data(note: Client));
            _ = Run(filter, Data(note: Client + " again"));

            string[] lines = [.. logger.Lines.Where(l => l.Contains("$.data.note", StringComparison.Ordinal))];
            lines.Should().HaveCount(1);
            lines[0].Should().Contain(alias).And.NotContain(Client);
            filter.TripwireCatches.Should().Be(2);
        }
        finally
        {
            EgressFilter.UseTripwireLogger(null);
        }
    }

    [Fact]
    public void The_log_names_the_field_path_and_never_a_dictionary_key_or_a_value()
    {
        var logger = new CapturingLogger();
        EgressTripwire.ResetLogRateLimit();
        EgressFilter.UseTripwireLogger(logger);
        try
        {
            (EgressFilter filter, string alias) = NewFilter(PrivacyLevel.Protected);
            _ = Run(filter, Data(notes: ["see " + Client], byName: new Dictionary<string, string> { [Client] = "ok" }));

            string text = string.Join(" | ", logger.Lines);
            text.Should().Contain("$.data.notes").And.Contain("$.data.byName.[key]").And.Contain(alias);
            text.Should().NotContain(Client).And.NotContain("Canary");
        }
        finally
        {
            EgressFilter.UseTripwireLogger(null);
        }
    }

    private sealed class CapturingLogger : ILogger
    {
        public List<string> Lines { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (Lines)
            {
                Lines.Add(formatter(state, exception));
            }
        }
    }
}
