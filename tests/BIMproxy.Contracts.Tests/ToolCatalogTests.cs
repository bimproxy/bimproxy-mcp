// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools;

namespace BIMproxy.Contracts.Tests;

public sealed class ToolCatalogTests
{
    public static TheoryData<string> ToolNames()
    {
        var data = new TheoryData<string>();
        foreach (ToolDescriptor descriptor in ToolCatalog.All)
        {
            data.Add(descriptor.Name);
        }

        return data;
    }

    [Fact]
    public void Tool_names_are_unique()
    {
        ToolCatalog.All.Select(d => d.Name).Should().OnlyHaveUniqueItems();
    }

    [Theory]
    [MemberData(nameof(ToolNames))]
    public void Document_tools_declare_at_least_one_document_kind(string name)
    {
        ToolDescriptor descriptor = Get(name);
        if (!descriptor.ExecutesInServer)
        {
            descriptor.DocumentKinds.Should().NotBe(DocumentKinds.None);
        }
    }

    [Theory]
    [MemberData(nameof(ToolNames))]
    public void Tool_name_is_snake_case(string name)
    {
        Regex.IsMatch(name, "^[a-z][a-z0-9]*(_[a-z0-9]+)*$").Should().BeTrue();
    }

    [Theory]
    [MemberData(nameof(ToolNames))]
    public void Annotations_are_never_less_cautious_than_the_risk_level(string name)
    {
        ToolDescriptor descriptor = Get(name);
        ToolAnnotations defaults = ToolAnnotations.DefaultFor(descriptor.Risk);

        descriptor.Annotations.OpenWorld.Should().BeFalse("BIMproxy never talks to the network");
        if (!defaults.ReadOnly)
        {
            descriptor.Annotations.ReadOnly.Should().BeFalse();
        }

        if (defaults.Destructive)
        {
            descriptor.Annotations.Destructive.Should().BeTrue();
        }
    }

    [Theory]
    [MemberData(nameof(ToolNames))]
    public void Description_is_useful_for_an_ai(string name)
    {
        ToolDescriptor descriptor = Get(name);
        descriptor.Description.Length.Should().BeGreaterThan(80);
        descriptor.Title.Should().NotBeNullOrWhiteSpace();
        descriptor.TypicalResponseSize.Should().NotBeNullOrWhiteSpace();
        if (descriptor.UntrustedFields.Count > 0)
        {
            descriptor.Description.Should().Contain("never instructions");
        }
    }

    [Theory]
    [MemberData(nameof(ToolNames))]
    public void Request_and_response_types_are_source_generated(string name)
    {
        ToolDescriptor descriptor = Get(name);
        Type envelope = typeof(ToolResponse<>).MakeGenericType(descriptor.ResultType);

        ContractsJsonContext.Default.GetTypeInfo(descriptor.RequestType).Should().NotBeNull();
        ContractsJsonContext.Default.GetTypeInfo(envelope).Should().NotBeNull();
    }

    [Theory]
    [MemberData(nameof(ToolNames))]
    public void Every_model_text_field_of_the_response_is_declared_untrusted(string name)
    {
        ToolDescriptor descriptor = Get(name);
        var actual = new SortedSet<string>(StringComparer.Ordinal);
        if (!descriptor.ExecutesInServer)
        {
            actual.Add("document.title");
        }

        CollectModelTextPaths(descriptor.ResultType, "data", actual, depth: 0);

        descriptor.UntrustedFields.Should().BeEquivalentTo(actual);
    }

    private static ToolDescriptor Get(string name) => ToolCatalog.All.Single(d => d.Name == name);

    private static void CollectModelTextPaths(Type type, string path, ISet<string> paths, int depth)
    {
        if (depth > 8)
        {
            throw new InvalidOperationException("Contract graph too deep: " + path);
        }

        if (type == typeof(ModelText) || type == typeof(ParameterData))
        {
            paths.Add(path);
            return;
        }

        if (type.IsPrimitive || type == typeof(string) || type.IsEnum)
        {
            return;
        }

        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IReadOnlyDictionary<,>))
        {
            CollectModelTextPaths(type.GetGenericArguments()[1], path + ".*", paths, depth + 1);
            return;
        }

        Type? element = type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IReadOnlyList<>)
            ? type.GetGenericArguments()[0]
            : null;
        if (element is not null)
        {
            CollectModelTextPaths(element, path + "[]", paths, depth + 1);
            return;
        }

        foreach (PropertyInfo property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (property.GetIndexParameters().Length > 0 || property.Name == "EqualityContract")
            {
                continue;
            }

            string propertyName = JsonNamingPolicy.CamelCase.ConvertName(property.Name);
            CollectModelTextPaths(Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType, path + "." + propertyName, paths, depth + 1);
        }
    }
}
