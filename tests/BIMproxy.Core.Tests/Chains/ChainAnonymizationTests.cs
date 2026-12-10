// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Tools;
using BIMproxy.Core.Chains;
using BIMproxy.Core.Errors;

namespace BIMproxy.Core.Tests.Chains;

/// <summary>
/// Regression net of ADR 0030 §3: whatever the clause, the evaluator builds no text. Every string of its output is a
/// copy of a string of its input, every property name is a fixed name, an input name or a name written in
/// the request, and every copied model text sits on an output model field of (at least) its source class.
/// </summary>
public sealed class ChainAnonymizationTests
{
    private static readonly HashSet<string> FixedNames = new(StringComparer.Ordinal)
    {
        "rows", "groups", "key", "count", "sum", "min", "max", "total", "returned", "truncated", "incomparable", "skippedValues",
    };

    private static readonly ModelField[] FirstFields =
    [
        new("document.title", DataClass.FilePath),
        new("data.items[].name", DataClass.Technical),
        new("data.items[].comment", DataClass.FreeText),
        new("data.items[].cat", DataClass.Technical),
        new("data.items[].nested.label", DataClass.Person),
        new("data.types.*.name", DataClass.Technical),
    ];

    private static readonly ModelField[] SecondFields =
    [
        new("data.items[].title", DataClass.FilePath),
        new("data.items[].kind", DataClass.Technical),
    ];

    [Fact]
    public void No_evaluator_path_produces_text_that_is_not_a_copy_of_an_input_value()
    {
        int evaluated = 0;
        for (int seed = 1; seed <= 12; seed++)
        {
            var random = new Random(seed);
            var classOfValue = new Dictionary<string, DataClass?>(StringComparer.Ordinal);
            var inputNames = new HashSet<string>(StringComparer.Ordinal);
            ChainStepResult first = new(BuildFirst(random), FirstFields);
            ChainStepResult second = new(BuildSecond(random), SecondFields);
            Collect(first.Envelope, string.Empty, FirstFields, classOfValue, inputNames);
            Collect(second.Envelope, string.Empty, SecondFields, classOfValue, inputNames);

            foreach (ChainReturnSpec spec in Specs())
            {
                foreach (PrivacyLevel privacy in new[] { PrivacyLevel.Protected, PrivacyLevel.Strict, PrivacyLevel.Open })
                {
                    ChainReturnResult result;
                    try
                    {
                        result = ChainReturnEvaluator.Evaluate(spec, [first, second], privacy);
                    }
                    catch (BimproxyException)
                    {
                        // Refused clauses (strict free text, invalid combinations) produce no output to check.
                        continue;
                    }

                    evaluated++;
                    var requestNames = new HashSet<string>(spec.Joins.Select(j => j.As), StringComparer.Ordinal);
                    requestNames.UnionWith(spec.Select.Concat(spec.GroupBy).Concat(spec.Sum).Concat(spec.Min).Concat(spec.Max).SelectMany(f => f.Split('.')));
                    CheckOutput(result, string.Empty, result.Data, classOfValue, inputNames, requestNames);
                }
            }
        }

        evaluated.Should().BeGreaterThan(1000, "the clause matrix must really be exercised");
    }

    private static IEnumerable<ChainReturnSpec> Specs()
    {
        string[] froms = ["$1.data.items", "$1.data.items[*]", "$1.data.items[*].nested", "$2.data.items"];
        ChainJoin[][] joins =
        [
            [],
            [new ChainJoin("$2.data.items", "hostId", "id", "j")],
            [new ChainJoin("$2.data.items[*]", "hostId", "id", "j", ChainJoinKind.Left)],
            [new ChainJoin("$2.data.items", "hostId", "id", "j", ChainJoinKind.Anti)],
            [new ChainJoin("$2.data.items", "cat", "kind", "j", ChainJoinKind.Left), new ChainJoin("$1.data.items", "j.id", "hostId", "k", ChainJoinKind.Left)],
        ];
        ChainCondition[][] wheres =
        [
            [],
            [new ChainCondition("num", ChainComparison.Gt, Value: Number("0.5"))],
            [new ChainCondition("num", ChainComparison.Ne, OtherField: "id", Tolerance: new ChainTolerance(null, 0.1m))],
            [new ChainCondition("name", ChainComparison.Ne, Value: Text("name-1"))],
            [new ChainCondition("comment", ChainComparison.Eq, OtherField: "cat")],
            [new ChainCondition("comment", ChainComparison.Missing)],
            [new ChainCondition("j.size", ChainComparison.Le, OtherField: "num", Tolerance: new ChainTolerance(0.25m, null))],
        ];
        Func<ChainReturnSpec, ChainReturnSpec>[] outputs =
        [
            s => s,
            s => s with { Select = ["id", "name", "comment", "nested", "j.title", "k"] },
            s => s with { Select = ["j"], Limit = 3 },
            s => s with { GroupBy = ["cat"], Count = true, Sum = ["num"], Min = ["num", "id"], Max = ["j.size"] },
            s => s with { GroupBy = ["j.kind", "comment"], Count = true },
            s => s with { Count = true, Sum = ["num", "j.size"], Min = ["num"], Max = ["num"] },
        ];

        foreach (string from in froms)
        {
            foreach (ChainJoin[] join in joins)
            {
                foreach (ChainCondition[] where in wheres)
                {
                    foreach (Func<ChainReturnSpec, ChainReturnSpec> output in outputs)
                    {
                        yield return output(new ChainReturnSpec { From = from, Joins = join, Where = where });
                    }
                }
            }
        }
    }

    private static JsonElement BuildFirst(Random random)
    {
        var builder = new StringBuilder("{\"data\":{\"items\":[");
        int count = random.Next(0, 25);
        for (int i = 0; i < count; i++)
        {
            if (i > 0)
            {
                builder.Append(',');
            }

            string comment = random.Next(4) switch
            {
                0 => "\"\"",
                1 => "\"[MASKED:FreeText:" + random.Next(0, 9).ToString(CultureInfo.InvariantCulture) + "]\"",
                2 => "null",
                _ => "\"comment-" + random.Next(0, 6).ToString(CultureInfo.InvariantCulture) + "\"",
            };
            string num = random.Next(5) == 0
                ? "\"num-" + i.ToString(CultureInfo.InvariantCulture) + "\""
                : (random.Next(-300, 300) / 100.0).ToString("0.##", CultureInfo.InvariantCulture);
            string host = random.Next(5) == 0 ? "null" : random.Next(0, 8).ToString(CultureInfo.InvariantCulture);
            builder.Append(CultureInfo.InvariantCulture, $"{{\"id\":{i},\"hostId\":{host},\"name\":\"name-{random.Next(0, 4)}\",\"comment\":{comment},")
                .Append(CultureInfo.InvariantCulture, $"\"cat\":\"cat-{random.Next(0, 3)}\",\"num\":{num},\"tags\":[\"tag-{i}\"],")
                .Append(CultureInfo.InvariantCulture, $"\"nested\":{{\"label\":\"label-{i}\",\"id\":{i}}}}}");
        }

        builder.Append("],\"types\":{\"7\":{\"name\":\"type-7\"}}},\"document\":{\"title\":\"FILE_1\"},\"modelVersion\":\"v-1\"}");
        return ChainReturnEvaluatorTests.Json(builder.ToString());
    }

    private static JsonElement BuildSecond(Random random)
    {
        var builder = new StringBuilder("{\"data\":{\"items\":[");
        int count = random.Next(0, 10);
        for (int i = 0; i < count; i++)
        {
            if (i > 0)
            {
                builder.Append(',');
            }

            builder.Append(CultureInfo.InvariantCulture, $"{{\"id\":{random.Next(0, 8)},\"title\":\"title-{i}\",\"kind\":\"kind-{random.Next(0, 2)}\",")
                .Append(CultureInfo.InvariantCulture, $"\"size\":{(random.Next(0, 400) / 100.0).ToString("0.##", CultureInfo.InvariantCulture)}}}");
        }

        builder.Append("]}}");
        return ChainReturnEvaluatorTests.Json(builder.ToString());
    }

    private static void Collect(
        JsonElement element,
        string path,
        ModelField[] fields,
        Dictionary<string, DataClass?> classOfValue,
        HashSet<string> names)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (JsonProperty property in element.EnumerateObject())
                {
                    names.Add(property.Name);
                    Collect(property.Value, path.Length == 0 ? property.Name : path + "." + property.Name, fields, classOfValue, names);
                }

                break;

            case JsonValueKind.Array:
                foreach (JsonElement item in element.EnumerateArray())
                {
                    Collect(item, path + "[]", fields, classOfValue, names);
                }

                break;

            case JsonValueKind.String:
                DataClass? dataClass = fields.Where(f => Matches(f.Path, path)).Select(f => (DataClass?)f.Class).FirstOrDefault();
                string value = element.GetString()!;
                if (classOfValue.TryGetValue(value, out DataClass? known) && known != dataClass)
                {
                    throw new InvalidOperationException("Test data must give each string a single class: " + value);
                }

                classOfValue[value] = dataClass;
                break;
        }
    }

    private static void CheckOutput(
        ChainReturnResult result,
        string path,
        JsonElement element,
        Dictionary<string, DataClass?> classOfValue,
        HashSet<string> inputNames,
        HashSet<string> requestNames)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (JsonProperty property in element.EnumerateObject())
                {
                    bool known = FixedNames.Contains(property.Name) || inputNames.Contains(property.Name) || requestNames.Contains(property.Name);
                    known.Should().BeTrue("property name '{0}' must not be built", property.Name);
                    CheckOutput(result, path.Length == 0 ? property.Name : path + "." + property.Name, property.Value, classOfValue, inputNames, requestNames);
                }

                break;

            case JsonValueKind.Array:
                foreach (JsonElement item in element.EnumerateArray())
                {
                    CheckOutput(result, path + "[]", item, classOfValue, inputNames, requestNames);
                }

                break;

            case JsonValueKind.String:
                string value = element.GetString()!;
                classOfValue.Should().ContainKey(value, "every output string at '{0}' is a copy of an input string", path);
                if (classOfValue[value] is { } source)
                {
                    result.ModelFields
                        .Where(f => Matches(f.Path, path))
                        .Select(f => f.Class)
                        .Should().Contain(c => c == source || c == DataClass.FreeText, "model text at '{0}' keeps the class of its source", path);
                }

                break;
        }
    }

    // Matches a ModelField pattern ('rows[].types.*.name') against a concrete path ('rows[].types.7.name').
    private static bool Matches(string pattern, string path)
    {
        string[] expected = Tokens(pattern);
        string[] actual = Tokens(path);
        return expected.Length == actual.Length
            && expected.Zip(actual).All(p => string.Equals(p.First, p.Second, StringComparison.Ordinal)
                || (string.Equals(p.First, "*", StringComparison.Ordinal) && !string.Equals(p.Second, "[]", StringComparison.Ordinal)));
    }

    private static string[] Tokens(string path) =>
        path.Replace("[]", ".[]", StringComparison.Ordinal).Split('.', StringSplitOptions.RemoveEmptyEntries);

    private static JsonElement Number(string json) => ChainReturnEvaluatorTests.Json(json);

    private static JsonElement Text(string text) => ChainReturnEvaluatorTests.Json(JsonSerializer.Serialize(text));
}
