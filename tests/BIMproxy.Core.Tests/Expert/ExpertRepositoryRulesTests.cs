// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.IO;
using System.Linq;
using BIMproxy.Contracts.Tools;
using BIMproxy.Contracts.Tools.Expert;

namespace BIMproxy.Core.Tests.Expert;

/// <summary>Rules of the source tree that keep expert mode what ADR 0027 says it is.</summary>
public sealed class ExpertRepositoryRulesTests
{
    private static readonly string Root = FindRoot();

    [Fact]
    public void Roslyn_is_referenced_by_the_server_and_by_nothing_else()
    {
        string[] projects = Directory.GetFiles(Path.Combine(Root, "src"), "*.csproj", SearchOption.AllDirectories)
            .Where(f => !IsBuildOutput(f))
            .Where(f => File.ReadAllText(f).Contains("Microsoft.CodeAnalysis", StringComparison.Ordinal))
            .Select(f => Path.GetFileName(f))
            .ToArray();

        projects.Should().Equal("BIMproxy.Server.csproj");
    }

    [Fact]
    public void No_source_outside_the_server_uses_roslyn()
    {
        string server = Path.Combine(Root, "src", "BIMproxy.Server") + Path.DirectorySeparatorChar;
        string[] offenders = SourceFiles()
            .Where(f => !f.StartsWith(server, StringComparison.OrdinalIgnoreCase))
            .Where(f => File.ReadAllText(f).Contains("using Microsoft.CodeAnalysis", StringComparison.Ordinal))
            .ToArray();

        offenders.Should().BeEmpty("Roslyn is never loaded in Revit (ADR 0027)");
    }

    [Fact]
    public void Only_the_panel_the_startup_and_the_debug_handler_change_the_expert_settings()
    {
        string[] allowed =
        [
            Path.Combine("src", "BIMproxy.Core", "Settings", "BimproxySettings.cs"),
            Path.Combine("src", "BIMproxy.Revit.UI", "PanelViewModel.Expert.cs"),
            Path.Combine("src", "BIMproxy.Revit", "BimproxyApplication.cs"),
            Path.Combine("src", "BIMproxy.Revit", "Expert", "ExecuteCsharpHandler.cs"),
            Path.Combine("src", "BIMproxy.Revit", "Dev", "DevSettingsMethods.cs"),
        ];

        string[] offenders = SourceFiles()
            .Where(f => System.Text.RegularExpressions.Regex.IsMatch(File.ReadAllText(f), @"\bUpdateExpert\s*\("))
            .Where(f => !allowed.Any(a => f.EndsWith(a, StringComparison.OrdinalIgnoreCase)))
            .ToArray();

        offenders.Should().BeEmpty("no tool and no AI can change expert mode: only the user in the panel (ADR 0027)");
    }

    [Fact]
    public void Only_the_handler_after_an_approval_and_the_panel_delete_write_the_module_store()
    {
        // The equivalent of the rule on the expert settings: every other file that touches the store may only read it.
        string[] allowed =
        [
            Path.Combine("src", "BIMproxy.Core", "Expert", "ScriptModuleStore.cs"),
            Path.Combine("src", "BIMproxy.Revit", "Expert", "ManageScriptModulesHandler.cs"),
            Path.Combine("src", "BIMproxy.Revit.UI", "ViewModels", "ScriptModulesModel.cs"),
        ];

        string[] offenders = SourceFiles()
            .Where(f => File.ReadAllText(f).Contains("ScriptModuleStore", StringComparison.Ordinal))
            .Where(f => System.Text.RegularExpressions.Regex.IsMatch(File.ReadAllText(f), @"\.(Save|Delete)\s*\("))
            .Where(f => !allowed.Any(a => f.EndsWith(a, StringComparison.OrdinalIgnoreCase)))
            .ToArray();

        offenders.Should().BeEmpty("a module is stored only after the user's click (the handler), and deleted by the user (the panel)");
    }

    [Fact]
    public void The_handler_stores_a_module_only_after_it_consumed_the_grant_of_the_users_click()
    {
        string handler = File.ReadAllText(Path.Combine(Root, "src", "BIMproxy.Revit", "Expert", "ManageScriptModulesHandler.cs"));

        int seal = handler.IndexOf("VerifyModule", StringComparison.Ordinal);
        int grant = handler.IndexOf("TryConsumeGrant", seal, StringComparison.Ordinal);
        int save = handler.IndexOf("_store.Save(", StringComparison.Ordinal);

        seal.Should().BePositive();
        grant.Should().BeGreaterThan(seal);
        save.Should().BeGreaterThan(grant);
        handler.Split("_store.Save(").Length.Should().Be(2, "one single place stores a module");
        handler.Should().NotContain("ExpertMode.TrustUntilRevitCloses", "trust mode never skips the approval of a save");
        handler.Should().NotContain("IsTrusted");
    }

    [Fact]
    public void The_server_and_the_run_path_only_read_the_module_store()
    {
        string server = File.ReadAllText(Path.Combine(Root, "src", "BIMproxy.Server", "Expert", "ExpertScriptService.cs"));
        string run = File.ReadAllText(Path.Combine(Root, "src", "BIMproxy.Revit", "Expert", "ExecuteCsharpHandler.cs"));

        server.Should().NotMatchRegex(@"_modules\.(Save|Delete)\(");
        run.Should().NotMatchRegex(@"_modules\.(Save|Delete)\(");
        run.Should().Contain("VerifyModule(request)");
    }

    [Fact]
    public void Modules_add_nothing_to_the_tool_lists_and_the_catalog_has_one_tool_for_them()
    {
        // A module is never a tool: no descriptor, no description and no schema carries a module name or a list of them.
        ToolCatalog.All.Count(d => d.Name.Contains("module", StringComparison.OrdinalIgnoreCase)).Should().Be(1);
        ToolCatalog.All.Single(d => d.Name == ManageScriptModulesTool.Name).Toolset.Should().Be(Toolsets.Expert);
        string[] source = SourceFiles()
            .Where(f => File.ReadAllText(f).Contains("ScriptModuleStore", StringComparison.Ordinal))
            .Where(f => f.Contains(Path.Combine("src", "BIMproxy.Server", "Tools"), StringComparison.OrdinalIgnoreCase))
            .ToArray();
        source.Should().BeEmpty("tools/list and describe_capabilities are built without the store");
    }

    [Fact]
    public void The_arguments_of_the_ai_cannot_carry_a_seal_for_a_module()
    {
        typeof(ManageScriptModulesRequest).GetProperties().Select(p => p.Name).Should().NotContain(["Seal", "AllowFilesAndNetwork", "AllowPrograms", "Notes"]);
        typeof(ExecuteCsharpRequest).GetProperties().Select(p => p.Name).Should().NotContain(["ModuleSha256", "Seal"]);
    }

    [Fact]
    public void The_debug_handler_that_changes_the_settings_does_not_exist_in_release_builds()
    {
        string handler = File.ReadAllText(Path.Combine(Root, "src", "BIMproxy.Revit", "Dev", "DevSettingsMethods.cs"));

        handler.Should().Contain("UpdateExpert");
        handler.Split('\n').First(l => l.Length > 0 && !l.StartsWith("//", StringComparison.Ordinal)).Trim().Should().Be("#if DEBUG");
    }

    [Fact]
    public void The_expert_tools_are_in_the_expert_toolset_and_are_high_risk()
    {
        ToolCatalog.All.Single(d => d.Name == ExecuteCsharpTool.Name).Toolset.Should().Be(Toolsets.Expert);
        ToolCatalog.All.Single(d => d.Name == ExecuteCsharpTool.Name).Risk.Should().Be(RiskLevel.Script);
        ToolCatalog.All.Single(d => d.Name == SetDialogAnswersTool.Name).Toolset.Should().Be(Toolsets.Expert);
        ToolCatalog.All.Single(d => d.Name == ManageScriptModulesTool.Name).Toolset.Should().Be(Toolsets.Expert);
        ToolCatalog.All.Where(d => d.Risk == RiskLevel.Script).Select(d => d.Name).Should().BeEquivalentTo(ExecuteCsharpTool.Name, ManageScriptModulesTool.Name);
    }

    [Fact]
    public void The_arguments_of_the_ai_cannot_carry_an_assembly_or_a_seal()
    {
        string[] properties = typeof(ExecuteCsharpRequest).GetProperties().Select(p => p.Name).ToArray();

        properties.Should().NotContain(["Assembly", "Seal", "AllowFilesAndNetwork", "AllowPrograms"]);
    }

    [Fact]
    public void The_ai_has_no_tool_to_change_the_settings()
    {
        // Every tool that mentions the settings in its arguments would be a way round the panel.
        string[] suspicious = ToolCatalog.All
            .Where(d => d.RequestType.GetProperties().Any(p => p.Name.Contains("ExpertMode", StringComparison.OrdinalIgnoreCase)
                || p.Name.Contains("AllowPrograms", StringComparison.OrdinalIgnoreCase)
                || p.Name.Contains("AllowFilesAndNetwork", StringComparison.OrdinalIgnoreCase)))
            .Select(d => d.Name)
            .ToArray();

        suspicious.Should().BeEmpty();
    }

    private static bool IsBuildOutput(string path) =>
        path.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar, StringComparison.Ordinal)
        || path.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar, StringComparison.Ordinal);

    private static string[] SourceFiles() =>
        Directory.GetFiles(Path.Combine(Root, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !IsBuildOutput(f))
            .ToArray();

    private static string FindRoot()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "BIMproxy.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Repository root (BIMproxy.slnx) not found.");
    }
}
