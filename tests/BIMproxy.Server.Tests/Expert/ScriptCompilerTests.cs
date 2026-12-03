// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using BIMproxy.Server.Expert;

namespace BIMproxy.Server.Tests.Expert;

/// <summary>Compiling the code of the AI: the two forms, the errors with line and column, and what the compiled assembly refers to.</summary>
public sealed class ScriptCompilerTests
{
    private static ScriptCompilation Compile(string code, ScriptPolicy? policy = null) =>
        new ScriptCompiler(ScriptTestReferences.Get()).Compile(code, policy ?? ScriptPolicy.Strict);

    [Fact]
    public void Statements_compile_against_the_revit_api_with_the_usual_imports()
    {
        ScriptCompilation result = Compile("""
            var walls = new FilteredElementCollector(ctx.Document).OfClass(typeof(Wall)).ToElements().Where(w => w.Id != ElementId.InvalidElementId).ToList();
            ctx.Log("walls: " + walls.Count);
            ctx.Return(new Dictionary<string, object> { ["count"] = walls.Count });
            """);

        result.Succeeded.Should().BeTrue(string.Join("; ", result.Errors.Select(e => e.Message)));
        result.Form.Should().Be(ScriptForm.Statements);
        TypeNames(result.Assembly!).Should().Contain(["ExpertScript.ScriptMain", "ScriptContext"]);
    }

    [Fact]
    public void A_class_with_execute_compiles()
    {
        ScriptCompilation result = Compile("""
            using Autodesk.Revit.DB;

            namespace Mine
            {
                public class Counter
                {
                    public void Execute(ScriptContext ctx)
                    {
                        ctx.Return(new FilteredElementCollector(ctx.Document).OfClass(typeof(Level)).GetElementCount());
                    }
                }
            }
            """);

        result.Succeeded.Should().BeTrue(string.Join("; ", result.Errors.Select(e => e.Message)));
        result.Form.Should().Be(ScriptForm.Class);
        TypeNames(result.Assembly!).Should().Contain("Mine.Counter");
    }

    [Fact]
    public void A_class_without_execute_is_an_error_that_says_what_to_write()
    {
        ScriptCompilation result = Compile("public class Nothing { public void Run() { } }");

        result.Succeeded.Should().BeFalse();
        result.Errors.Should().ContainSingle().Which.Message.Should().Contain("Execute(ScriptContext ctx)");
    }

    [Fact]
    public void Compile_errors_are_located_in_the_code_of_the_ai()
    {
        ScriptCompilation result = Compile("var a = 1;\nint b = \"text\";\nvar c = missing;");

        result.Succeeded.Should().BeFalse();
        result.Errors.Should().Contain(e => e.Id == "CS0029" && e.Line == 2 && e.Column == 9);
        result.Errors.Should().Contain(e => e.Id == "CS0103" && e.Line == 3 && e.Column == 9);
    }

    [Fact]
    public void A_syntax_error_on_the_first_line_has_exact_columns()
    {
        ScriptCompilation result = Compile("int x = ;");

        result.Errors.Should().Contain(e => e.Line == 1 && e.Column == 9);
    }

    [Fact]
    public void The_assembly_never_refers_to_bimproxy()
    {
        ScriptCompilation result = Compile("ctx.Log(\"hello\");");

        using var pe = new PEReader(new MemoryStream(result.Assembly!));
        MetadataReader metadata = pe.GetMetadataReader();
        string[] references = metadata.AssemblyReferences.Select(h => metadata.GetString(metadata.GetAssemblyReference(h).Name)).ToArray();

        references.Should().NotBeEmpty();
        references.Should().NotContain(name => name.StartsWith("BIMproxy", System.StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Dynamic_binding_cannot_hide_a_call_from_the_checks()
    {
        ScriptCompilation result = Compile("dynamic file = null; file.Delete(\"x\");");

        result.Succeeded.Should().BeFalse();
        (result.Errors.Count + result.Violations.Count).Should().BeGreaterThan(0, "either the compiler or the allow-list refuses dynamic");
    }

    [Fact]
    public void Types_next_to_statements_are_an_error_not_a_silent_choice()
    {
        ScriptCompilation result = Compile("ctx.Log(\"x\");\npublic class Late { }");

        result.Succeeded.Should().BeFalse();
    }

    [Fact]
    public void Every_compilation_has_its_own_assembly_name()
    {
        ScriptCompilation first = Compile("ctx.Log(\"x\");");
        ScriptCompilation second = Compile("ctx.Log(\"x\");");

        AssemblyName(first.Assembly!).Should().NotBe(AssemblyName(second.Assembly!));
    }

    private static IEnumerable<string> TypeNames(byte[] assembly)
    {
        using var pe = new PEReader(new MemoryStream(assembly));
        MetadataReader metadata = pe.GetMetadataReader();
        foreach (TypeDefinitionHandle handle in metadata.TypeDefinitions)
        {
            TypeDefinition type = metadata.GetTypeDefinition(handle);
            string name = metadata.GetString(type.Name);
            string ns = metadata.GetString(type.Namespace);
            yield return ns.Length == 0 ? name : ns + "." + name;
        }
    }

    private static string AssemblyName(byte[] assembly)
    {
        using var pe = new PEReader(new MemoryStream(assembly));
        MetadataReader metadata = pe.GetMetadataReader();
        return metadata.GetString(metadata.GetAssemblyDefinition().Name);
    }
}
