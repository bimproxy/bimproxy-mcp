// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using BIMproxy.Contracts.Privacy;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace BIMproxy.Server.Expert;

/// <summary>
/// Makes the aliases the AI wrote inside C# string literals (<c>PROJECT_1</c>, <c>PERSON_3</c>) come back to
/// their real value WHEN THE SCRIPT RUNS, never in the server (ADR 0016, ADR 0027 §2): each literal that
/// contains an alias-shaped token is wrapped in <c>ScriptContext.Restore(...)</c>, which the add-in fills with
/// the alias table of the document
/// </summary>
internal static class ScriptLiteralAliases
{
    private const string Call = "ScriptContext.Restore(";

    /// <summary>Finds the alias-shaped tokens written inside the string literals of a script.</summary>
    public static IReadOnlyList<string> FindTokens(string code)
    {
        SyntaxTree tree = CSharpSyntaxTree.ParseText(code, new CSharpParseOptions(LanguageVersion.CSharp12));
        return tree.GetRoot().DescendantTokens()
            .Where(t => t.IsKind(SyntaxKind.StringLiteralToken) || t.IsKind(SyntaxKind.SingleLineRawStringLiteralToken) || t.IsKind(SyntaxKind.MultiLineRawStringLiteralToken)
                || (t.IsKind(SyntaxKind.InterpolatedStringTextToken) && t.Parent?.Parent is InterpolatedStringExpressionSyntax))
            .SelectMany(t => Aliases.AliasPattern.Matches(t.ValueText).Cast<System.Text.RegularExpressions.Match>().Select(m => m.Value))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
    }

    /// <summary>Finds the alias-shaped tokens written inside the string values of a JSON text (the input of a script).</summary>
    public static IReadOnlyList<string> FindTokensInJson(string json)
    {
        var tokens = new HashSet<string>(StringComparer.Ordinal);
        using System.Text.Json.JsonDocument document = System.Text.Json.JsonDocument.Parse(json);
        Collect(document.RootElement, tokens);
        return [.. tokens];
    }

    private static void Collect(System.Text.Json.JsonElement element, HashSet<string> tokens)
    {
        switch (element.ValueKind)
        {
            case System.Text.Json.JsonValueKind.String:
                foreach (System.Text.RegularExpressions.Match match in Aliases.AliasPattern.Matches(element.GetString()!))
                {
                    _ = tokens.Add(match.Value);
                }

                break;
            case System.Text.Json.JsonValueKind.Object:
                foreach (System.Text.Json.JsonProperty property in element.EnumerateObject())
                {
                    Collect(property.Value, tokens);
                }

                break;
            case System.Text.Json.JsonValueKind.Array:
                foreach (System.Text.Json.JsonElement item in element.EnumerateArray())
                {
                    Collect(item, tokens);
                }

                break;
        }
    }

    /// <summary>Rewrites the string literals that contain alias-shaped tokens.</summary>
    public static string Rewrite(string code, out bool constantsSkipped)
    {
        constantsSkipped = false;
        SyntaxTree tree = CSharpSyntaxTree.ParseText(code, new CSharpParseOptions(LanguageVersion.CSharp12));
        var edits = new List<(int Start, int Length, string Text)>();
        foreach (SyntaxToken token in tree.GetRoot().DescendantTokens())
        {
            bool whole = token.IsKind(SyntaxKind.StringLiteralToken)
                || token.IsKind(SyntaxKind.SingleLineRawStringLiteralToken)
                || token.IsKind(SyntaxKind.MultiLineRawStringLiteralToken);
            bool part = token.IsKind(SyntaxKind.InterpolatedStringTextToken) && token.Parent?.Parent is InterpolatedStringExpressionSyntax;
            if (!whole && !part)
            {
                continue;
            }

            if (!Aliases.AliasPattern.IsMatch(token.ValueText))
            {
                continue;
            }

            if (IsConstantPosition(token.Parent!))
            {
                constantsSkipped = true;
                continue;
            }

            edits.Add(whole
                ? (token.SpanStart, token.Span.Length, Call + token.Text + ")")
                : (token.SpanStart, token.Span.Length, "{" + Call + PartLiteral(token, (InterpolatedStringExpressionSyntax)token.Parent!.Parent!) + ")}"));
        }

        if (edits.Count == 0)
        {
            return code;
        }

        var builder = new StringBuilder(code);
        foreach ((int start, int length, string text) in edits.OrderByDescending(e => e.Start))
        {
            _ = builder.Remove(start, length).Insert(start, text);
        }

        return builder.ToString();
    }

    private static bool IsConstantPosition(SyntaxNode node)
    {
        foreach (SyntaxNode ancestor in node.AncestorsAndSelf())
        {
            switch (ancestor)
            {
                case FieldDeclarationSyntax field when field.Modifiers.Any(SyntaxKind.ConstKeyword):
                case LocalDeclarationStatementSyntax local when local.IsConst:
                case AttributeArgumentSyntax:
                case CaseSwitchLabelSyntax:
                case ConstantPatternSyntax:
                case EnumMemberDeclarationSyntax:
                    return true;
                case ParameterSyntax parameter when parameter.Default is not null && parameter.Default.Span.Contains(node.Span):
                    return true;
            }
        }

        return false;
    }

    private static string PartLiteral(SyntaxToken token, InterpolatedStringExpressionSyntax interpolated)
    {
        string text = token.Text.Replace("{{", "{", StringComparison.Ordinal).Replace("}}", "}", StringComparison.Ordinal);
        return interpolated.StringStartToken.Kind() switch
        {
            SyntaxKind.InterpolatedStringStartToken => "\"" + text + "\"",
            SyntaxKind.InterpolatedVerbatimStringStartToken => "@\"" + text + "\"",
            _ => "@\"" + text.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"",
        };
    }
}
