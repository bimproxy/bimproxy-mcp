// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using BIMproxy.Contracts.Responses;
using BIMproxy.Contracts.Serialization;
using BIMproxy.Contracts.Tools.Expert;
using BIMproxy.Core.Errors;
using BIMproxy.Core.Privacy;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace BIMproxy.Server.Expert.Api;

/// <summary>An answer of <see cref="RevitApiIndex"/> and the warnings that go with it.</summary>
internal sealed record RevitApiAnswer(DescribeRevitApiResult Data, IReadOnlyList<ToolWarning> Warnings);

/// <summary>
/// The public API of <c>RevitAPI.dll</c> and <c>RevitAPIUI.dll</c> of one Revit year, read as Roslyn symbols from the
/// metadata of the installation (no assembly is loaded or run), with the summaries of its XML documentation when present.
/// </summary>
internal sealed class RevitApiIndex
{
    /// <summary>Largest page, in characters of JSON.</summary>
    public const int MaxPageCharacters = 4096;

    /// <summary>Members per page.</summary>
    public const int MembersPerPage = 50;

    /// <summary>Search results per page.</summary>
    public const int SearchPerPage = 30;

    private const int ClosestCount = 5;

    private static readonly string[] ApiAssemblies = ["RevitAPI", "RevitAPIUI"];

    private static readonly SymbolDisplayFormat TypeName = new(
        typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypes,
        genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters,
        miscellaneousOptions: SymbolDisplayMiscellaneousOptions.UseSpecialTypes);

    private static readonly SymbolDisplayFormat FullTypeName = new(typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces);

    private static readonly SymbolDisplayFormat Signature = new(
        typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypes,
        genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters | SymbolDisplayGenericsOptions.IncludeVariance,
        memberOptions: SymbolDisplayMemberOptions.IncludeType | SymbolDisplayMemberOptions.IncludeParameters | SymbolDisplayMemberOptions.IncludeModifiers | SymbolDisplayMemberOptions.IncludeConstantValue,
        parameterOptions: SymbolDisplayParameterOptions.IncludeParamsRefOut | SymbolDisplayParameterOptions.IncludeType | SymbolDisplayParameterOptions.IncludeName | SymbolDisplayParameterOptions.IncludeDefaultValue,
        propertyStyle: SymbolDisplayPropertyStyle.ShowReadWriteDescriptor,
        miscellaneousOptions: SymbolDisplayMiscellaneousOptions.UseSpecialTypes | SymbolDisplayMiscellaneousOptions.EscapeKeywordIdentifiers);

    private readonly List<INamedTypeSymbol> _types = [];
    private readonly Dictionary<string, List<INamedTypeSymbol>> _byFullName = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<INamedTypeSymbol>> _byName = new(StringComparer.OrdinalIgnoreCase);
    private readonly RevitApiDocumentation _docs = new();
    private readonly List<string> _undocumented = [];
    private readonly Lazy<IReadOnlyList<SearchEntry>> _search;

    private RevitApiIndex(int revitYear)
    {
        RevitYear = revitYear;
        _search = new Lazy<IReadOnlyList<SearchEntry>>(BuildSearchEntries);
    }

    /// <summary>Gets the Revit year.</summary>
    public int RevitYear { get; }

    /// <summary>Gets a value indicating whether the documentation file of every API assembly was read.</summary>
    public bool IsFullyDocumented => _undocumented.Count == 0;

    /// <summary>Gets the number of public types.</summary>
    public int TypeCount => _types.Count;

    /// <summary>Reads the API of a Revit installation.</summary>
    /// <returns>The index</returns>
    /// <param name="references">The assemblies of the Revit process: the API, the UI API and the framework</param>
    /// <param name="revitYear">Revit year</param>
    public static RevitApiIndex Create(ScriptReferenceSet references, int revitYear)
    {
        ArgumentNullException.ThrowIfNull(references);
        var index = new RevitApiIndex(revitYear);
        CSharpCompilation compilation = CSharpCompilation.Create("RevitApiLookup", references: references.References);
        bool found = false;
        for (int i = 0; i < references.References.Count; i++)
        {
            string file = references.Files[i];
            string name = Path.GetFileNameWithoutExtension(file);
            if (!ApiAssemblies.Contains(name, StringComparer.OrdinalIgnoreCase)
                || compilation.GetAssemblyOrModuleSymbol(references.References[i]) is not IAssemblySymbol assembly)
            {
                continue;
            }

            found = true;
            index.AddNamespace(assembly.GlobalNamespace);
            if (!index._docs.TryLoad(Path.ChangeExtension(file, ".xml")))
            {
                index._undocumented.Add(Path.GetFileName(Path.ChangeExtension(file, ".xml")));
            }
        }

        if (!found)
        {
            throw new BimproxyException(
                ErrorCodes.RevitUnavailable,
                "RevitAPI.dll was not found among the assemblies of the Revit process.",
                "Check that Revit is still running, then retry.");
        }

        return index;
    }

    /// <summary>Answers a request.</summary>
    /// <returns>The answer</returns>
    /// <param name="request">The request</param>
    public RevitApiAnswer Answer(DescribeRevitApiRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.Query))
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'query' is empty.", "Pass a type name (type, members) or words (search).");
        }

        int offset = ParseCursor(request.Cursor);
        DescribeRevitApiResult data = request.Kind switch
        {
            "type" => TypeAnswer(FindType(request.Query)),
            "members" => MembersAnswer(FindType(request.Query), request.NameContains, offset),
            "search" => SearchAnswer(request.Query, offset),
            _ => throw new BimproxyException(ErrorCodes.InvalidArguments, "Unknown 'kind'.", "Use 'type', 'members' or 'search'."),
        };

        var warnings = new List<ToolWarning>();
        if (!IsFullyDocumented)
        {
            warnings.Add(new ToolWarning(
                "api_documentation_missing",
                "No documentation file beside " + string.Join(", ", _undocumented) + " in the Revit installation: summaries and first Revit years are null."));
        }

        return new RevitApiAnswer(data, warnings);
    }

    private static int ParseCursor(string? cursor)
    {
        if (string.IsNullOrEmpty(cursor))
        {
            return 0;
        }

        if (!int.TryParse(cursor, NumberStyles.None, CultureInfo.InvariantCulture, out int offset))
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'cursor' is not one given by this tool.", "Pass the 'nextCursor' of the previous page, or omit it for the first page.");
        }

        return offset;
    }

    private static bool IsVisible(ISymbol symbol) => symbol.DeclaredAccessibility == Accessibility.Public && !symbol.IsImplicitlyDeclared;

    private static bool IsObsolete(ISymbol symbol) =>
        symbol.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == "System.ObsoleteAttribute");

    private static string KindOf(INamedTypeSymbol type) => type.TypeKind switch
    {
        TypeKind.Struct => "struct",
        TypeKind.Interface => "interface",
        TypeKind.Enum => "enum",
        TypeKind.Delegate => "delegate",
        _ => "class",
    };

    private static string KindOf(ISymbol member) => member switch
    {
        IMethodSymbol { MethodKind: MethodKind.Constructor } => "constructor",
        IMethodSymbol => "method",
        IPropertySymbol => "property",
        IFieldSymbol => "field",
        IEventSymbol => "event",
        _ => "member",
    };

    private static string MemberName(ISymbol member) =>
        member is IMethodSymbol { MethodKind: MethodKind.Constructor } ? member.ContainingType.Name : member.Name;

    // Methods that only exist as the accessors of a property or an event, and finalizers.
    private static bool IsListed(ISymbol member) => IsVisible(member) && member switch
    {
        IMethodSymbol method => method.MethodKind is MethodKind.Ordinary or MethodKind.Constructor or MethodKind.UserDefinedOperator or MethodKind.Conversion,
        IPropertySymbol or IFieldSymbol or IEventSymbol => true,
        _ => false,
    };

    private static int LevenshteinDistance(string a, string b)
    {
        int[] previous = new int[b.Length + 1];
        int[] current = new int[b.Length + 1];
        for (int j = 0; j <= b.Length; j++)
        {
            previous[j] = j;
        }

        for (int i = 1; i <= a.Length; i++)
        {
            current[0] = i;
            for (int j = 1; j <= b.Length; j++)
            {
                int cost = char.ToLowerInvariant(a[i - 1]) == char.ToLowerInvariant(b[j - 1]) ? 0 : 1;
                current[j] = Math.Min(Math.Min(current[j - 1] + 1, previous[j] + 1), previous[j - 1] + cost);
            }

            (previous, current) = (current, previous);
        }

        return previous[b.Length];
    }

    private static void Add(Dictionary<string, List<INamedTypeSymbol>> map, string key, INamedTypeSymbol type)
    {
        if (!map.TryGetValue(key, out List<INamedTypeSymbol>? list))
        {
            list = [];
            map[key] = list;
        }

        list.Add(type);
    }

    private void AddNamespace(INamespaceSymbol ns)
    {
        foreach (INamedTypeSymbol type in ns.GetTypeMembers())
        {
            AddType(type);
        }

        foreach (INamespaceSymbol child in ns.GetNamespaceMembers())
        {
            AddNamespace(child);
        }
    }

    private void AddType(INamedTypeSymbol type)
    {
        if (!IsVisible(type))
        {
            return;
        }

        _types.Add(type);
        Add(_byFullName, FullName(type), type);
        Add(_byName, type.Name, type);
        foreach (INamedTypeSymbol nested in type.GetTypeMembers())
        {
            AddType(nested);
        }
    }

    private static string FullName(INamedTypeSymbol type) =>
        type.ToDisplayString(FullTypeName);

    private INamedTypeSymbol FindType(string query)
    {
        string name = query.Trim();
        if (_byFullName.TryGetValue(name, out List<INamedTypeSymbol>? exact))
        {
            return exact[0];
        }

        if (_byName.TryGetValue(name, out List<INamedTypeSymbol>? named))
        {
            // 'Document' is the one of the model (DB), then the UI, then the shortest namespace; the others are listed in 'other'.
            return named.OrderBy(NamespaceRank).ThenBy(t => FullName(t).Count(c => c == '.')).ThenBy(t => FullName(t), StringComparer.Ordinal).First();
        }

        throw new BimproxyException(
            ErrorCodes.InvalidArguments,
            "No type of the Revit API of this Revit has this name.",
            "The five closest names: " + string.Join(", ", Closest(name)) + ". Use kind 'search' to find a type or a member by a word.",
            ErrorDetails.Technical(("type", name.Length > 80 ? name.Substring(0, 80) : name), ("closest", string.Join(", ", Closest(name)))));
    }

    private static int NamespaceRank(INamedTypeSymbol type)
    {
        string ns = type.ContainingNamespace.ToDisplayString();
        return ns == "Autodesk.Revit.DB" ? 0 : ns == "Autodesk.Revit.UI" ? 1 : 2;
    }

    private string[] Closest(string name)
    {
        string simple = name.Contains('.', StringComparison.Ordinal) ? name.Substring(name.LastIndexOf('.') + 1) : name;
        return _types
            .Select(t => (Type: t, Score: t.Name.Contains(simple, StringComparison.OrdinalIgnoreCase) ? t.Name.Length - simple.Length : 1000 + LevenshteinDistance(t.Name, simple)))
            .OrderBy(x => x.Score)
            .ThenBy(x => x.Type.Name.Length)
            .ThenBy(x => x.Type.Name, StringComparer.Ordinal)
            .Select(x => FullName(x.Type))
            .Take(ClosestCount)
            .ToArray();
    }

    private DescribeRevitApiResult TypeAnswer(INamedTypeSymbol type)
    {
        ApiDocEntry? doc = _docs.Find(type.GetDocumentationCommentId());
        var bases = new List<string>();
        for (INamedTypeSymbol? b = type.BaseType; b is not null && b.SpecialType is not (SpecialType.System_Object or SpecialType.System_ValueType or SpecialType.System_Enum); b = b.BaseType)
        {
            bases.Add(b.ToDisplayString(TypeName));
        }

        bases.AddRange(type.Interfaces.Where(IsVisible).Select(i => i.ToDisplayString(TypeName)));
        List<string>? others = _byName[type.Name].Where(t => !SymbolEqualityComparer.Default.Equals(t, type)).Select(FullName).ToList();
        ISymbol[] members = [.. type.GetMembers().Where(IsListed)];
        var counts = new ApiMemberCounts(
            members.Count(m => m is IMethodSymbol { MethodKind: MethodKind.Constructor }),
            members.Count(m => m is IMethodSymbol { MethodKind: not MethodKind.Constructor }),
            members.Count(m => m is IPropertySymbol),
            members.Count(m => m is IFieldSymbol),
            members.Count(m => m is IEventSymbol),
            type.GetTypeMembers().Count(IsVisible),
            members.Count(IsObsolete));
        var info = new ApiTypeInfo(
            type.Name,
            FullName(type),
            KindOf(type),
            bases,
            doc?.Summary,
            doc?.Since,
            IsObsolete(type),
            counts,
            others.Count == 0 ? null : others);
        return new DescribeRevitApiResult("type", RevitYear, info, null, null, null, 1, null);
    }

    private DescribeRevitApiResult MembersAnswer(INamedTypeSymbol type, string? nameContains, int offset)
    {
        var groups = new List<ApiMemberGroup>();
        foreach (IGrouping<string, ISymbol> group in type.GetMembers().Where(IsListed).GroupBy(MemberName, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            if (!string.IsNullOrEmpty(nameContains) && !group.Key.Contains(nameContains, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            ISymbol[] overloads = [.. group.OrderBy(OverloadOrder).ThenBy(s => s.ToDisplayString(Signature), StringComparer.Ordinal)];
            ApiDocEntry? first = _docs.Find(overloads[0].GetDocumentationCommentId());
            int? since = overloads.Select(o => _docs.Find(o.GetDocumentationCommentId())?.Since).Where(y => y is not null).Min();
            groups.Add(new ApiMemberGroup(
                group.Key,
                [.. overloads.Select(o => o.ToDisplayString(Signature))],
                first?.Summary,
                since,
                overloads.All(IsObsolete)));
        }

        if (offset > groups.Count)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'cursor' is past the last member.", "Omit 'cursor' to start again.");
        }

        List<ApiMemberGroup> page = Fit(
            groups.Skip(offset).Take(MembersPerPage).ToList(),
            (items, next) => new DescribeRevitApiResult("members", RevitYear, null, FullName(type), items, null, groups.Count, next),
            offset,
            groups.Count,
            out string? nextCursor);
        return new DescribeRevitApiResult("members", RevitYear, null, FullName(type), page, null, groups.Count, nextCursor);
    }

    private static int OverloadOrder(ISymbol symbol) => symbol is IMethodSymbol method ? method.Parameters.Length : 0;

    private DescribeRevitApiResult SearchAnswer(string query, int offset)
    {
        string[] words = query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        List<SearchEntry> found = [.. _search.Value.Where(e => words.All(w => e.Key.Contains(w, StringComparison.OrdinalIgnoreCase)) && words.Any(w => e.Own.Contains(w, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(e => e.IsType ? 0 : 1).ThenBy(e => e.Key.Length).ThenBy(e => e.Key, StringComparer.Ordinal)];
        if (offset > found.Count)
        {
            throw new BimproxyException(ErrorCodes.InvalidArguments, "'cursor' is past the last result.", "Omit 'cursor' to start again.");
        }

        List<ApiMatch> page = Fit(
            [.. found.Skip(offset).Take(SearchPerPage).Select(ToMatch)],
            (items, next) => new DescribeRevitApiResult("search", RevitYear, null, null, null, items, found.Count, next),
            offset,
            found.Count,
            out string? nextCursor);
        return new DescribeRevitApiResult("search", RevitYear, null, null, null, page, found.Count, nextCursor);
    }

    private ApiMatch ToMatch(SearchEntry entry)
    {
        ApiDocEntry? doc = _docs.Find(entry.Symbol.GetDocumentationCommentId());
        return new ApiMatch(entry.Kind, entry.Name, doc?.Summary, IsObsolete(entry.Symbol));
    }

    // Drops items from the end until the serialized page fits.
    private static List<T> Fit<T>(List<T> items, Func<IReadOnlyList<T>, string?, DescribeRevitApiResult> build, int offset, int total, out string? nextCursor)
    {
        int count = items.Count;
        while (true)
        {
            nextCursor = offset + count < total ? (offset + count).ToString(CultureInfo.InvariantCulture) : null;
            if (count <= 1 || JsonSerializer.Serialize(build(items.GetRange(0, count), nextCursor), ContractsJsonContext.Default.DescribeRevitApiResult).Length <= MaxPageCharacters)
            {
                return items.GetRange(0, count);
            }

            count--;
        }
    }

    private List<SearchEntry> BuildSearchEntries()
    {
        var entries = new List<SearchEntry>(_types.Count * 20);
        foreach (INamedTypeSymbol type in _types)
        {
            string full = FullName(type);
            entries.Add(new SearchEntry(true, "type", full, type.Name, type.Name, type));
            foreach (IGrouping<string, ISymbol> group in type.GetMembers().Where(IsListed).GroupBy(MemberName, StringComparer.Ordinal))
            {
                ISymbol first = group.First();
                entries.Add(new SearchEntry(false, KindOf(first), type.Name + "." + group.Key, type.Name + "." + group.Key, group.Key, first));
            }
        }

        return entries;
    }

    // Key is what the words must all be in; one of them must also be in Own, so the members of a type only match by their own name.
    private sealed record SearchEntry(bool IsType, string Kind, string Name, string Key, string Own, ISymbol Symbol);
}
