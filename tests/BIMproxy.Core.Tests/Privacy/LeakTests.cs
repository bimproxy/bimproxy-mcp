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
            string json = Render(level, descriptor, data, document);
            foreach (string canary in Forbidden)
            {
                json.Should().NotContainEquivalentOf(canary, "tool '{0}' at level {1} leaked: {2}", tool, level, json);
            }
        }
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

    private static string Render(PrivacyLevel level, ToolDescriptor descriptor, object data, DocumentRef document)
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
        var result = (ToolCallResult)success.Invoke(NewFilter(level), [response, typeInfo])!;
        return result.Content[0].Text!;
    }

    private sealed class CanaryBuilder(ToolDescriptor descriptor, List<string> undeclared)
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
                return "x";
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
