// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using System.ComponentModel;

namespace BIMproxy.Contracts.Tools.Expert;

/// <summary>Arguments of <c>describe_revit_api</c> (ADR 0027). No argument designates a document.</summary>
public sealed record DescribeRevitApiRequest
{
    /// <summary>Gets the kind of answer.</summary>
    [Description("'type': one type (kind, base types, summary, first Revit year, member counts). 'members': its public members as C# signatures, overloads grouped. 'search': types and members whose name contains every word of query.")]
    [AllowedStringValues("type", "members", "search")]
    public required string Kind { get; init; }

    /// <summary>Gets the type name or the words.</summary>
    [Description("type, members: a type by name or full name, for example 'Wall' or 'Autodesk.Revit.DB.Wall'. search: one or more words, for example 'wall attach'.")]
    public required string Query { get; init; }

    /// <summary>Gets the member name filter.</summary>
    [Description("members: keep the members whose name contains this text (case-insensitive).")]
    public string? NameContains { get; init; }

    /// <summary>Gets the cursor of the page to return.</summary>
    [Description("members, search: 'nextCursor' of the previous page.")]
    public string? Cursor { get; init; }
}

/// <summary>The members of a type, by kind.</summary>
/// <param name="Constructors">Public constructors</param>
/// <param name="Methods">Public methods, operators included</param>
/// <param name="Properties">Public properties and indexers</param>
/// <param name="Fields">Public fields and enum values</param>
/// <param name="Events">Public events</param>
/// <param name="NestedTypes">Public nested types</param>
/// <param name="Obsolete">Members marked obsolete, counted again in their kind</param>
[Description("Number of public members declared by a type.")]
public sealed record ApiMemberCounts(int Constructors, int Methods, int Properties, int Fields, int Events, int NestedTypes, int Obsolete);

/// <summary>One type of the Revit API.</summary>
/// <param name="Name">Simple name</param>
/// <param name="FullName">Name with its namespace</param>
/// <param name="Kind">class, struct, interface, enum or delegate</param>
/// <param name="BaseTypes">Base classes from the nearest, then the interfaces it declares</param>
/// <param name="Summary">First sentences of the documentation, 200 characters at most; null without the documentation file</param>
/// <param name="Since">First Revit year that has the type; null without the documentation file</param>
/// <param name="IsObsolete">True when the type is marked obsolete</param>
/// <param name="Members">Public members it declares (inherited ones: ask for its base types)</param>
/// <param name="Other">Other types with the same simple name</param>
[Description("A type of the Revit API.")]
public sealed record ApiTypeInfo(
    string Name,
    string FullName,
    string Kind,
    IReadOnlyList<string> BaseTypes,
    string? Summary,
    int? Since,
    bool IsObsolete,
    ApiMemberCounts Members,
    IReadOnlyList<string>? Other);

/// <summary>One member name of a type, with its overloads.</summary>
/// <param name="Name">Member name</param>
/// <param name="Signatures">One C# signature per overload</param>
/// <param name="Summary">Documentation of the first overload, 200 characters at most</param>
/// <param name="Since">First Revit year that has it</param>
/// <param name="IsObsolete">True when every overload is obsolete</param>
[Description("A member of a type, overloads grouped.")]
public sealed record ApiMemberGroup(string Name, IReadOnlyList<string> Signatures, string? Summary, int? Since, bool IsObsolete);

/// <summary>One answer of a search.</summary>
/// <param name="Kind">type, method, property, field, event, constructor</param>
/// <param name="Name">Full name of a type, or Type.Member</param>
/// <param name="Summary">Documentation, 200 characters at most</param>
/// <param name="IsObsolete">True when marked obsolete</param>
[Description("A type or member found by a search.")]
public sealed record ApiMatch(string Kind, string Name, string? Summary, bool IsObsolete);

/// <summary>Tool-specific payload of <c>describe_revit_api</c>.</summary>
/// <param name="Kind">The kind asked for</param>
/// <param name="RevitYear">Revit year the answer comes from</param>
/// <param name="Type">The type (type and members)</param>
/// <param name="Owner">Full name of the type whose members are listed (members)</param>
/// <param name="Members">One page of members (members)</param>
/// <param name="Matches">One page of matches (search)</param>
/// <param name="TotalCount">Members or matches over every page</param>
/// <param name="NextCursor">Cursor of the next page; null on the last</param>
[Description("Result of describe_revit_api.")]
public sealed record DescribeRevitApiResult(
    string Kind,
    int RevitYear,
    ApiTypeInfo? Type,
    string? Owner,
    IReadOnlyList<ApiMemberGroup>? Members,
    IReadOnlyList<ApiMatch>? Matches,
    int TotalCount,
    string? NextCursor);

/// <summary>Descriptor of <c>describe_revit_api</c> (toolset <c>expert</c>, ADR 0027).</summary>
public static class DescribeRevitApiTool
{
    /// <summary>MCP name of <c>describe_revit_api</c>.</summary>
    public const string Name = "describe_revit_api";

    /// <summary>Gets the descriptor of <c>describe_revit_api</c>.</summary>
    public static ToolDescriptor Descriptor { get; } = new(
        name: Name,
        version: 1,
        toolset: Toolsets.Expert,
        risk: RiskLevel.Read,
        title: "Look up the Revit API",
        description:
            "Looks up the Revit API of the user's Revit (its RevitAPI and RevitAPIUI assemblies) before you write a script, so you do not guess a name: " +
            "'type' for one type, 'members' for the public members it declares as C# signatures (overloads grouped, parameter names included; inherited members: look up the base types), " +
            "'search' for the types and members whose name has every word. An unknown type answers with the five closest names. Pages hold at most 4 KB; follow nextCursor. " +
            "Summaries and first Revit year come from the documentation file of the installation and are absent without it. Works whether scripts are allowed or not; reads no model.",
        requestType: typeof(DescribeRevitApiRequest),
        resultType: typeof(DescribeRevitApiResult),
        modelFields: [],
        typicalResponseSize: "1 to 4 KB",
        executesInServer: true);
}
