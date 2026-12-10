// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json.Serialization.Metadata;
using BIMproxy.Contracts.Ipc;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Documents;
using BIMproxy.Contracts.Tools.Elements;
using BIMproxy.Contracts.Tools.Exports;
using BIMproxy.Contracts.Tools.Families;
using BIMproxy.Contracts.Tools.Parameters;
using BIMproxy.Contracts.Tools.Qa;
using BIMproxy.Core.Chains;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Privacy;

namespace BIMproxy.Core.Tests.Privacy;

/// <summary>
/// Blocking leak test (CI): for every tool of the catalog, a response is built with canary values in every model text
/// field (reflection over the result type), each field with the data class declared by the tool. Rendered through the
/// egress filter in Protected and Strict, after the canary project values were harvested, no canary may appear.
/// Also fails when a tool returns a model text field it does not declare in <see cref="ToolDescriptor.ModelFields"/>.
/// </summary>
public sealed class LeakTests
{
    private const string CanaryText =
        "Canary Tower for Canary Client SA, by Jean Canari, jean.canari@example.fr, 06 12 34 56 78, 1 rue du Canari 75001 Paris";

    private static readonly string[] Forbidden =
        ["Canary", "Canari", "example.fr", "12 34 56", "75001", "rue du"];

    public static TheoryData<string> Tools() => [.. ToolCatalog.All.Select(d => d.Name)];

    [Theory]
    [MemberData(nameof(Tools))]
    public void No_canary_leaks_from_any_tool_in_protected_and_strict(string tool)
    {
        ToolDescriptor descriptor = ToolCatalog.All.Single(d => d.Name == tool);
        var undeclared = new List<string>();
        var builder = new CanaryBuilder(descriptor, undeclared);
        object data = builder.Build(descriptor.ResultType, "data")
            ?? throw new InvalidOperationException("No data built for " + tool);
        var document = new DocumentRef("d1", new ModelText("Canary Tower - Jean Canari.rvt", false, DataClass.FilePath, Aliases.File), true);

        undeclared.Should().BeEmpty("every model text field of '{0}' must be declared in ModelFields", tool);

        foreach (PrivacyLevel level in new[] { PrivacyLevel.Protected, PrivacyLevel.Strict })
        {
            string json = Render(level, descriptor, data, document, out int catches);
            foreach (string canary in Forbidden)
            {
                json.Should().NotContainEquivalentOf(canary, "tool '{0}' at level {1} leaked: {2}", tool, level, json);
            }

            // Leak inventory: the egress tripwire is the last net. A catch means a field carries a known value without a data class.
            if (!TripwireKnownFindings.Contains(tool))
            {
                catches.Should().Be(0, "tool '{0}' at level {1}: a field carries a model value without a data class; the tripwire caught it in: {2}", tool, level, json);
            }
        }
    }

    /// <summary>
    /// Tools whose responses are known to carry an unclassified field (the egress tripwire catches it and the leak test is
    /// kept strict for every other tool). Each entry is explained where it is added; fixing the field is the
    /// work of a later lot, which removes the entry.
    /// </summary>
    private static readonly HashSet<string> TripwireKnownFindings = new(StringComparer.Ordinal);

    /// <summary>
    /// Inventory probe (not a gate): fills every plain string field of every tool result with a known value and lists the
    /// fields the tripwire would have to repair, one line per tool and field. Written to the file named by the
    /// BIMPROXY_TRIPWIRE_INVENTORY environment variable when it is set, to feed the lot report.
    /// </summary>
    [Fact]
    public void Plain_string_fields_inventory()
    {
        string? target = Environment.GetEnvironmentVariable("BIMPROXY_TRIPWIRE_INVENTORY");
        if (string.IsNullOrEmpty(target))
        {
            return;
        }

        var lines = new List<string>();
        foreach (ToolDescriptor descriptor in ToolCatalog.All)
        {
            var plain = new List<string>();
            object? data = new CanaryBuilder(descriptor, [], plain).Build(descriptor.ResultType, "data");
            if (data is null)
            {
                continue;
            }

            var document = new DocumentRef("d1", new ModelText("Canary Tower - Jean Canari.rvt", false, DataClass.FilePath, Aliases.File), true);
            _ = Render(PrivacyLevel.Protected, descriptor, data, document, out int catches);
            lines.Add(descriptor.Name + "	catches=" + catches + "	" + string.Join(",", plain.Distinct()));
        }

        System.IO.File.WriteAllLines(target, lines);
    }

    public static TheoryData<string> ChainableTools() =>
        [.. ToolCatalog.All.Where(d => d.Risk == RiskLevel.Read && !d.ExecutesInServer).Select(d => d.Name)];

    /// <summary>
    /// The derived-result entry of read_chain (ADR 0030 §3): every read tool that can be a chain step answers with canary
    /// values through the add-in's filter; a chain copies the whole items of its first array into the result, which the
    /// server's filter renders. No canary may appear, and the copied model fields stay listed in untrustedFields.
    /// </summary>
    [Theory]
    [MemberData(nameof(ChainableTools))]
    public void No_canary_leaks_through_a_read_chain_result(string tool)
    {
        ToolDescriptor descriptor = ToolCatalog.All.Single(d => d.Name == tool);
        object data = new CanaryBuilder(descriptor, []).Build(descriptor.ResultType, "data")
            ?? throw new InvalidOperationException("No data built for " + tool);
        var document = new DocumentRef("d1", new ModelText("Canary Tower - Jean Canari.rvt", false, DataClass.FilePath, Aliases.File), true);

        foreach (PrivacyLevel level in new[] { PrivacyLevel.Protected, PrivacyLevel.Strict })
        {
            using System.Text.Json.JsonDocument inner = System.Text.Json.JsonDocument.Parse(Render(level, descriptor, data, document));
            System.Text.Json.JsonElement envelope = inner.RootElement.Clone();
            string? arrayPath = FirstArrayPath(envelope.GetProperty("data"), "data");
            string from = arrayPath is null ? "$1.data" : "$1." + arrayPath;
            string clause = arrayPath is null
                ? "{\"from\":\"$1.untrustedFields\",\"count\":true}"
                : "{\"from\":\"" + from + "\"}";
            using System.Text.Json.JsonDocument returnClause = System.Text.Json.JsonDocument.Parse(clause);
            ChainReturnResult evaluated = ChainReturnEvaluator.Evaluate(
                ChainReturnSpec.Parse(returnClause.RootElement),
                [new ChainStepResult(envelope, descriptor.ModelFields)],
                level);

            string json = EgressFilter.ForServer().ChainResult(new ChainDerivedResponse(evaluated, [envelope], returnClause.RootElement.Clone(), level == PrivacyLevel.Strict ? "strict" : "protected")
            {
                Document = envelope.GetProperty("document"),
            }).Content[0].Text!;

            foreach (string canary in Forbidden)
            {
                json.Should().NotContainEquivalentOf(canary, "read_chain over '{0}' at level {1} leaked: {2}", tool, level, json);
            }

            if (arrayPath is not null && descriptor.ModelFields.Any(f => f.Path.StartsWith(arrayPath + "[]", StringComparison.Ordinal)))
            {
                json.Should().Contain("\"data.rows[]", "the model fields of '{0}' copied into rows stay untrusted", tool);
            }
        }
    }

    // The first array reached through plain property names (the rows a chain would read), or null.
    private static string? FirstArrayPath(System.Text.Json.JsonElement value, string path)
    {
        if (value.ValueKind != System.Text.Json.JsonValueKind.Object)
        {
            return null;
        }

        foreach (System.Text.Json.JsonProperty property in value.EnumerateObject())
        {
            if (!System.Text.RegularExpressions.Regex.IsMatch(property.Name, "^[A-Za-z_][A-Za-z0-9_]*$"))
            {
                continue;
            }

            if (property.Value.ValueKind == System.Text.Json.JsonValueKind.Array)
            {
                return path + "." + property.Name;
            }

            if (FirstArrayPath(property.Value, path + "." + property.Name) is { } nested)
            {
                return nested;
            }
        }

        return null;
    }

    [Fact]
    public void Errors_with_model_text_details_do_not_leak()
    {
        var error = new BimproxyException(
            ErrorCodes.InvalidArguments,
            "Unknown name.",
            "Pick one of the suggestions.",
            new Dictionary<string, ModelText>(StringComparer.Ordinal)
            {
                ["suggestions"] = new(CanaryText, false, DataClass.Technical),
                ["note"] = new(CanaryText, false, DataClass.FreeText),
            });

        foreach (PrivacyLevel level in new[] { PrivacyLevel.Protected, PrivacyLevel.Strict })
        {
            string json = NewFilter(level).Failure(error, "c1").Content[0].Text!;
            foreach (string canary in Forbidden)
            {
                json.Should().NotContainEquivalentOf(canary);
            }
        }
    }

    [Fact]
    public void Personal_data_found_in_one_field_is_replaced_in_every_field()
    {
        var filter = new EgressFilter(PrivacyLevel.Protected, new AliasTable());
        var error = new BimproxyException(
            ErrorCodes.InvalidArguments,
            "x",
            null,
            new Dictionary<string, ModelText>(StringComparer.Ordinal)
            {
                ["a"] = new("contact jean.dupont@example.com", false, DataClass.FreeText),
                ["b"] = new("JEAN.DUPONT@EXAMPLE.COM again", false, DataClass.Technical),
            });

        string json = filter.Failure(error, "c1").Content[0].Text!;

        json.Should().NotContainEquivalentOf("dupont").And.Contain("EMAIL_1");
    }

    // ---- The seven fields that carried a user or model text without a data class ----

    private const string ClientName = "Dupont";
    private const string FolderAlias = "Dupont-Tour-A";
    private const string ParameterKey = "Dupont Budget";
    private const string ViewTypeText = "Plan Dupont";

    private static (EgressFilter Filter, string ClientAlias) FolderFilter(PrivacyLevel level)
    {
        var table = new AliasTable();
        string alias = table.GetOrAdd(ClientName, Aliases.Client);
        return (new EgressFilter(level, table), alias);
    }

    private static string RenderData<T>(EgressFilter filter, T data, JsonTypeInfo<ToolResponse<T>> typeInfo) =>
        filter.Success(new ToolResponse<T>(data, null, "v1", null, [], [], null), typeInfo).Content[0].Text!;

    private static ModelText Technical(string value) => new(value, false, DataClass.Technical);

    private static WriteResult<T> Written<T>(T data) =>
        new(data, false, "x", [], [], [], [], 0, UndoAvailability.Unavailable("file_operation"));

    private static readonly CheckpointInfo SomeCheckpoint = new(Technical("a"), Technical("a.rvt"), "2026-01-01T00:00:00Z", 1);

    // One response per fixed field: the value of the field is the canary (a client name inside a folder alias, a parameter key
    // or a view type), built the way each handler builds it.
    public static TheoryData<string> FixedFields() =>
    [
        "list_export_settings:data.folders[].alias",
        "export:data.files[].folder",
        "list_family_files:data.items[].folder",
        "save_document:data.data.folder",
        "checkpoint:data.data.folder",
        "apply_parameter_table:data.data.errors[].parameter",
        "get_project_rules:data.naming[].viewType",
    ];

    private static string RenderFixedField(string field, EgressFilter filter)
    {
        ModelText folder = Technical(FolderAlias);
        ContractsJsonContext c = ContractsJsonContext.Default;
        return field.Split(':')[0] switch
        {
            "list_export_settings" => RenderData(filter, new ExportSettingsResult([], [], [], [], [], false, [new ExportFolderInfo(folder, true)]), c.ToolResponseExportSettingsResult),
            "export" => RenderData(filter, new ExportResult("pdf", [new ExportedFile(folder, Technical("a.pdf"), 1)], [], false), c.ToolResponseExportResult),
            "list_family_files" => RenderData(filter, new Page<FamilyFileInfo>([new FamilyFileInfo(folder, Technical("a.rfa"), Technical("a"), 1, false)], 1, null), c.ToolResponsePageFamilyFileInfo),
            "save_document" => RenderData(filter, Written(new SaveDocumentResult(SaveModes.SaveAs, true, "d1", folder, Technical("a.rvt"), 1, false)), c.ToolResponseWriteResultSaveDocumentResult),
            "checkpoint" => RenderData(filter, Written(new CheckpointResult(CheckpointOperations.List, folder, null, [SomeCheckpoint], false)), c.ToolResponseWriteResultCheckpointResult),
            "apply_parameter_table" => RenderData(
                filter,
                Written(new ApplyParameterTableResult(1, 0, 0, 1, 0, 0, [], false, [new ParameterTableRowError(0, "u1", Technical(ParameterKey), "invalid_arguments", Technical("bad"))], false)),
                c.ToolResponseWriteResultApplyParameterTableResult),
            "get_project_rules" => RenderData(
                filter,
                new ProjectRulesResult(true, true, [], [new NamingRuleInfo("views", "name", Technical(ViewTypeText), null, Technical("^x$"), null)], [], null),
                c.ToolResponseProjectRulesResult),
            _ => throw new ArgumentOutOfRangeException(nameof(field)),
        };
    }

    [Theory]
    [MemberData(nameof(FixedFields))]
    public void A_fixed_field_is_rendered_with_its_value_replaced_at_protected_and_strict(string field)
    {
        foreach (PrivacyLevel level in new[] { PrivacyLevel.Protected, PrivacyLevel.Strict })
        {
            (EgressFilter filter, string clientAlias) = FolderFilter(level);

            string json = RenderFixedField(field, filter);

            json.Should().NotContain(ClientName, "{0} at {1}: {2}", field, level, json);
            json.Should().Contain(clientAlias, "{0} at {1}", field, level);
            filter.TripwireCatches.Should().Be(0, "the class of {0} is declared: the tripwire has nothing to repair", field);

            // The same text gives the same rendering on every call.
            RenderFixedField(field, filter).Should().Be(json);
        }
    }

    [Theory]
    [MemberData(nameof(FixedFields))]
    public void A_fixed_field_is_sent_as_it_is_at_open(string field)
    {
        var filter = new EgressFilter(PrivacyLevel.Open, new AliasTable());

        string json = RenderFixedField(field, filter);

        json.Should().Contain(ClientName);
    }

    [Fact]
    public void A_folder_alias_without_a_known_value_is_sent_unchanged()
    {
        (EgressFilter filter, _) = FolderFilter(PrivacyLevel.Strict);

        string json = RenderData(
            filter,
            new ExportSettingsResult([], [], [], [], [], false, [new ExportFolderInfo(Technical("exports"), true)]),
            ContractsJsonContext.Default.ToolResponseExportSettingsResult);

        json.Should().Contain("\"alias\":\"exports\"");
    }

    [Fact]
    public void The_seven_fields_are_model_texts_declared_as_technical_by_their_tools()
    {
        string[] declared =
        [
            "list_export_settings:data.folders[].alias", "export:data.files[].folder", "list_family_files:data.items[].folder",
            "save_document:data.data.folder", "checkpoint:data.data.folder",
            "apply_parameter_table:data.data.errors[].parameter", "get_project_rules:data.naming[].viewType",
        ];
        foreach (string entry in declared)
        {
            string[] parts = entry.Split(':');
            ToolDescriptor descriptor = ToolCatalog.All.Single(d => d.Name == parts[0]);
            descriptor.ModelFields.Should().Contain(f => f.Path == parts[1] && f.Class == DataClass.Technical, entry);
        }
    }

    [Fact]
    public void Get_element_returns_what_was_sent_in_not_found_and_never_the_value_behind_an_alias()
    {
        (EgressFilter filter, string clientAlias) = FolderFilter(PrivacyLevel.Protected);

        string json = RenderData(
            filter,
            new GetElementResult([], ["abc-123-unmatched", clientAlias]),
            ContractsJsonContext.Default.ToolResponseGetElementResult);

        json.Should().Contain("\"abc-123-unmatched\"").And.Contain("\"" + clientAlias + "\"").And.NotContain(ClientName);
        filter.TripwireCatches.Should().Be(0);
    }

    private static EgressFilter NewFilter(PrivacyLevel level)
    {
        // What the harvester registers from Project Information on the first call.
        var table = new AliasTable();
        _ = table.GetOrAdd("Canary Tower", Aliases.Project);
        _ = table.GetOrAdd("Canary Client SA", Aliases.Client);
        _ = table.GetOrAdd("Jean Canari", Aliases.Person);
        _ = table.GetOrAdd("1 rue du Canari 75001 Paris", Aliases.Address);
        return new EgressFilter(level, table);
    }

    private static string Render(PrivacyLevel level, ToolDescriptor descriptor, object data, DocumentRef document) =>
        Render(level, descriptor, data, document, out _);

    private static string Render(PrivacyLevel level, ToolDescriptor descriptor, object data, DocumentRef document, out int tripwireCatches)
    {
        Type responseType = typeof(ToolResponse<>).MakeGenericType(descriptor.ResultType);
        ConstructorInfo constructor = responseType.GetConstructors().OrderByDescending(c => c.GetParameters().Length).First();
        var values = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["data"] = data,
            ["document"] = document,
            ["modelVersion"] = "d1.e.1",
            ["units"] = UnitsInfo.MetresProject,
            ["untrustedFields"] = descriptor.UntrustedFields,
            ["warnings"] = (IReadOnlyList<ToolWarning>)[],
        };
        object response = constructor.Invoke([.. constructor.GetParameters().Select(p => values.TryGetValue(p.Name!, out object? v) ? v : p.DefaultValue)]);
        JsonTypeInfo typeInfo = ContractsJsonContext.Default.GetTypeInfo(responseType)
            ?? throw new InvalidOperationException("ContractsJsonContext misses " + responseType);
        MethodInfo success = typeof(EgressFilter).GetMethod(nameof(EgressFilter.Success))!.MakeGenericMethod(descriptor.ResultType);
        EgressFilter filter = NewFilter(level);
        var result = (ToolCallResult)success.Invoke(filter, [response, typeInfo])!;
        tripwireCatches = filter.TripwireCatches;
        return result.Content[0].Text!;
    }

    private sealed class CanaryBuilder(ToolDescriptor descriptor, List<string> undeclared, List<string>? plainStrings = null)
    {
        private readonly Dictionary<string, DataClass> _declared =
            descriptor.ModelFields.ToDictionary(f => f.Path, f => f.Class, StringComparer.Ordinal);

        public object? Build(Type type, string path, int depth = 0)
        {
            if (depth > 12)
            {
                return null;
            }

            Type? nullable = Nullable.GetUnderlyingType(type);
            if (nullable is not null)
            {
                return Build(nullable, path, depth);
            }

            if (type == typeof(ModelText))
            {
                if (!_declared.TryGetValue(path, out DataClass dataClass))
                {
                    undeclared.Add(path);
                    dataClass = DataClass.FreeText;
                }

                return new ModelText(CanaryText, false, dataClass);
            }

            if (type == typeof(ParameterData))
            {
                return ParameterData.FromText((ModelText)Build(typeof(ModelText), path, depth)!);
            }

            if (type == typeof(string))
            {
                // Probe mode: a known value in every plain string field (the tripwire must then repair it).
                if (plainStrings is null)
                {
                    return "x";
                }

                plainStrings.Add(path);
                return "Canary Client SA";
            }

            if (type == typeof(System.Text.Json.JsonElement))
            {
                // Gateway results are the called tool's own response, covered by that tool's case; schemas are technical.
                using var json = System.Text.Json.JsonDocument.Parse("{\"type\":\"object\"}");
                return json.RootElement.Clone();
            }

            if (type == typeof(bool))
            {
                return true;
            }

            if (type == typeof(int) || type == typeof(long) || type == typeof(double) || type == typeof(float) || type == typeof(short))
            {
                return Convert.ChangeType(1, type, System.Globalization.CultureInfo.InvariantCulture);
            }

            if (type.IsEnum)
            {
                return Enum.GetValues(type).GetValue(0);
            }

            if (type == typeof(Guid))
            {
                return Guid.Empty;
            }

            if (type.IsArray)
            {
                Type element = type.GetElementType()!;
                var array = Array.CreateInstance(element, 1);
                array.SetValue(Build(element, path + "[]", depth + 1), 0);
                return array;
            }

            if (type.IsGenericType && typeof(IEnumerable).IsAssignableFrom(type) && type.GetGenericArguments().Length == 1)
            {
                Type element = type.GetGenericArguments()[0];
                IList list = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(element))!;
                _ = list.Add(Build(element, path + "[]", depth + 1));
                return list;
            }

            if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IReadOnlyDictionary<,>)
                && type.GetGenericArguments()[0] == typeof(string))
            {
                // Dictionaries keyed by ElementId (query_elements types and levels): one entry, declared as path.*.field.
                Type valueType = type.GetGenericArguments()[1];
                var map = (IDictionary)Activator.CreateInstance(typeof(Dictionary<,>).MakeGenericType(typeof(string), valueType))!;
                map["1"] = Build(valueType, path + ".*", depth + 1);
                return map;
            }

            if (type.IsInterface || type.IsAbstract || type == typeof(object))
            {
                return null;
            }

            ConstructorInfo? constructor = type.GetConstructors().OrderByDescending(c => c.GetParameters().Length).FirstOrDefault();
            if (constructor is null)
            {
                return Activator.CreateInstance(type);
            }

            object?[] arguments = [.. constructor.GetParameters().Select(p => Build(p.ParameterType, path + "." + CamelCase(p.Name!), depth + 1))];
            return constructor.Invoke(arguments);
        }

        private static string CamelCase(string name) => char.ToLowerInvariant(name[0]) + name.Substring(1);
    }
}
