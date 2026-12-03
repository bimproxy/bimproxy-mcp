// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using System.Text.RegularExpressions;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Core.Errors;

namespace BIMproxy.Core.Privacy;

/// <summary>
/// Pure write-side alias rehydrator (docs/adr/0020-write-pipeline.md §6).
/// Walks write requests via their source-generated <see cref="JsonTypeInfo{T}"/> and replaces BIMproxy aliases
/// inside properties marked with <see cref="ModelTextInputAttribute"/> with the real project values before
/// <c>Plan</c> runs. Leaves non-marked fields untouched, honours the <c>\ALIAS_1</c> escape for literal
/// alias-shaped tokens, refuses unknown alias-shaped tokens with <see cref="ErrorCodes.UnknownAlias"/>,
/// and is a no-op under <see cref="PrivacyLevel.Open"/>.
/// </summary>
public static class AliasRehydrator
{
    private static readonly Regex AliasOrEscapedTokenPattern = new(
        @"(?<escape>\\)?(?<token>" + Aliases.AliasPattern.ToString() + ")",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly ConcurrentDictionary<Type, TypePlan> PlanCache = new();

    /// <summary>
    /// Rehydrates BIMproxy aliases in a single model-text string.
    /// Under <see cref="PrivacyLevel.Open"/>, returns <paramref name="text"/> unchanged.
    /// </summary>
    /// <param name="text">Text sent by the AI.</param>
    /// <param name="level">Active privacy level.</param>
    /// <param name="aliases">Alias table of the target project.</param>
    /// <returns>The rehydrated text ready for Revit.</returns>
    /// <exception cref="BimproxyException">Thrown with <see cref="ErrorCodes.UnknownAlias"/> when an unescaped alias-shaped token is not in <paramref name="aliases"/>.</exception>
    public static string RehydrateText(string text, PrivacyLevel level, AliasTable aliases)
    {
        if (text is null)
        {
            throw new ArgumentNullException(nameof(text));
        }

        if (aliases is null)
        {
            throw new ArgumentNullException(nameof(aliases));
        }

        if (level == PrivacyLevel.Open || text.Length == 0)
        {
            return text;
        }

        var unknown = new List<string>();
        string result = RehydrateTextCore(text, aliases, unknown, out _);
        if (unknown.Count > 0)
        {
            throw CreateUnknownAliasException(unknown);
        }

        return result;
    }

    /// <summary>
    /// Rehydrates BIMproxy aliases in a single model-text string using the active <see cref="EgressFilter"/>.
    /// </summary>
    /// <param name="text">Text sent by the AI.</param>
    /// <param name="egress">Egress filter for the target project.</param>
    /// <returns>The rehydrated text ready for Revit.</returns>
    public static string RehydrateText(string text, EgressFilter egress)
    {
        if (egress is null)
        {
            throw new ArgumentNullException(nameof(egress));
        }

        return RehydrateText(text, egress.Level, egress.AliasTable);
    }

    /// <summary>
    /// Walks <paramref name="request"/> using <paramref name="typeInfo"/> and rehydrates every string found in
    /// properties marked with <see cref="ModelTextInputAttribute"/>. Returns <paramref name="request"/> unchanged
    /// when <paramref name="egress"/> is <see cref="PrivacyLevel.Open"/> or when no property requires rehydration.
    /// </summary>
    /// <typeparam name="TRequest">Write request type.</typeparam>
    /// <param name="request">Deserialized write request.</param>
    /// <param name="typeInfo">Source-generated JSON metadata for <typeparamref name="TRequest"/>.</param>
    /// <param name="egress">Egress filter carrying the privacy level and project alias table.</param>
    /// <returns>A request instance whose <see cref="ModelTextInputAttribute"/> strings contain real values.</returns>
    public static TRequest Rehydrate<TRequest>(TRequest request, JsonTypeInfo<TRequest> typeInfo, EgressFilter egress)
    {
        if (egress is null)
        {
            throw new ArgumentNullException(nameof(egress));
        }

        return Rehydrate(request, typeInfo, egress.Level, egress.AliasTable);
    }

    /// <summary>
    /// Walks <paramref name="request"/> using <paramref name="typeInfo"/> and rehydrates every string found in
    /// properties marked with <see cref="ModelTextInputAttribute"/>.
    /// </summary>
    /// <typeparam name="TRequest">Write request type.</typeparam>
    /// <param name="request">Deserialized write request.</param>
    /// <param name="typeInfo">Source-generated JSON metadata for <typeparamref name="TRequest"/>.</param>
    /// <param name="level">Active privacy level.</param>
    /// <param name="aliases">Project alias table.</param>
    /// <returns>A request instance whose <see cref="ModelTextInputAttribute"/> strings contain real values.</returns>
    public static TRequest Rehydrate<TRequest>(
        TRequest request,
        JsonTypeInfo<TRequest> typeInfo,
        PrivacyLevel level,
        AliasTable aliases)
    {
        if (request is null)
        {
            throw new ArgumentNullException(nameof(request));
        }

        if (typeInfo is null)
        {
            throw new ArgumentNullException(nameof(typeInfo));
        }

        if (aliases is null)
        {
            throw new ArgumentNullException(nameof(aliases));
        }

        if (level == PrivacyLevel.Open)
        {
            return request;
        }

        TypePlan plan = GetOrBuildPlan(typeInfo, new HashSet<Type>());
        if (!plan.HasModelTextInputs)
        {
            return request;
        }

        JsonNode? root = JsonSerializer.SerializeToNode(request, typeInfo);
        if (root is null)
        {
            return request;
        }

        var unknown = new List<string>();
        bool changed = RewriteNode(root, plan, aliases, unknown);
        if (unknown.Count > 0)
        {
            throw CreateUnknownAliasException(unknown);
        }

        if (!changed)
        {
            return request;
        }

        return JsonSerializer.Deserialize(root, typeInfo)
            ?? throw new InvalidOperationException("Failed to deserialize rehydrated request.");
    }

    private static string RehydrateTextCore(string text, AliasTable aliases, List<string> unknown, out bool changed)
    {
        bool anyChange = false;
        string replaced = AliasOrEscapedTokenPattern.Replace(text, match =>
        {
            string token = match.Groups["token"].Value;
            if (match.Groups["escape"].Success)
            {
                anyChange = true;
                return token;
            }

            if (aliases.TryResolve(token, out string realValue))
            {
                anyChange = true;
                return realValue;
            }

            if (!unknown.Contains(token, StringComparer.Ordinal))
            {
                unknown.Add(token);
            }

            return match.Value;
        });

        changed = anyChange;
        return replaced;
    }

    private static bool RewriteNode(JsonNode node, TypePlan plan, AliasTable aliases, List<string> unknown)
    {
        if (node is not JsonObject obj)
        {
            return false;
        }

        bool changed = false;
        foreach (PropertyPlan prop in plan.Properties)
        {
            if (!obj.TryGetPropertyValue(prop.JsonName, out JsonNode? child) || child is null)
            {
                continue;
            }

            if (prop.IsModelTextInput)
            {
                if (child is JsonValue valueNode && valueNode.TryGetValue(out string? str) && str is not null)
                {
                    string replaced = RehydrateTextCore(str, aliases, unknown, out bool strChanged);
                    if (strChanged)
                    {
                        obj[prop.JsonName] = JsonValue.Create(replaced);
                        changed = true;
                    }
                }
                else if (child is JsonArray array)
                {
                    for (int i = 0; i < array.Count; i++)
                    {
                        if (array[i] is JsonValue itemVal && itemVal.TryGetValue(out string? itemStr) && itemStr is not null)
                        {
                            string replaced = RehydrateTextCore(itemStr, aliases, unknown, out bool itemChanged);
                            if (itemChanged)
                            {
                                array[i] = JsonValue.Create(replaced);
                                changed = true;
                            }
                        }
                    }
                }
            }
            else if (prop.ElementPlan is not null && child is JsonArray array)
            {
                foreach (JsonNode? item in array)
                {
                    if (item is not null && RewriteNode(item, prop.ElementPlan, aliases, unknown))
                    {
                        changed = true;
                    }
                }
            }
            else if (prop.ChildPlan is not null)
            {
                if (RewriteNode(child, prop.ChildPlan, aliases, unknown))
                {
                    changed = true;
                }
            }
        }

        return changed;
    }

    private static TypePlan GetOrBuildPlan(JsonTypeInfo typeInfo, HashSet<Type> visiting)
    {
        if (PlanCache.TryGetValue(typeInfo.Type, out TypePlan? cached))
        {
            return cached;
        }

        if (!visiting.Add(typeInfo.Type))
        {
            return TypePlan.Empty;
        }

        try
        {
            if (typeInfo.Kind != JsonTypeInfoKind.Object)
            {
                return TypePlan.Empty;
            }

            var properties = new List<PropertyPlan>();
            foreach (JsonPropertyInfo prop in typeInfo.Properties)
            {
                if (HasModelTextInputAttribute(typeInfo.Type, prop))
                {
                    properties.Add(new PropertyPlan(prop.Name, IsModelTextInput: true, ChildPlan: null, ElementPlan: null));
                    continue;
                }

                Type propertyType = Nullable.GetUnderlyingType(prop.PropertyType) ?? prop.PropertyType;
                if (propertyType == typeof(string) || propertyType.IsPrimitive || propertyType.IsEnum || propertyType == typeof(decimal))
                {
                    continue;
                }

                if (TryGetCollectionElementType(propertyType, out Type? elementType)
                    && elementType is not null
                    && elementType != typeof(string)
                    && TryGetTypeInfo(typeInfo.Options, elementType, out JsonTypeInfo? elemTypeInfo)
                    && elemTypeInfo is not null)
                {
                    TypePlan elemPlan = GetOrBuildPlan(elemTypeInfo, visiting);
                    if (elemPlan.HasModelTextInputs)
                    {
                        properties.Add(new PropertyPlan(prop.Name, IsModelTextInput: false, ChildPlan: null, ElementPlan: elemPlan));
                    }

                    continue;
                }

                if (TryGetTypeInfo(typeInfo.Options, propertyType, out JsonTypeInfo? childTypeInfo)
                    && childTypeInfo is not null
                    && childTypeInfo.Kind == JsonTypeInfoKind.Object)
                {
                    TypePlan childPlan = GetOrBuildPlan(childTypeInfo, visiting);
                    if (childPlan.HasModelTextInputs)
                    {
                        properties.Add(new PropertyPlan(prop.Name, IsModelTextInput: false, ChildPlan: childPlan, ElementPlan: null));
                    }
                }
            }

            TypePlan built = properties.Count == 0 ? TypePlan.Empty : new TypePlan(properties);
            PlanCache.TryAdd(typeInfo.Type, built);
            return built;
        }
        finally
        {
            _ = visiting.Remove(typeInfo.Type);
        }
    }

    private static bool TryGetTypeInfo(JsonSerializerOptions options, Type type, out JsonTypeInfo? typeInfo) =>
        options.TryGetTypeInfo(type, out typeInfo);

    private static bool TryGetCollectionElementType(Type type, out Type? elementType)
    {
        if (type.IsArray)
        {
            elementType = type.GetElementType();
            return elementType is not null;
        }

        if (type == typeof(string) || !typeof(IEnumerable).IsAssignableFrom(type))
        {
            elementType = null;
            return false;
        }

        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IEnumerable<>))
        {
            elementType = type.GetGenericArguments()[0];
            return true;
        }

        foreach (Type iface in type.GetInterfaces())
        {
            if (iface.IsGenericType && iface.GetGenericTypeDefinition() == typeof(IEnumerable<>))
            {
                elementType = iface.GetGenericArguments()[0];
                return true;
            }
        }

        elementType = null;
        return false;
    }

    private static bool HasModelTextInputAttribute(Type declaringType, JsonPropertyInfo prop)
    {
        if (prop.AttributeProvider is not null
            && prop.AttributeProvider.IsDefined(typeof(ModelTextInputAttribute), inherit: true))
        {
            return true;
        }

        PropertyInfo? clrProperty = FindClrProperty(declaringType, prop.Name);
        if (clrProperty is not null && clrProperty.IsDefined(typeof(ModelTextInputAttribute), inherit: true))
        {
            return true;
        }

        string matchName = clrProperty?.Name ?? prop.Name;
        foreach (ConstructorInfo ctor in declaringType.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
        {
            foreach (ParameterInfo parameter in ctor.GetParameters())
            {
                if (string.Equals(parameter.Name, matchName, StringComparison.OrdinalIgnoreCase)
                    && parameter.IsDefined(typeof(ModelTextInputAttribute), inherit: true))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static PropertyInfo? FindClrProperty(Type type, string jsonName)
    {
        foreach (PropertyInfo property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            JsonPropertyNameAttribute? explicitName = property.GetCustomAttribute<JsonPropertyNameAttribute>(inherit: true);
            if (explicitName is not null && string.Equals(explicitName.Name, jsonName, StringComparison.Ordinal))
            {
                return property;
            }

            if (string.Equals(property.Name, jsonName, StringComparison.OrdinalIgnoreCase))
            {
                return property;
            }
        }

        return null;
    }

    private static BimproxyException CreateUnknownAliasException(List<string> unknownAliases) =>
        new(
            ErrorCodes.UnknownAlias,
            "The text contains one or more aliases that BIMproxy never issued for this project.",
            "Use only aliases returned by BIMproxy in this project. To write a literal alias-shaped token such as PROJECT_1, escape it as \\PROJECT_1.",
            ErrorDetails.Technical(("unknownAliases", string.Join(", ", unknownAliases))));

    private sealed class TypePlan
    {
        public static readonly TypePlan Empty = new(Array.Empty<PropertyPlan>());

        public TypePlan(IReadOnlyList<PropertyPlan> properties)
        {
            Properties = properties;
        }

        public IReadOnlyList<PropertyPlan> Properties { get; }

        public bool HasModelTextInputs => Properties.Count > 0;
    }

    private sealed record PropertyPlan(
        string JsonName,
        bool IsModelTextInput,
        TypePlan? ChildPlan,
        TypePlan? ElementPlan);
}
