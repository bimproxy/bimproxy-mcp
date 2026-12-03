// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace BIMproxy.Server.Expert;

/// <summary>How the AI wrote its script.</summary>
internal enum ScriptForm
{
    /// <summary>Statements: the body of <c>Execute(ScriptContext ctx)</c>, generated around them.</summary>
    Statements,

    /// <summary>One or more types, one of them with a method <c>Execute(ScriptContext ctx)</c>.</summary>
    Class,
}

/// <summary>The syntax trees of one script and what is needed to report its diagnostics against the AI's own text.</summary>
/// <param name="Prelude">The generated tree: global usings and <c>ScriptContext</c> (not checked, not reported).</param>
/// <param name="User">The tree made of the code of the AI.</param>
/// <param name="Form">The form of the script.</param>
/// <param name="LineOffset">Lines the wrapper adds before the AI's first line (subtracted from reported line numbers).</param>
/// <param name="AssemblyName">Unique assembly name.</param>
internal sealed record ScriptSource(SyntaxTree Prelude, SyntaxTree User, ScriptForm Form, int LineOffset, string AssemblyName);

/// <summary>Builds the syntax trees of a script: the generated <c>ScriptContext</c> and the AI's code, wrapped when it is made of statements.</summary>
internal static class ScriptSourceBuilder
{
    /// <summary>Name of the type that holds the script context in the compiled assembly (global namespace).</summary>
    public const string ContextTypeName = "ScriptContext";

    /// <summary>Namespace of the generated wrapper of a script made of statements.</summary>
    public const string WrapperNamespace = "ExpertScript";

    /// <summary>Name of the generated wrapper type.</summary>
    public const string WrapperTypeName = "ScriptMain";

    /// <summary>Name of the method that runs a script.</summary>
    public const string EntryMethodName = "Execute";

    /// <summary>Name of the generated file that holds the context type.</summary>
    public const string PreludePath = "bimproxy-prelude.cs";

    /// <summary>Name of the file that holds the code of the AI.</summary>
    public const string UserPath = "script.cs";

    // The generated context. The compiled assembly never references BIMproxy: the add-in finds the type by name and fills it by reflection.
    private const string Prelude = """
        global using System;
        global using System.Collections.Generic;
        global using System.Linq;
        global using Autodesk.Revit.DB;
        global using Autodesk.Revit.UI;

        public sealed class ScriptContext
        {
            private const int MaxLogLines = 1000;
            // Set by the host before the script runs: ONLY the aliases found in the string literals of this code, as a plain dictionary.
            private static Dictionary<string, string> _aliases;
            private readonly List<string> _logs = new List<string>();

            public ScriptContext(Document document, UIDocument uiDocument, System.Threading.CancellationToken cancellation)
            {
                Document = document;
                UIDocument = uiDocument;
                Cancellation = cancellation;
            }

            /// <summary>Gives back the real values of the aliases (PROJECT_1, PERSON_3) written in a text. BIMproxy puts it around the string literals that contain aliases.</summary>
            public static string Restore(string text)
            {
                Dictionary<string, string> map = _aliases;
                if (map == null || map.Count == 0 || string.IsNullOrEmpty(text))
                {
                    return text;
                }

                return System.Text.RegularExpressions.Regex.Replace(
                    text,
                    @"\b(?:CLIENT|PROJECT|PERSON|COMPANY|ADDRESS|LOCATION|PATH|FILE|EMAIL|PHONE|TEXT)_[1-9][0-9]{0,5}\b",
                    m =>
                    {
                        string value;
                        return map.TryGetValue(m.Value, out value) ? value : m.Value;
                    });
            }

            /// <summary>The Revit document the script works on.</summary>
            public Document Document { get; }

            /// <summary>The UI document, or null when the script does not work on the active document.</summary>
            public UIDocument UIDocument { get; }

            /// <summary>Cancelled when the time limit is reached or the call is cancelled: check it in long loops.</summary>
            public System.Threading.CancellationToken Cancellation { get; }

            /// <summary>The lines written with Log.</summary>
            public IReadOnlyList<string> Logs => _logs;

            /// <summary>What the script returned with Return, or null.</summary>
            public object ReturnedValue { get; private set; }

            /// <summary>True when Return was called.</summary>
            public bool HasReturned { get; private set; }

            /// <summary>Writes a line for the user and the AI.</summary>
            public void Log(string message)
            {
                if (_logs.Count < MaxLogLines)
                {
                    _logs.Add(message ?? string.Empty);
                }
            }

            /// <summary>Gives a value back to the AI (serialized to JSON, at most 1 MB).</summary>
            public void Return(object value)
            {
                ReturnedValue = value;
                HasReturned = true;
            }

            /// <summary>Throws when the time limit is reached or the call was cancelled.</summary>
            public void ThrowIfCancelled() => Cancellation.ThrowIfCancellationRequested();
        }
        """;

    /// <summary>Builds the trees of a script.</summary>
    /// <param name="code">The code of the AI.</param>
    /// <returns>The source.</returns>
    public static ScriptSource Build(string code)
    {
        if (code is null)
        {
            throw new ArgumentNullException(nameof(code));
        }

        var options = new CSharpParseOptions(LanguageVersion.CSharp12, DocumentationMode.None, SourceCodeKind.Regular);
        SyntaxTree prelude = CSharpSyntaxTree.ParseText(Prelude, options, PreludePath);
        string assemblyName = "Script_" + Guid.NewGuid().ToString("N");

        SyntaxTree probe = CSharpSyntaxTree.ParseText(code, options, UserPath);
        var root = (CompilationUnitSyntax)probe.GetRoot();
        bool hasStatements = root.Members.OfType<GlobalStatementSyntax>().Any();
        bool hasTypes = root.Members.Any(m => m is BaseTypeDeclarationSyntax or BaseNamespaceDeclarationSyntax or DelegateDeclarationSyntax);
        if (!hasStatements && hasTypes)
        {
            return new ScriptSource(prelude, probe, ScriptForm.Class, 0, assemblyName);
        }

        // The wrapper is one line above the code: line numbers of diagnostics are shifted back by LineOffset, columns are exact.
        string wrapped =
            "namespace " + WrapperNamespace + " { public static class " + WrapperTypeName + " { public static void " + EntryMethodName + "(" + ContextTypeName + " ctx) {\n"
            + code
            + "\n} } }\n";
        SyntaxTree user = CSharpSyntaxTree.ParseText(wrapped, options, UserPath);
        return new ScriptSource(prelude, user, ScriptForm.Statements, 1, assemblyName);
    }

    /// <summary>Finds the method the add-in runs, in the compilation of the class form.</summary>
    /// <param name="user">The user tree.</param>
    /// <returns>True when a method <c>Execute</c> with one parameter exists.</returns>
    public static bool HasEntryMethod(SyntaxTree user)
    {
        if (user is null)
        {
            throw new ArgumentNullException(nameof(user));
        }

        return user.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>()
            .Any(m => string.Equals(m.Identifier.ValueText, EntryMethodName, StringComparison.Ordinal)
                && m.ParameterList.Parameters.Count == 1
                && !m.Modifiers.Any(SyntaxKind.AbstractKeyword));
    }
}
