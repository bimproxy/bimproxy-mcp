// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace BIMproxy.Core.Tests;

/// <summary>
/// Static rules of the installer files before the 0.1 release: the setup never starts a program by bare name, the done
/// page carries a first question and a troubleshooting line, the French texts have their accents, the version caveat is
/// everywhere, and the packaging and schema files live where the scripts and the tests look for them.
/// </summary>
public sealed class InstallerTextAndLayoutTests
{
    private static readonly string Root = FindRoot();

    private static string Read(string relative) => File.ReadAllText(Path.Combine(Root, relative.Replace('/', Path.DirectorySeparatorChar)), Encoding.UTF8);

    [Fact]
    public void The_setup_starts_every_program_by_its_full_system_path()
    {
        string setup = Read("packaging/BIMproxy.iss");

        setup.Should().NotContain("/C tasklist").And.NotContain("| find ");
        setup.Should().Contain("{sys}\\tasklist.exe").And.Contain("{sys}\\find.exe");
        Regex.Matches(setup, @"Exec\(ExpandConstant\('\{sys\}\\[^']+'\)").Should().NotBeEmpty();
    }

    [Fact]
    public void The_done_page_has_two_short_steps_and_a_calm_notice_for_exit_code_5()
    {
        string setup = Read("packaging/BIMproxy.iss");

        setup.Should().Contain("french.Step1Restart=Redémarrez Claude.")
            .And.Contain("french.Step2=Ouvrez Revit et cliquez sur « Toujours charger ».")
            .And.NotContain("Step3=").And.NotContain("Step4=").And.NotContain("HelpLine")
            .And.Contain("english.NoClientNotice=").And.Contain("french.NoClientNotice=")
            .And.Contain("NoClientFound := (Rc = 5);")
            .And.Contain("(Rc <> 0) and (Rc <> 5)", "exit code 5 is an install that worked: it is never rolled back")
            .And.Contain("StepTexts: array[1..2]");
        setup.Should().Contain("Args := Args + ' -NoPause'", "the hidden scripts never wait for a key");
    }

    [Fact]
    public void The_setup_maps_exit_code_6_to_a_Smart_App_Control_message_and_does_not_roll_back()
    {
        string setup = Read("packaging/BIMproxy.iss");
        string script = Read("packaging/install.ps1");

        setup.Should().Contain("english.ErrSmartAppControl=").And.Contain("french.ErrSmartAppControl=")
            .And.Contain("else if Rc = 6 then")
            .And.Contain("Result := CustomMessage('ErrSmartAppControl')")
            .And.Contain("-SmartAppControlState absent", "a test run of the setup never depends on the real machine");
        setup.IndexOf("else if Rc = 6 then", StringComparison.Ordinal).Should().BeLessThan(setup.IndexOf("(Rc <> 0) and (Rc <> 5)", StringComparison.Ordinal), "the code is handled before the generic rollback branch");
        script.Should().Contain("Exit-Install 6").And.Contain("6 Windows Smart App Control is on");
    }

    [Fact]
    public void The_package_readme_has_french_accents_a_byte_order_mark_and_the_version_caveat()
    {
        string path = Path.Combine(Root, "packaging", "README.txt");
        byte[] bytes = File.ReadAllBytes(path);
        string text = Encoding.UTF8.GetString(bytes);

        bytes.Take(3).Should().Equal(0xEF, 0xBB, 0xBF);
        text.Should().Contain("Exécuter avec PowerShell").And.Contain("DÉSINSTALLATION")
            .And.Contain("TESTED ON: Revit 2027. Built for Revit 2024, 2025 and 2026 as well, but NOT tested in Revit on those versions.")
            .And.Contain("TESTÉ SUR : Revit 2027.")
            .And.Contain("5 installed in Revit but no AI client");
        Regex.IsMatch(text, @"\bb(e|ê)ta\b", RegexOptions.IgnoreCase).Should().BeFalse();
    }

    [Fact]
    public void The_install_guides_carry_the_not_tested_caveat_and_the_french_guide_has_its_accents()
    {
        Read("docs/install.md").Should().Contain("**Tested on Revit 2027; built for 2024–2026, not tested in Revit.**")
            .And.Contain("Troubleshooting");
        string french = Read("docs/fr/install.md");
        french.Should().Contain("**Testé sur Revit 2027 ; construit pour 2024–2026, non testé dans Revit.**")
            .And.Contain("Dépannage").And.Contain("Après l'installation").And.Contain("Désinstallation");
        Regex.IsMatch(french, @"\b(telecharg|verifie|etape|desinstall|reglages)", RegexOptions.IgnoreCase).Should().BeFalse("the French guide is written with its accents");
    }

    [Fact]
    public void Packaging_files_and_schemas_live_where_the_scripts_and_projects_look_for_them()
    {
        File.Exists(Path.Combine(Root, "packaging", "BIMproxy.addin")).Should().BeTrue();
        File.Exists(Path.Combine(Root, "installer", "BIMproxy.addin")).Should().BeFalse("the manifest moved to packaging/");
        string schemas = Path.Combine(Root, "docs", "reference", "schemas");
        File.Exists(Path.Combine(schemas, "bimproxy.rules.schema.json")).Should().BeTrue();
        File.Exists(Path.Combine(schemas, "bimproxy.rules.example.json")).Should().BeTrue();
        Directory.Exists(Path.Combine(Root, "schemas")).Should().BeFalse("the schemas are published in docs/reference/schemas/");

        foreach (string file in new[] { "scripts/deploy.ps1", "scripts/package.ps1", "src/BIMproxy.Revit/BIMproxy.Revit.csproj", "packaging/assets/capture-screens.ps1" })
        {
            string text = Read(file);
            text.Should().Contain("packaging\\BIMproxy.addin", file).And.NotContain("installer\\BIMproxy.addin", file);
        }

        Read("docs/adr/0023-resources-prompts-rules.md").Should().NotContain("docs/schemas/");
        Read("src/BIMproxy.Core/Rules/ProjectRules.cs").Should().NotContain("docs/schemas/");
    }

    [Fact]
    public void The_installer_scripts_stay_ascii_so_that_windows_powershell_reads_them_right()
    {
        foreach (string name in new[] { "install.ps1", "uninstall.ps1", "install-lib.ps1" })
        {
            byte[] bytes = File.ReadAllBytes(Path.Combine(Root, "packaging", name));
            bytes.Should().OnlyContain(b => b < 0x80, name);
        }
    }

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
