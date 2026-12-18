// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.IO;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace BIMproxy.Core.Tests;

/// <summary>
/// Design rules of the setup: three screens, no path or licence page, brand images at three scales,
/// and no "beta" wording in any user-facing text.
/// </summary>
public sealed class SetupDesignTests
{
    private static readonly string Root = FindRoot();

    private static string Setup => File.ReadAllText(Path.Combine(Root, "packaging", "BIMproxy.iss"), Encoding.UTF8);

    [Fact]
    public void Setup_runs_the_64_bit_powershell_so_the_scripts_can_read_the_path_of_claude_desktop()
    {
        // The setup is 32-bit: {sys} would start the 32-bit PowerShell, which cannot read the path of 64-bit processes.
        Setup.Should().NotContain("{sys}\\WindowsPowerShell").And.Contain("{sysnative}\\WindowsPowerShell");
    }

    [Fact]
    public void The_welcome_screen_lists_every_supported_assistant_in_order_with_one_box_for_claude()
    {
        string setup = Setup;
        string[] rows =
        [
            "AddClient('claude', 'Claude',", "AddClient('codex', 'Codex',", "AddClient('antigravity', 'Antigravity',",
            "AddClient('vscode', 'VS Code',", "AddClient('cursor', 'Cursor',", "AddClient('gemini', 'Gemini CLI',",
        ];
        int[] positions = [.. rows.Select(r => setup.IndexOf(r, StringComparison.Ordinal))];
        positions.Should().OnlyContain(p => p >= 0, "every supported assistant has a row");
        positions.Should().BeInAscendingOrder("the order is Claude, Codex, Antigravity, VS Code, Cursor, Gemini CLI");

        // The one Claude box gives install.ps1 the ids of the Claude apps found; a row not found is greyed out, unchecked.
        setup.Should().Contain("Id := 'claude-desktop'").And.Contain("Id := Id + 'claude-code'");
        setup.Should().Contain("ClientBoxes[ClientCount].Enabled := Found;").And.Contain("ClientBoxes[ClientCount].Checked := Found;");
        setup.Should().Contain("english.ClientNotFound=(not found)").And.Contain("french.ClientNotFound=(non trouvé)");
    }

    [Fact]
    public void The_done_screen_names_the_assistants_that_were_connected()
    {
        Setup.Should().Contain("english.Step1RestartOne=Restart %1.").And.Contain("french.Step1RestartOne=Redémarrez %1.")
            .And.Contain("english.Step1RestartTwo=Restart %1 and %2.").And.Contain("french.Step1RestartTwo=Redémarrez %1 et %2.")
            .And.Contain("english.Step1RestartMany=Restart your AI assistants (%1).")
            .And.Contain("french.Step1RestartMany=Redémarrez vos assistants IA (%1).")
            .And.Contain("if ClientFound[I] and ClientBoxes[I].Checked then");
    }

    [Fact]
    public void The_install_summary_speaks_of_the_ai_assistant_not_of_claude_alone()
    {
        string install = File.ReadAllText(Path.Combine(Root, "packaging", "install.ps1"), Encoding.UTF8);
        install.Should().Contain("3. In your AI assistant, ask:").And.Contain("3. Dans votre assistant IA, demandez :")
            .And.Contain("that the assistant was restarted").And.Contain("que l'assistant a ete redemarre")
            .And.NotContain("In Claude, ask").And.NotContain("Dans Claude, demandez");
    }

    [Fact]
    public void The_welcome_screen_is_laid_out_from_its_content_so_every_state_fits()
    {
        string setup = Setup;
        string layout = setup[setup.IndexOf("procedure LayoutWelcome;", StringComparison.Ordinal)..setup.IndexOf("// Refreshes the live part of the welcome screen", StringComparison.Ordinal)];

        // Taller than the modern default, blocks placed one under the other, Retry beside the "Revit is open" line.
        setup.Should().Contain("WizardSizePercent=120,128");
        layout.Should().Contain("Top := Top + UpdateHint.Height").And.Contain("if WelcomeInfo.Visible then")
            .And.Contain("RetryButton.Left := WelcomeLeft + WelcomeWidth - RetryButton.Width;")
            .And.NotContainAny("Top := 3", "Top := 4");
        Regex.Matches(layout, @"\b\d{2,}\b").Cast<Match>().Select(m => layout.Substring(Math.Max(0, m.Index - 7), 7))
            .Should().OnlyContain(before => before.EndsWith("ScaleY(", StringComparison.Ordinal) || before.EndsWith("ScaleX(", StringComparison.Ordinal), "every length is in scaled units");
        string refresh = setup[setup.IndexOf("procedure RefreshWelcome;", StringComparison.Ordinal)..setup.IndexOf("procedure RetryClick", StringComparison.Ordinal)];
        refresh.Should().Contain("LayoutWelcome;", "showing or hiding a line moves the blocks under it");
    }

    [Fact]
    public void The_simulated_detection_of_assistants_exists_only_in_the_test_build()
    {
        string setup = Setup;
        int use = setup.IndexOf("{param:BIMPROXYTESTCLIENTS|}", StringComparison.Ordinal);
        use.Should().BePositive();
        int ifdef = setup.LastIndexOf("#ifdef TestBuild", use, StringComparison.Ordinal);
        int endif = setup.LastIndexOf("#endif", use, StringComparison.Ordinal);
        ifdef.Should().BeGreaterThan(endif, "the switch is read only between #ifdef TestBuild and its #endif");
    }

    [Fact]
    public void The_setup_has_three_screens_and_no_path_group_ready_or_licence_page()
    {
        string setup = Setup;

        setup.Should().Contain("DisableWelcomePage=no")
            .And.Contain("DisableDirPage=yes")
            .And.Contain("DisableProgramGroupPage=yes")
            .And.Contain("DisableReadyPage=yes")
            .And.Contain("PrivilegesRequired=lowest")
            .And.Contain("ShowLanguageDialog=no")
            .And.NotContain("LicenseFile=")
            .And.NotContain("InfoBeforeFile=")
            .And.NotContain("[Tasks]")
            .And.NotContain("[Components]");
    }

    [Fact]
    public void The_setup_follows_the_windows_mode_and_ships_the_brand_images_at_three_scales()
    {
        string setup = Setup;

        setup.Should().Contain("WizardStyle=modern dynamic windows11");
        foreach (string directive in new[] { "WizardImageFile=", "WizardImageFileDynamicDark=", "WizardSmallImageFile=", "WizardSmallImageFileDynamicDark=" })
        {
            Regex.Matches(setup, "^" + directive + @".*-100\.png,.*-150\.png,.*-200\.png\s*$", RegexOptions.Multiline).Should().HaveCount(1, directive);
        }

        foreach (string appearance in new[] { "light", "dark" })
        {
            foreach (int percent in new[] { 100, 150, 200 })
            {
                (int width, int height) = PngSize(Path.Combine(Root, "packaging", "assets", $"wizard-{appearance}-{percent}.png"));
                width.Should().Be(164 * percent / 100);
                height.Should().Be(314 * percent / 100);
                (int small, _) = PngSize(Path.Combine(Root, "packaging", "assets", $"small-{appearance}-{percent}.png"));
                small.Should().Be((int)Math.Round(55 * percent / 100.0), because: "55 px at 100 percent, scaled and rounded");
            }
        }

        File.Exists(Path.Combine(Root, "packaging", "assets", "BIMproxy.ico")).Should().BeTrue();
        File.Exists(Path.Combine(Root, "packaging", "assets", "generate-assets.ps1")).Should().BeTrue("the generator is committed with its output");
        setup.Should().Contain("SetupIconFile=assets\\BIMproxy.ico").And.Contain("UninstallDisplayIcon={app}\\BIMproxy.ico");
    }

    [Fact]
    public void The_uninstall_entry_names_the_product_publisher_and_site()
    {
        string setup = Setup;

        setup.Should().Contain("UninstallDisplayName={#AppTitle}")
            .And.Contain("AppPublisher=BIMproxy").And.NotContain("AppPublisher=The ")
            .And.Contain("AppPublisherURL=https://bimproxy.com")
            .And.Contain("AppVersion={#AppVersion}");
    }

    [Fact]
    public void A_silent_install_never_restarts_Claude()
    {
        // Inno Setup calls NextButtonClick in silent mode too: without this guard a silent install (IT deployment, an AI
        // client running the setup) closed Claude Desktop without the user's consent.
        string setup = Setup;
        int start = setup.IndexOf("function NextButtonClick", StringComparison.Ordinal);
        start.Should().BeGreaterThan(0);
        int end = setup.IndexOf("end;", start, StringComparison.Ordinal);
        string next = setup[start..end];

        next.Should().Contain("RestartApps").And.Contain("not WizardSilent");
    }

    [Fact]
    public void Restarting_Claude_shows_a_marquee_bar_that_is_hidden_again_on_success_and_on_failure()
    {
        string setup = Setup;
        int start = setup.IndexOf("function RestartApps", StringComparison.Ordinal);
        int end = setup.IndexOf("procedure ShowRestartButtons", StringComparison.Ordinal);
        start.Should().BeGreaterThan(0);
        end.Should().BeGreaterThan(start);
        string restart = setup[start..end];

        setup.Should().Contain("RestartProgress: TNewProgressBar");
        restart.Should().Contain("RestartProgress.Style := npbstMarquee").And.Contain("RestartProgress.Visible := True");
        // The finally block runs on success and on failure.
        restart.IndexOf("RestartProgress.Visible := False", StringComparison.Ordinal)
            .Should().BeGreaterThan(restart.IndexOf("finally", StringComparison.Ordinal));
        restart.IndexOf("RestartProgress.Visible := True", StringComparison.Ordinal)
            .Should().BeLessThan(restart.IndexOf("RunHidden(", StringComparison.Ordinal));
    }

    [Fact]
    public void The_setup_opens_the_guide_only_when_the_user_clicks_and_offers_english_and_french()
    {
        string setup = Setup;

        setup.Should().Contain("ShellExec('open', 'https://bimproxy.com/docs'");
        Regex.Matches(setup, @"^english\.(\w+)=", RegexOptions.Multiline).Select(m => m.Groups[1].Value)
            .Should().BeEquivalentTo(Regex.Matches(setup, @"^french\.(\w+)=", RegexOptions.Multiline).Select(m => m.Groups[1].Value));
    }

    [Fact]
    public void The_setup_file_keeps_its_byte_order_mark_because_the_french_texts_have_accents()
    {
        byte[] head = File.ReadAllBytes(Path.Combine(Root, "packaging", "BIMproxy.iss")).Take(3).ToArray();

        head.Should().Equal(0xEF, 0xBB, 0xBF);
    }

    [Theory]
    [InlineData("packaging/BIMproxy.iss")]
    [InlineData("packaging/README.txt")]
    [InlineData("packaging/install.ps1")]
    [InlineData("packaging/install-prompt.md")]
    [InlineData("docs/install.md")]
    [InlineData("docs/fr/install.md")]
    [InlineData("src/BIMproxy.Revit.UI/Resources/Strings.resx")]
    [InlineData("src/BIMproxy.Revit.UI/Resources/Strings.fr.resx")]
    public void User_facing_texts_do_not_say_beta(string relativePath)
    {
        string text = File.ReadAllText(Path.Combine(Root, relativePath.Replace('/', Path.DirectorySeparatorChar)), Encoding.UTF8);

        Regex.IsMatch(text, @"\bb(e|ê)ta\b", RegexOptions.IgnoreCase).Should().BeFalse(relativePath);
    }

    [Fact]
    public void The_package_and_the_setup_are_named_in_lower_case_with_the_version()
    {
        string package = File.ReadAllText(Path.Combine(Root, "scripts", "package.ps1"));

        package.Should().Contain("\"bimproxy-$Version-win-x64.zip\"").And.Contain("\"bimproxy-$Version-setup.exe\"");
    }

    [Fact]
    public void Restart_claude_closes_politely_first_force_closes_only_what_remains_and_never_hard_codes_the_app_id()
    {
        string script = File.ReadAllText(Path.Combine(Root, "packaging", "restart-claude.ps1"));

        script.Should().Contain("taskkill.exe\" /PID").And.NotContain("pzs8sxrjxfjjc")
            .And.Contain("Get-StartApps").And.Contain("WindowsApps|AnthropicClaude")
            .And.Contain("Stop-Process -Id $p.Id -Force").And.Contain("shell:AppsFolder");
        script.Split('\n').Where(l => l.Contains("taskkill.exe", StringComparison.Ordinal) && !l.TrimStart().StartsWith('#'))
            .Should().OnlyContain(l => !l.Contains("/F", StringComparison.OrdinalIgnoreCase), "the polite close never uses /F");
        script.Split('\n').Where(l => l.Contains("Stop-Process -Id", StringComparison.Ordinal) && !l.TrimStart().StartsWith('#'))
            .Should().HaveCount(1, "the only force-close is the one of the processes that remain after the polite close");
        script.Should().NotMatchRegex(@"[^\x00-\x7F]", "the script is ASCII only");
    }

    [Fact]
    public void Restart_claude_force_closes_a_claude_desktop_process_that_ignores_the_polite_close_and_starts_again()
    {
        string script = Path.Combine(Root, "packaging", "restart-claude.ps1");
        string name = "FakeClaude" + Guid.NewGuid().ToString("N")[..8];
        string folder = Path.Combine(Path.GetTempPath(), name);
        Directory.CreateDirectory(folder);
        string fake = Path.Combine(folder, name + ".exe");
        File.Copy(Path.Combine(Environment.SystemDirectory, "ping.exe"), fake);
        using Process target = Process.Start(new ProcessStartInfo(fake, "-n 120 127.0.0.1") { UseShellExecute = false, CreateNoWindow = true })!;
        try
        {
            string arguments = $"-ProcessName {name} -PathPattern {name} -TimeoutSeconds 2 -StartCommand whoami.exe";

            (int dryCode, string dry) = RunPowerShell(script, arguments + " -DryRun");
            dryCode.Should().Be(0);
            dry.Should().Contain("DRYRUN close pid " + target.Id).And.Contain("DRYRUN then force-close").And.Contain("DRYRUN start command whoami.exe");
            target.HasExited.Should().BeFalse("a dry run changes nothing");

            (int code, string output) = RunPowerShell(script, arguments);
            code.Should().Be(0, output);
            output.Should().Contain("Force-closing pid " + target.Id).And.Contain("Started command whoami.exe");
            target.WaitForExit(5000).Should().BeTrue();
        }
        finally
        {
            if (!target.HasExited)
            {
                target.Kill();
            }

            target.WaitForExit(5000);
            Directory.Delete(folder, true);
        }
    }

    [Fact]
    public void Restart_claude_test_mode_touches_nothing_and_starts_the_given_command()
    {
        string script = Path.Combine(Root, "packaging", "restart-claude.ps1");
        string fake = "NoSuchProcess" + Guid.NewGuid().ToString("N");

        (int dryCode, string dry) = RunPowerShell(script, $"-ProcessName {fake} -DryRun -StartCommand whoami.exe");
        dryCode.Should().Be(0);
        dry.Should().Contain("DRYRUN Claude Desktop is not running").And.Contain("DRYRUN start command whoami.exe");

        (int code, string output) = RunPowerShell(script, $"-ProcessName {fake} -StartCommand whoami.exe");
        code.Should().Be(0);
        output.Should().Contain("Started command whoami.exe");
    }

    [Fact]
    public void Restart_failures_keep_the_done_page_open_and_unreadable_claude_processes_are_not_ignored()
    {
        string setup = Setup;
        string script = File.ReadAllText(Path.Combine(Root, "packaging", "restart-claude.ps1"));
        string uninstall = File.ReadAllText(Path.Combine(Root, "packaging", "uninstall.ps1"));

        setup.Should().Contain("english.RestartFailed=Could not restart Claude. Quit Claude from its tray icon (right-click, Quit), then open it again.")
            .And.Contain("french.RestartFailed=Impossible de redémarrer Claude. Quittez Claude depuis son icône de la zone de notification (clic droit, Quitter), puis rouvrez-le.")
            .And.Contain("if Rc = 0 then").And.Contain("CustomMessage('RestartFailed')");
        script.Should().Contain("Get-UnreadableClaudeProcesses").And.Contain("$undecidable");
        uninstall.Should().Contain("+ '\').StartsWith($DataRoot.TrimEnd([char]92) + '\'");
    }

    [Fact]
    public void The_done_page_always_gets_cancel_back_and_later_finishes_the_wizard()
    {
        string setup = Setup;

        setup.Should().Contain("WizardForm.CancelButton.Enabled := True", "the installing step disabled Cancel and the X: the done page enables them again")
            .And.Contain("WizardForm.CancelButton.OnClick := @LaterClick", "Inno ignores its own Cancel handling on the finished page")
            .And.Contain("PostMessage(WizardForm.NextButton.Handle, $00F5, 0, 0)")
            .And.Contain("WizardForm.OnCloseQuery := @DoneCloseQuery", "the X of the title bar works on the done page")
            .And.Contain("not LaterChosen")
            .And.Contain("finally");
    }

    [Fact]
    public void The_long_steps_of_the_setup_keep_the_wizard_responsive()
    {
        string setup = Setup;

        setup.Should().Contain("CreateProcessW@kernel32.dll").And.Contain("PeekMessageW@user32.dll").And.Contain("WaitForSingleObject(Info.hProcess, 25)");
        setup.Should().NotContain("ewWaitUntilTerminated, Code)", "RunHidden no longer blocks the UI thread in Exec");
    }

    private static (int ExitCode, string Output) RunPowerShell(string script, string arguments)
    {
        ProcessStartInfo info = new("powershell.exe", $"-NoProfile -ExecutionPolicy Bypass -File \"{script}\" {arguments}")
        {
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using Process process = Process.Start(info)!;
        string output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, output);
    }

    private static (int Width, int Height) PngSize(string path)
    {
        byte[] bytes = File.ReadAllBytes(path);
        bytes.Take(8).Should().Equal(0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A);
        int width = (bytes[16] << 24) | (bytes[17] << 16) | (bytes[18] << 8) | bytes[19];
        int height = (bytes[20] << 24) | (bytes[21] << 16) | (bytes[22] << 8) | bytes[23];
        return (width, height);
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
