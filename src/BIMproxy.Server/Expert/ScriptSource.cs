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
/// <param name="Prelude">The generated tree: global usings and <c>ScriptContext</c></param>
/// <param name="User">The tree made of the code of the AI</param>
/// <param name="Form">The form of the script</param>
/// <param name="LineOffset">Lines the wrapper adds before the AI's first line (subtracted from reported line numbers)</param>
/// <param name="AssemblyName">Unique assembly name</param>
internal sealed record ScriptSource(SyntaxTree Prelude, SyntaxTree User, ScriptForm Form, int LineOffset, string AssemblyName);

/// <summary>
/// Builds the syntax trees of a script: the generated <c>ScriptContext</c> and the AI's code, wrapped when it
/// is made of statements.
/// </summary>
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

    // The compiled assembly never references BIMproxy: the add-in finds the type by name and fills it by reflection.
    private const string Prelude = """
        global using System;
        global using System.Collections.Generic;
        global using System.Linq;
        global using Autodesk.Revit.DB;
        global using Autodesk.Revit.UI;

        public sealed class ScriptContext
        {
            private const int MaxLogLines = 1000;
            private const double MetresPerFoot = 0.3048;
            private static Dictionary<string, string> _aliases;
            private readonly List<string> _logs = new List<string>();

            public ScriptContext(Document document, UIDocument uiDocument, System.Threading.CancellationToken cancellation)
            {
                Document = document;
                UIDocument = uiDocument;
                Cancellation = cancellation;
            }

            /// <summary>Gives back the real values of the aliases (PROJECT_1, PERSON_3) written in a text.</summary>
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

            /// <summary>Metres to the feet the Revit API works in.</summary>
            public double Metres(double metres) => metres / MetresPerFoot;

            /// <summary>Feet of the Revit API to metres.</summary>
            public double ToMetres(double feet) => feet * MetresPerFoot;

            /// <summary>Degrees to the radians the Revit API works in.</summary>
            public double Degrees(double degrees) => degrees * System.Math.PI / 180.0;

            /// <summary>Radians of the Revit API to degrees.</summary>
            public double ToDegrees(double radians) => radians * 180.0 / System.Math.PI;
        //INPUT
        }
        """;

    // Only when the references hold System.Text.Json: a Revit that does not give it to scripts still compiles every script.
    private const string InputMembers = """

            private string _inputJson;
            private bool _inputRead;
            private System.Text.Json.JsonElement _input;

            /// <summary>The JSON object given as input (JSON null when none). Aliases in its strings are already restored.</summary>
            public System.Text.Json.JsonElement Input
            {
                get
                {
                    if (!_inputRead)
                    {
                        _input = ReadInput(_inputJson);
                        _inputRead = true;
                    }

                    return _input;
                }
            }

            private static System.Text.Json.JsonElement ReadInput(string json)
            {
                using (System.Text.Json.JsonDocument source = System.Text.Json.JsonDocument.Parse(string.IsNullOrEmpty(json) ? "null" : json))
                using (var buffer = new System.IO.MemoryStream())
                {
                    using (var writer = new System.Text.Json.Utf8JsonWriter(buffer))
                    {
                        WriteRestored(source.RootElement, writer);
                    }

                    using (System.Text.Json.JsonDocument restored = System.Text.Json.JsonDocument.Parse(buffer.ToArray()))
                    {
                        return restored.RootElement.Clone();
                    }
                }
            }

            private static void WriteRestored(System.Text.Json.JsonElement element, System.Text.Json.Utf8JsonWriter writer)
            {
                switch (element.ValueKind)
                {
                    case System.Text.Json.JsonValueKind.String:
                        writer.WriteStringValue(Restore(element.GetString()));
                        break;
                    case System.Text.Json.JsonValueKind.Object:
                        writer.WriteStartObject();
                        foreach (System.Text.Json.JsonProperty property in element.EnumerateObject())
                        {
                            writer.WritePropertyName(property.Name);
                            WriteRestored(property.Value, writer);
                        }

                        writer.WriteEndObject();
                        break;
                    case System.Text.Json.JsonValueKind.Array:
                        writer.WriteStartArray();
                        foreach (System.Text.Json.JsonElement item in element.EnumerateArray())
                        {
                            WriteRestored(item, writer);
                        }

                        writer.WriteEndArray();
                        break;
                    default:
                        element.WriteTo(writer);
                        break;
                }
            }
        """;

    /// <summary>Name of the field the add-in fills with the JSON text of the input.</summary>
    public const string InputFieldName = "_inputJson";

    /// <summary>Builds the trees of a script.</summary>
    /// <param name="code">The code of the AI, after the rewriting of its literals</param>
    /// <param name="withInput">Whether the context gets <c>Input</c> (the references hold System.Text.Json)</param>
    public static ScriptSource Build(string code, bool withInput = true)
    {
        if (code is null)
        {
            throw new ArgumentNullException(nameof(code));
        }

        var options = new CSharpParseOptions(LanguageVersion.CSharp12, DocumentationMode.None, SourceCodeKind.Regular);
        SyntaxTree prelude = CSharpSyntaxTree.ParseText(Prelude.Replace("//INPUT", withInput ? InputMembers : string.Empty, StringComparison.Ordinal), options, PreludePath);
        string assemblyName = "Script_" + Guid.NewGuid().ToString("N");

        SyntaxTree probe = CSharpSyntaxTree.ParseText(code, options, UserPath);
        var root = (CompilationUnitSyntax)probe.GetRoot();
        bool hasStatements = root.Members.OfType<GlobalStatementSyntax>().Any();
        bool hasTypes = root.Members.Any(m => m is BaseTypeDeclarationSyntax or BaseNamespaceDeclarationSyntax or DelegateDeclarationSyntax);
        if (!hasStatements && hasTypes)
        {
            return new ScriptSource(prelude, probe, ScriptForm.Class, 0, assemblyName);
        }

        // The wrapper is one line above the code: line numbers of diagnostics are shifted back by LineOffset.
        string wrapped =
            "namespace " + WrapperNamespace + " { public static class " + WrapperTypeName + " { public static void " + EntryMethodName + "(" + ContextTypeName + " ctx) {\n"
            + code
            + "\n} } }\n";
        SyntaxTree user = CSharpSyntaxTree.ParseText(wrapped, options, UserPath);
        return new ScriptSource(prelude, user, ScriptForm.Statements, 1, assemblyName);
    }

    /// <summary>Finds the method the add-in runs, in the compilation of the class form.</summary>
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
