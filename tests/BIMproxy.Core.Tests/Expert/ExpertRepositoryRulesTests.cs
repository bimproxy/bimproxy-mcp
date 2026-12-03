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
            Path.Combine("src", "BIMproxy.Revit", "Dev", "DevRequestHandler.cs"),
        ];

        string[] offenders = SourceFiles()
            .Where(f => System.Text.RegularExpressions.Regex.IsMatch(File.ReadAllText(f), @"\bUpdateExpert\s*\("))
            .Where(f => !allowed.Any(a => f.EndsWith(a, StringComparison.OrdinalIgnoreCase)))
            .ToArray();

        offenders.Should().BeEmpty("no tool and no AI can change expert mode: only the user in the panel (ADR 0027)");
    }

    [Fact]
    public void The_debug_handler_that_changes_the_settings_does_not_exist_in_release_builds()
    {
        string handler = File.ReadAllText(Path.Combine(Root, "src", "BIMproxy.Revit", "Dev", "DevRequestHandler.cs"));

        handler.Should().Contain("UpdateExpert");
        handler.Split('\n').First(l => l.Length > 0 && !l.StartsWith("//", StringComparison.Ordinal)).Trim().Should().Be("#if DEBUG");
    }

    [Fact]
    public void The_expert_tools_are_in_the_expert_toolset_and_are_high_risk()
    {
        ToolCatalog.All.Single(d => d.Name == ExecuteCsharpTool.Name).Toolset.Should().Be(Toolsets.Expert);
        ToolCatalog.All.Single(d => d.Name == ExecuteCsharpTool.Name).Risk.Should().Be(RiskLevel.Script);
        ToolCatalog.All.Single(d => d.Name == SetDialogAnswersTool.Name).Toolset.Should().Be(Toolsets.Expert);
        ToolCatalog.All.Where(d => d.Risk == RiskLevel.Script).Select(d => d.Name).Should().Equal(ExecuteCsharpTool.Name);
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
