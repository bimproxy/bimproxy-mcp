// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using BIMproxy.Contracts.Model;
using BIMproxy.Contracts.Privacy;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools.Geometry;

namespace BIMproxy.Core.Geometry.References;

/// <summary>
/// Walks a write request through its <see cref="JsonTypeInfo{T}"/> (like <c>AliasRehydrator</c>) and replaces every
/// geometric reference of a <see cref="PlanPointInput"/> field by the point it resolves to (ADR 0033). A request without any
/// reference is returned as it is and the resolver is never called.
/// </summary>
public static class PointReferenceWalker
{
    private static readonly ConcurrentDictionary<Type, TypePlan> PlanCache = new();

    /// <summary>Resolves the references of a request.</summary>
    /// <typeparam name="TRequest">Request type.</typeparam>
    /// <param name="request">The request.</param>
    /// <param name="typeInfo">Source-generated metadata of the request.</param>
    /// <param name="resolve">Resolves one reference; called only when the request holds a reference.</param>
    /// <param name="resolved">The references and their points, in order, at most <see cref="ResolvedReference.MaxListed"/>; null when none.</param>
    /// <returns>The request with coordinates only.</returns>
    public static TRequest Resolve<TRequest>(
        TRequest request,
        JsonTypeInfo<TRequest> typeInfo,
        Func<PointReference, ResolvedPoint> resolve,
        out IReadOnlyList<ResolvedReference>? resolved)
    {
        if (request is null)
        {
            throw new ArgumentNullException(nameof(request));
        }

        if (typeInfo is null)
        {
            throw new ArgumentNullException(nameof(typeInfo));
        }

        if (resolve is null)
        {
            throw new ArgumentNullException(nameof(resolve));
        }

        resolved = null;
        TypePlan plan = GetOrBuildPlan(typeInfo, new HashSet<Type>());
        if (!plan.HasPoints)
        {
            return request;
        }

        JsonNode? root = JsonSerializer.SerializeToNode(request, typeInfo);
        if (root is null)
        {
            return request;
        }

        var found = new List<ResolvedReference>();
        int total = 0;
        if (!Rewrite(root, plan, resolve, found, ref total))
        {
            return request;
        }

        resolved = found;
        return JsonSerializer.Deserialize(root, typeInfo)
            ?? throw new InvalidOperationException("Failed to deserialize the request with resolved points.");
    }

    /// <summary>Renders a reference as the JSON text the AI wrote.</summary>
    /// <param name="reference">The reference.</param>
    /// <returns>JSON text.</returns>
    public static string Render(PointReference reference)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            new PlanPointInputJsonConverter().Write(writer, PlanPointInput.FromReference(reference), new JsonSerializerOptions());
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static bool Rewrite(JsonNode node, TypePlan plan, Func<PointReference, ResolvedPoint> resolve, List<ResolvedReference> found, ref int total)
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

            switch (prop.Kind)
            {
                case PlanKind.Point:
                    if (child is JsonObject refObject)
                    {
                        obj[prop.JsonName] = ResolveNode(refObject, resolve, found, ref total);
                        changed = true;
                    }

                    break;
                case PlanKind.PointList:
                    if (child is JsonArray points)
                    {
                        for (int i = 0; i < points.Count; i++)
                        {
                            if (points[i] is JsonObject item)
                            {
                                points[i] = ResolveNode(item, resolve, found, ref total);
                                changed = true;
                            }
                        }
                    }

                    break;
                case PlanKind.Child:
                    changed |= Rewrite(child, prop.Child!, resolve, found, ref total);
                    break;
                default:
                    if (child is JsonArray array)
                    {
                        foreach (JsonNode? element in array)
                        {
                            if (element is not null)
                            {
                                changed |= Rewrite(element, prop.Child!, resolve, found, ref total);
                            }
                        }
                    }

                    break;
            }
        }

        return changed;
    }

    private static JsonArray ResolveNode(JsonObject node, Func<PointReference, ResolvedPoint> resolve, List<ResolvedReference> found, ref int total)
    {
        PlanPointInput input = node.Deserialize(ContractsJsonContext.Default.PlanPointInput)
            ?? throw new JsonException(PlanPointInputJsonConverter.FormsSentence);
        ResolvedPoint point = resolve(input.Reference ?? throw new JsonException(PlanPointInputJsonConverter.FormsSentence));
        total++;
        if (found.Count < ResolvedReference.MaxListed)
        {
            found.Add(new ResolvedReference(new ModelText(Render(point.Effective), false, DataClass.Technical), point.X, point.Y));
        }

        return new JsonArray(JsonValue.Create(point.X), JsonValue.Create(point.Y));
    }

    private static TypePlan GetOrBuildPlan(JsonTypeInfo typeInfo, HashSet<Type> visiting)
    {
        if (PlanCache.TryGetValue(typeInfo.Type, out TypePlan? cached))
        {
            return cached;
        }

        if (typeInfo.Kind != JsonTypeInfoKind.Object || !visiting.Add(typeInfo.Type))
        {
            return TypePlan.Empty;
        }

        try
        {
            var properties = new List<PropertyPlan>();
            foreach (JsonPropertyInfo prop in typeInfo.Properties)
            {
                Type type = Nullable.GetUnderlyingType(prop.PropertyType) ?? prop.PropertyType;
                if (type == typeof(string) || type.IsPrimitive || type.IsEnum || type == typeof(decimal))
                {
                    continue;
                }

                if (type == typeof(PlanPointInput))
                {
                    properties.Add(new PropertyPlan(prop.Name, PlanKind.Point, null));
                    continue;
                }

                if (ElementType(type) is { } element)
                {
                    if (element == typeof(PlanPointInput))
                    {
                        properties.Add(new PropertyPlan(prop.Name, PlanKind.PointList, null));
                    }
                    else if (element != typeof(string) && typeInfo.Options.TryGetTypeInfo(element, out JsonTypeInfo? elementInfo))
                    {
                        TypePlan child = GetOrBuildPlan(elementInfo, visiting);
                        if (child.HasPoints)
                        {
                            properties.Add(new PropertyPlan(prop.Name, PlanKind.ChildList, child));
                        }
                    }

                    continue;
                }

                if (typeInfo.Options.TryGetTypeInfo(type, out JsonTypeInfo? childInfo) && childInfo.Kind == JsonTypeInfoKind.Object)
                {
                    TypePlan child = GetOrBuildPlan(childInfo, visiting);
                    if (child.HasPoints)
                    {
                        properties.Add(new PropertyPlan(prop.Name, PlanKind.Child, child));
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

    private static Type? ElementType(Type type)
    {
        if (type.IsArray)
        {
            return type.GetElementType();
        }

        if (type == typeof(string) || !typeof(IEnumerable).IsAssignableFrom(type))
        {
            return null;
        }

        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IEnumerable<>))
        {
            return type.GetGenericArguments()[0];
        }

        foreach (Type candidate in type.GetInterfaces())
        {
            if (candidate.IsGenericType && candidate.GetGenericTypeDefinition() == typeof(IEnumerable<>))
            {
                return candidate.GetGenericArguments()[0];
            }
        }

        return null;
    }

    private enum PlanKind
    {
        Point,
        PointList,
        Child,
        ChildList,
    }

    private sealed record PropertyPlan(string JsonName, PlanKind Kind, TypePlan? Child);

    private sealed class TypePlan
    {
        public static readonly TypePlan Empty = new(Array.Empty<PropertyPlan>());

        public TypePlan(IReadOnlyList<PropertyPlan> properties) => Properties = properties;

        public IReadOnlyList<PropertyPlan> Properties { get; }

        public bool HasPoints => Properties.Count > 0;
    }
}
