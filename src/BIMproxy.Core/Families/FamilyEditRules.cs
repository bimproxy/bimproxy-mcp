// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using BIMproxy.Contracts.Responses;
using BIMproxy.Core.Errors;

namespace BIMproxy.Core.Families;

/// <summary>A point or a direction in family coordinates (metres for a point).</summary>
public readonly record struct FamilyVector(double X, double Y, double Z);

/// <summary>
/// The three work planes of the family editor tool: profiles and lines are given as <c>[u, v]</c> in one of them, at an
/// offset along the third axis.
/// </summary>
public static class FamilyPlanes
{
    /// <summary>Horizontal plane: u along X, v along Y, offset is Z; normal +Z.</summary>
    public const string Xy = "xy";

    /// <summary>Vertical plane: u along X, v along Z, offset is Y; normal -Y (u cross v).</summary>
    public const string Xz = "xz";

    /// <summary>Vertical plane: u along Y, v along Z, offset is X; normal +X (u cross v).</summary>
    public const string Yz = "yz";

    /// <summary>Gets the plane name, <see cref="Xy"/> when omitted, or throws for an unknown one.</summary>
    public static string Normalize(string? plane) => plane switch
    {
        null or "" or Xy => Xy,
        Xz => Xz,
        Yz => Yz,
        _ => throw new BimproxyException(ErrorCodes.InvalidArguments, "Unknown 'plane'.", "Use 'xy' (horizontal), 'xz' or 'yz' (vertical)."),
    };

    /// <summary>Gets the model point of <c>[u, v]</c> on a plane at an offset.</summary>
    public static FamilyVector ToModel(string plane, double offset, double u, double v) => Normalize(plane) switch
    {
        Xz => new FamilyVector(u, offset, v),
        Yz => new FamilyVector(offset, u, v),
        _ => new FamilyVector(u, v, offset),
    };

    /// <summary>Gets the u axis of a plane.</summary>
    public static FamilyVector UAxis(string plane) => Normalize(plane) == Yz ? new FamilyVector(0, 1, 0) : new FamilyVector(1, 0, 0);

    /// <summary>Gets the v axis of a plane.</summary>
    public static FamilyVector VAxis(string plane) => Normalize(plane) == Xy ? new FamilyVector(0, 1, 0) : new FamilyVector(0, 0, 1);

    /// <summary>Gets the normal of a plane: u cross v, the direction of an extrusion.</summary>
    public static FamilyVector Normal(string plane) => Normalize(plane) switch
    {
        Xz => new FamilyVector(0, -1, 0),
        Yz => new FamilyVector(1, 0, 0),
        _ => new FamilyVector(0, 0, 1),
    };
}

/// <summary>Actions of an undo step of the family editor tool.</summary>
public static class FamilyUndoActions
{
    /// <summary>Remove a parameter the call added.</summary>
    public const string RemoveParameter = "remove_parameter";

    /// <summary>Give a renamed parameter its old name.</summary>
    public const string RenameParameter = "rename_parameter";

    /// <summary>Put back the formula of a parameter (empty for none).</summary>
    public const string Formula = "formula";

    /// <summary>Put back the value of a parameter in one type.</summary>
    public const string Value = "value";

    /// <summary>Put back the instance or type scope of a parameter.</summary>
    public const string Scope = "scope";

    /// <summary>Delete a type the call added.</summary>
    public const string DeleteType = "delete_type";

    /// <summary>Give a renamed type its old name.</summary>
    public const string RenameType = "rename_type";

    /// <summary>Put back the family parameter an element parameter was associated with (none when empty).</summary>
    public const string Associate = "associate";

    /// <summary>Make a deleted type again with its values.</summary>
    public const string RestoreType = "restore_type";

    /// <summary>Make a removed parameter again: definition, formula, values per type, associations and labels.</summary>
    public const string RestoreParameter = "restore_parameter";
}

/// <summary>A stored value: of a parameter in a type (restore_type) or in a named type (restore_parameter).</summary>
/// <param name="Key">Parameter name (restore_type) or type name (restore_parameter)</param>
/// <param name="Kind">One of <see cref="FamilyValueKinds"/></param>
/// <param name="Value">Value, invariant culture</param>
public sealed record FamilyStoredValue(string Key, string Kind, string? Value);

/// <summary>An element parameter associated with a removed family parameter, or a dimension it labelled.</summary>
/// <param name="UniqueId">Unique id of the element</param>
/// <param name="Parameter">Canonical key of the element parameter, or null for a dimension label</param>
public sealed record FamilyStoredLink(string UniqueId, string? Parameter);

/// <summary>Kinds of a stored family parameter value.</summary>
public static class FamilyValueKinds
{
    /// <summary>No value in that type.</summary>
    public const string None = "none";

    /// <summary>A real number in internal units.</summary>
    public const string Real = "double";

    /// <summary>A whole number.</summary>
    public const string Whole = "integer";

    /// <summary>A text.</summary>
    public const string Text = "text";

    /// <summary>An element id.</summary>
    public const string ElementId = "id";
}

/// <summary>
/// One inverse step of the family editor tool, stored in an undo operation: what to put back, by names (family parameters
/// and types are not elements).
/// </summary>
/// <param name="Action">One of <see cref="FamilyUndoActions"/></param>
/// <param name="Parameter">Family parameter name as it is after the call</param>
/// <param name="Type">Family type name as it is after the call</param>
/// <param name="Name">Old name (renames), formula (formula) or family parameter name (associate)</param>
/// <param name="ValueKind">One of <see cref="FamilyValueKinds"/> (value)</param>
/// <param name="Value">Value before the call, invariant culture (value)</param>
/// <param name="Instance">Scope before the call (scope, restore_parameter)</param>
/// <param name="Formula">Formula of a removed parameter, null when none</param>
/// <param name="Spec">Spec type id of a removed parameter</param>
/// <param name="Group">Group type id of a removed parameter</param>
/// <param name="Values">Values to put back (restore_type, restore_parameter)</param>
/// <param name="Links">Associations and labels of a removed parameter</param>
public sealed record FamilyUndoStep(
    string Action,
    string? Parameter = null,
    string? Type = null,
    string? Name = null,
    string? ValueKind = null,
    string? Value = null,
    bool? Instance = null,
    string? Formula = null,
    string? Spec = null,
    string? Group = null,
    IReadOnlyList<FamilyStoredValue>? Values = null,
    IReadOnlyList<FamilyStoredLink>? Links = null)
{
    /// <summary>Writes the step as a small JSON object.</summary>
    public string Encode()
    {
        var node = new JsonObject { ["a"] = Action };
        Add(node, "p", Parameter);
        Add(node, "t", Type);
        Add(node, "n", Name);
        Add(node, "k", ValueKind);
        Add(node, "v", Value);
        if (Instance is { } instance)
        {
            node["i"] = instance;
        }

        Add(node, "f", Formula);
        Add(node, "s", Spec);
        Add(node, "g", Group);
        if (Values is not null)
        {
            var values = new JsonArray();
            foreach (FamilyStoredValue value in Values)
            {
                var item = new JsonObject { ["k"] = value.Key, ["t"] = value.Kind };
                Add(item, "v", value.Value);
                values.Add(item);
            }

            node["vs"] = values;
        }

        if (Links is not null)
        {
            var links = new JsonArray();
            foreach (FamilyStoredLink link in Links)
            {
                var item = new JsonObject { ["u"] = link.UniqueId };
                Add(item, "p", link.Parameter);
                links.Add(item);
            }

            node["ls"] = links;
        }

        return node.ToJsonString();
    }

    /// <summary>Reads a step written by <see cref="Encode"/>; null when the text is not one.</summary>
    public static FamilyUndoStep? Decode(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        try
        {
            if (JsonNode.Parse(text!) is not JsonObject node || Read(node, "a") is not { Length: > 0 } action)
            {
                return null;
            }

            bool? instance = node["i"] is JsonValue flag && flag.TryGetValue(out bool parsed) ? parsed : null;
            List<FamilyStoredValue>? values = node["vs"] is JsonArray storedValues
                ? storedValues.OfType<JsonObject>().Select(v => new FamilyStoredValue(Read(v, "k") ?? string.Empty, Read(v, "t") ?? FamilyValueKinds.None, Read(v, "v"))).ToList()
                : null;
            List<FamilyStoredLink>? links = node["ls"] is JsonArray storedLinks
                ? storedLinks.OfType<JsonObject>().Select(l => new FamilyStoredLink(Read(l, "u") ?? string.Empty, Read(l, "p"))).ToList()
                : null;
            return new FamilyUndoStep(action, Read(node, "p"), Read(node, "t"), Read(node, "n"), Read(node, "k"), Read(node, "v"), instance, Read(node, "f"), Read(node, "s"), Read(node, "g"), values, links);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Formats a real number for <see cref="Value"/>.</summary>
    public static string Format(double value) => value.ToString("R", CultureInfo.InvariantCulture);

    /// <summary>Formats a whole number for <see cref="Value"/>.</summary>
    public static string Format(long value) => value.ToString(CultureInfo.InvariantCulture);

    private static void Add(JsonObject node, string key, string? value)
    {
        if (value is not null)
        {
            node[key] = value;
        }
    }

    private static string? Read(JsonObject node, string key) =>
        node[key] is JsonValue value && value.TryGetValue(out string? text) ? text : null;
}
