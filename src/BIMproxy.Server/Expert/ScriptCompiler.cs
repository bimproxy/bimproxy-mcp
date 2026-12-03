// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using BIMproxy.Core.Expert;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace BIMproxy.Server.Expert;

/// <summary>One compile error, located in the code of the AI.</summary>
/// <param name="Line">Line, 1-based.</param>
/// <param name="Column">Column, 1-based.</param>
/// <param name="Id">Compiler error id, for example <c>CS1002</c>.</param>
/// <param name="Message">Compiler message (English, never contains model text).</param>
internal sealed record ScriptDiagnostic(int Line, int Column, string Id, string Message);

/// <summary>Outcome of compiling and checking a script.</summary>
/// <param name="Assembly">The assembly, or null when the script does not compile or is refused.</param>
/// <param name="Errors">Compile errors (empty when it compiled).</param>
/// <param name="Violations">What the static checks refuse (empty when the script may run).</param>
/// <param name="Notes">What the static checks allowed only because the user enabled a sub-option.</param>
/// <param name="Form">How the script was written.</param>
internal sealed record ScriptCompilation(
    byte[]? Assembly,
    IReadOnlyList<ScriptDiagnostic> Errors,
    IReadOnlyList<ScriptViolation> Violations,
    IReadOnlyList<string> Notes,
    ScriptForm Form)
{
    /// <summary>Gets a value indicating whether the script compiled and passed the static checks.</summary>
    public bool Succeeded => Assembly is not null;
}

/// <summary>
/// Compiles the code of the AI with Roslyn against the Revit installation of the target year, then runs the static checks, all in the server
/// process (Roslyn is never loaded in Revit). Compile errors and refusals come back to the AI with line and column; nothing reaches Revit.
/// </summary>
internal sealed class ScriptCompiler
{
    private const int MaxReportedErrors = 20;

    private readonly ScriptReferenceSet _references;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="references">The assemblies to compile against: the Revit API and the framework of the Revit year.</param>
    public ScriptCompiler(ScriptReferenceSet references)
    {
        _references = references ?? throw new ArgumentNullException(nameof(references));
    }

    /// <summary>Compiles a script and runs the static checks.</summary>
    /// <param name="code">The code of the AI.</param>
    /// <param name="policy">What the user allowed.</param>
    /// <returns>The outcome.</returns>
    public ScriptCompilation Compile(string code, ScriptPolicy policy)
    {
        if (code is null)
        {
            throw new ArgumentNullException(nameof(code));
        }

        if (policy is null)
        {
            throw new ArgumentNullException(nameof(policy));
        }

        // Aliases in string literals are restored when the script runs (ScriptContext.Restore): the server never sees a real value.
        string rewritten = ScriptLiteralAliases.Rewrite(code, out bool constantsSkipped);
        ScriptSource source = ScriptSourceBuilder.Build(rewritten);
        var errors = new List<ScriptDiagnostic>();
        if (source.Form == ScriptForm.Class && !ScriptSourceBuilder.HasEntryMethod(source.User))
        {
            errors.Add(new ScriptDiagnostic(
                1,
                1,
                "BP0001",
                "A script written as a class needs a method 'public void Execute(ScriptContext ctx)'. Write statements instead, or add that method."));
            return new ScriptCompilation(null, errors, [], [], source.Form);
        }

        CSharpCompilation compilation = CSharpCompilation.Create(
            source.AssemblyName,
            [source.Prelude, source.User],
            _references.References,
            new CSharpCompilationOptions(
                OutputKind.DynamicallyLinkedLibrary,
                optimizationLevel: OptimizationLevel.Release,
                platform: Platform.AnyCpu,
                allowUnsafe: true,
                nullableContextOptions: NullableContextOptions.Disable,
                concurrentBuild: false,
                deterministic: false));

        foreach (Diagnostic diagnostic in compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error))
        {
            errors.Add(ToScriptDiagnostic(diagnostic, source));
        }

        if (errors.Count > 0)
        {
            return new ScriptCompilation(null, errors.Take(MaxReportedErrors).ToArray(), [], [], source.Form);
        }

        IReadOnlyList<ScriptViolation> refused = ScriptStaticChecker.Check(compilation, source, policy);
        if (refused.Count > 0)
        {
            return new ScriptCompilation(null, [], refused, [], source.Form);
        }

        // What the strict checks would have refused is what the user's sub-options allowed: the approval dialog says so.
        List<string> notes = policy == ScriptPolicy.Strict
            ? []
            : DescribeAllowed(ScriptStaticChecker.Check(compilation, source, ScriptPolicy.Strict));
        if (constantsSkipped)
        {
            notes.Add(ScriptNotes.AliasesInConstants);
        }

        if (policy.AllowPrograms)
        {
            // No check was made: the card and the result say it plainly.
            notes.Add(ScriptNotes.Programs);
        }

        using var stream = new MemoryStream();
        Microsoft.CodeAnalysis.Emit.EmitResult emitted = compilation.Emit(stream);
        if (!emitted.Success)
        {
            foreach (Diagnostic diagnostic in emitted.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error))
            {
                errors.Add(ToScriptDiagnostic(diagnostic, source));
            }

            return new ScriptCompilation(null, errors.Take(MaxReportedErrors).ToArray(), [], [], source.Form);
        }

        return new ScriptCompilation(stream.ToArray(), [], [], notes, source.Form);
    }

    private static List<string> DescribeAllowed(IReadOnlyList<ScriptViolation> strictViolations)
    {
        var notes = new List<string>();
        if (strictViolations.Any(v => v.Group == ScriptRuleGroup.FilesAndNetwork))
        {
            notes.Add(ScriptNotes.FilesAndNetwork);
        }

        return notes;
    }

    private static ScriptDiagnostic ToScriptDiagnostic(Diagnostic diagnostic, ScriptSource source)
    {
        FileLinePositionSpan span = diagnostic.Location.GetLineSpan();
        bool inUserCode = string.Equals(span.Path, ScriptSourceBuilder.UserPath, StringComparison.Ordinal);
        int line = inUserCode ? Math.Max(1, span.StartLinePosition.Line + 1 - source.LineOffset) : 1;
        int column = inUserCode ? span.StartLinePosition.Character + 1 : 1;
        string message = diagnostic.GetMessage(CultureInfo.InvariantCulture);
        return new ScriptDiagnostic(line, column, diagnostic.Id, message);
    }
}
