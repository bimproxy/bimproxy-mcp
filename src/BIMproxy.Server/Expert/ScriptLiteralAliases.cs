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
/// Makes the aliases the AI wrote inside C# string literals (<c>PROJECT_1</c>, <c>PERSON_3</c>) come back to their real value WHEN THE SCRIPT RUNS, never
/// in the server (ADR 0016, ADR 0027 §2): each literal that contains an alias-shaped token is wrapped in <c>ScriptContext.Restore(...)</c>, which the add-in
/// fills with the alias table of the document. For an interpolated string only its text parts are wrapped. The syntax tree is walked: identifiers, comments
/// and every other part of the code are never touched. A literal in a constant position (const field, attribute argument, case label, default value) cannot
/// take a call and is left unchanged.
/// </summary>
internal static class ScriptLiteralAliases
{
    private const string Call = "ScriptContext.Restore(";

    /// <summary>Finds the alias-shaped tokens written inside the string literals of a script.</summary>
    /// <param name="code">The code of the AI.</param>
    /// <returns>The distinct tokens.</returns>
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

    /// <summary>Rewrites the string literals that contain alias-shaped tokens.</summary>
    /// <param name="code">The code of the AI.</param>
    /// <param name="constantsSkipped">True when a literal with an alias was left unchanged because it is in a constant position.</param>
    /// <returns>The code to compile.</returns>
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

    // The text part of an interpolated string as a string literal of its own, from its source text (escapes stay valid) with the doubled braces undone.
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
