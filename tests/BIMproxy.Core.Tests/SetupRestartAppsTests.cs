// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace BIMproxy.Core.Tests;

/// <summary>
/// The restart button of the done screen: which desktop assistants it names (0, 1, 2 or more running), the step 1
/// sentences, and packaging/restart-apps.ps1 with fake processes (a polite close, never a kill).
/// </summary>
public sealed class SetupRestartAppsTests
{
    private static readonly string Root = FindRoot();

    private static string Setup => File.ReadAllText(Path.Combine(Root, "packaging", "BIMproxy.iss"), Encoding.UTF8);

    private static string Script => Path.Combine(Root, "packaging", "restart-apps.ps1");

    [Fact]
    public void The_restart_button_names_the_app_when_one_is_running_and_the_assistants_when_several()
    {
        string setup = Setup;

        setup.Should().Contain("english.RestartButton=Restart Claude").And.Contain("french.RestartButton=Redémarrer Claude")
            .And.Contain("english.RestartButtonApp=Restart %1").And.Contain("french.RestartButtonApp=Redémarrer %1")
            .And.Contain("english.RestartButtonMany=Restart the assistants").And.Contain("french.RestartButtonMany=Redémarrer les assistants");

        string label = Between(setup, "function RestartLabel: String;", "// Restart button:");
        label.Should().Contain("if RestartCount > 1 then").And.Contain("CustomMessage('RestartButtonMany')")
            .And.Contain("RestartIds = ',claude,'").And.Contain("CustomMessage('RestartButton')")
            .And.Contain("FmtMessage(CustomMessage('RestartButtonApp')");
        // Many first, then Claude with its usual text, then any other single app named by its display name.
        label.IndexOf("RestartButtonMany", StringComparison.Ordinal).Should().BeLessThan(label.IndexOf("RestartButtonApp", StringComparison.Ordinal));
    }

    [Fact]
    public void With_no_running_connected_desktop_assistant_there_is_no_restart_button_only_finish()
    {
        string setup = Setup;
        string prepare = Between(setup, "procedure PrepareDonePage;", "procedure InitializeWizard;");

        prepare.Should().Contain("ComputeRestartApps;").And.Contain("if RestartCount > 0 then").And.Contain("ShowRestartButtons")
            .And.Contain("CustomMessage('FinishButton')");
        setup.Should().Contain("(CurPageID = wpFinished) and (RestartCount > 0) and not LaterChosen and not WizardSilent");

        // The decision: only the four desktop apps, only the connected ones, only the running ones; silent installs restart nothing.
        string compute = Between(setup, "procedure ComputeRestartApps;", "// Keeps only the ids");
        compute.Should().Contain("if WizardSilent or NoClientFound then").And.Contain("DetectRunningApps")
            .And.Contain("ConsiderApp('claude', Running);").And.Contain("ConsiderApp('antigravity', Running);")
            .And.Contain("ConsiderApp('vscode', Running);").And.Contain("ConsiderApp('cursor', Running);")
            .And.NotContain("'codex'").And.NotContain("'gemini'");
        string connected = Between(setup, "function AppConnected(Id: String): Boolean;", "function AppDisplayName");
        connected.Should().Contain("ClientFound[I] and ClientBoxes[I].Checked and ((Id <> 'claude') or ClaudeDesktopFound)");
    }

    [Fact]
    public void Running_apps_are_read_once_by_image_and_path_and_the_test_build_can_replace_the_detection()
    {
        string setup = Setup;
        string detect = Between(setup, "function DetectRunningApps: String;", "// ---- Look");

        detect.Should().Contain("Get-Process -Name Claude,Antigravity,Code,Cursor").And.Contain("WindowsApps|AnthropicClaude")
            .And.Contain("Microsoft VS Code").And.Contain("{param:BIMPROXYTESTRUNNINGAPPS|}")
            .And.Contain("{param:BIMPROXYTESTCLAUDE|}");
    }

    [Fact]
    public void Step_one_names_the_desktop_assistants_then_the_command_line_ones_in_both_languages()
    {
        string setup = Setup;

        setup.Should().Contain("english.Step1CliOne=Restart %1 in its terminal.").And.Contain("french.Step1CliOne=Relancez %1 dans son terminal.")
            .And.Contain("english.Step1CliTwo=Restart %1 and %2 in their terminal.").And.Contain("french.Step1CliTwo=Relancez %1 et %2 dans leur terminal.")
            .And.Contain("english.Step1RestartTwo=Restart %1 and %2.").And.Contain("french.Step1RestartTwo=Redémarrez %1 et %2.");

        // Running desktop apps: "Restart ..."; closed ones: "Open ..."; command-line ones: "... in their terminal".
        setup.Should().Contain("english.Step1OpenOne=Open %1.").And.Contain("french.Step1OpenOne=Ouvrez %1.")
            .And.Contain("english.Step1OpenTwo=Open %1 and %2.").And.Contain("french.Step1OpenTwo=Ouvrez %1 et %2.");
        string step = Between(setup, "function RestartStepText: String;", "procedure PrepareDonePage;");
        step.Should().Contain("if ClientFound[I] and ClientBoxes[I].Checked then")
            .And.Contain("if Pos(',claude,', RestartIds) > 0 then").And.Contain("AddName(Closed, Name)")
            .And.Contain("Name := CustomMessage('ClaudeDesktop');", "Claude Desktop is named in full when Claude Code is named too")
            .And.Contain("AddName(Cli, CustomMessage('ClaudeCode'));")
            .And.Contain("else if Id = 'gemini' then").And.NotContain("(Id = 'codex')", "Codex may be the desktop app: it is named in the plain restart sentence")
            .And.Contain("'Step1OpenOne', 'Step1OpenTwo', ''").And.Contain("'Step1CliOne', 'Step1CliTwo', ''");
        setup.IndexOf("function RestartStepText: String;", StringComparison.Ordinal)
            .Should().BeGreaterThan(setup.IndexOf("procedure ComputeRestartApps;", StringComparison.Ordinal), "step 1 reads which apps are running");

        // Names never break across lines: the packed names get a non-breaking space.
        Between(setup, "function NoBreak(Name: String): String;", "// Names are packed").Should().Contain("#160");
        // Three or more command line assistants: "A, B and C" (the Two message with "A, B" and the last name).
        Between(setup, "function NameSentence(", "// Step 1 of the done screen").Should().Contain("FmtMessage(CustomMessage(TwoId), [Head, Parts[Count - 1]])");
    }

    [Fact]
    public void The_restart_click_runs_the_new_script_once_hidden_and_reports_each_app_still_open()
    {
        string setup = Setup;
        string restart = Between(setup, "function RestartApps: Boolean;", "procedure ShowRestartButtons;");

        restart.Should().Contain("restart-apps.ps1").And.Contain("' -Apps '").And.Contain("Args := Args + ' -DryRun'")
            .And.Contain("RunHidden(").And.Contain("RESULT ").And.Contain("CustomMessage('AppStillOpen')")
            .And.Contain("CustomMessage('ClaudeStillOpen')").And.Contain("CustomMessage('RestartFailed')");
        Between(restart, "if TestRoot <> '' then", "OutFile :=").Should().Contain("-DryRun");
        setup.Should().Contain("english.AppStillOpen=%1 is still open: save your work, close it, then open it again.")
            .And.Contain("french.AppStillOpen=%1 est toujours ouvert : enregistrez votre travail, fermez-le puis rouvrez-le.")
            .And.Contain("Source: \"{#SetupFilesDir}\\restart-apps.ps1\"; DestDir: \"{app}\"");
        File.ReadAllText(Path.Combine(Root, "scripts", "package.ps1")).Should().Contain("packaging\\restart-apps.ps1");
    }

    [Fact]
    public void Restart_apps_is_ascii_closes_politely_and_never_kills()
    {
        string script = File.ReadAllText(Script);

        script.Should().NotMatchRegex(@"[^\x00-\x7F]", "the script is ASCII only").And.Contain("CloseMainWindow()");
        script.Split('\n').Where(l => !l.TrimStart().StartsWith('#'))
            .Should().NotContain(l => l.Contains("Stop-Process", StringComparison.Ordinal) || l.Contains("taskkill", StringComparison.OrdinalIgnoreCase)
                || l.Contains(".Kill(", StringComparison.Ordinal), "an editor may hold unsaved files: it is never force-closed");
    }

    [Fact]
    public void An_app_that_closes_when_asked_is_started_again()
    {
        using FakeApp app = FakeApp.Start(closes: true);

        (int code, string output) = RunScript($"-Apps cursor -ProcessName {app.Name} -PathPattern {app.Name} -TimeoutSeconds 15 -StartCommand whoami.exe");

        code.Should().Be(0, output);
        output.Should().Contain("Started cursor whoami.exe").And.Contain("RESULT cursor restarted");
        app.Process.HasExited.Should().BeTrue();
    }

    [Fact]
    public void An_app_that_ignores_the_close_is_reported_still_open_left_running_and_not_started()
    {
        using FakeApp app = FakeApp.Start(closes: false);

        (int code, string output) = RunScript($"-Apps vscode -ProcessName {app.Name} -PathPattern {app.Name} -TimeoutSeconds 2 -StartCommand whoami.exe");

        code.Should().Be(5, output);
        output.Should().Contain("RESULT vscode still-open").And.NotContain("Started");
        app.Process.HasExited.Should().BeFalse("the script never kills an editor");
    }

    [Fact]
    public void A_dry_run_changes_nothing()
    {
        using FakeApp app = FakeApp.Start(closes: true);

        (int code, string output) = RunScript($"-Apps antigravity -ProcessName {app.Name} -PathPattern {app.Name} -TimeoutSeconds 2 -StartCommand whoami.exe -DryRun");

        code.Should().Be(0, output);
        output.Should().Contain("DRYRUN close antigravity pid " + app.Process.Id).And.Contain("RESULT antigravity dryrun").And.NotContain("Started");
        Thread.Sleep(500);
        app.Process.HasExited.Should().BeFalse("a dry run does not close anything");
    }

    [Fact]
    public void An_app_that_is_not_running_is_not_started_and_the_exit_code_stays_zero()
    {
        string fake = "NoSuchProcess" + Guid.NewGuid().ToString("N");

        (int code, string output) = RunScript($"-Apps cursor -ProcessName {fake} -PathPattern {fake} -StartCommand whoami.exe");

        code.Should().Be(0, output);
        output.Should().Contain("RESULT cursor not-running").And.NotContain("Started");
    }

    [Fact]
    public void Claude_goes_through_restart_claude_and_its_exit_code_is_mapped()
    {
        string folder = Path.Combine(Path.GetTempPath(), "restart-apps-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(folder);
        try
        {
            string fake = Path.Combine(folder, "fake-claude.ps1");
            File.WriteAllText(fake, "param([switch]$DryRun)\nif ($DryRun) { Write-Host 'FAKE dry-run' }\n$c = [int]$env:FAKE_CLAUDE_CODE\nexit $c\n");

            (int ok, string okOutput) = RunScript($"-Apps claude -ClaudeScript \"{fake}\"");
            ok.Should().Be(0, okOutput);
            okOutput.Should().Contain("RESULT claude restarted");

            (int dry, string dryOutput) = RunScript($"-Apps claude -ClaudeScript \"{fake}\" -DryRun");
            dry.Should().Be(0, dryOutput);
            dryOutput.Should().Contain("FAKE dry-run").And.Contain("RESULT claude dryrun");

            (int open, string openOutput) = RunScript($"-Apps claude -ClaudeScript \"{fake}\"", ("FAKE_CLAUDE_CODE", "5"));
            open.Should().Be(5, openOutput);
            openOutput.Should().Contain("RESULT claude still-open");

            (int failed, string failedOutput) = RunScript($"-Apps claude,nothing -ClaudeScript \"{fake}\"", ("FAKE_CLAUDE_CODE", "6"));
            failed.Should().Be(1, failedOutput);
            failedOutput.Should().Contain("RESULT claude error").And.Contain("RESULT nothing error");
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }

    private static string Between(string text, string start, string end)
    {
        int from = text.IndexOf(start, StringComparison.Ordinal);
        from.Should().BeGreaterThanOrEqualTo(0, "'" + start + "' exists");
        int to = text.IndexOf(end, from + start.Length, StringComparison.Ordinal);
        to.Should().BeGreaterThan(from, "'" + end + "' follows");
        return text[from..to];
    }

    private static (int ExitCode, string Output) RunScript(string arguments, params (string Name, string Value)[] environment)
    {
        ProcessStartInfo info = new("powershell.exe", $"-NoProfile -ExecutionPolicy Bypass -File \"{Script}\" {arguments}")
        {
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach ((string name, string value) in environment)
        {
            info.Environment[name] = value;
        }

        using Process process = Process.Start(info)!;
        string output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, output);
    }

    /// <summary>
    /// A fake app: a copy of powershell.exe under a unique name that shows a small window. It exits when the window is
    /// closed, or (closes: false) cancels the close and stays.
    /// </summary>
    private sealed class FakeApp : IDisposable
    {
        private readonly string _folder;

        private FakeApp(string name, string folder, Process process)
        {
            Name = name;
            _folder = folder;
            Process = process;
        }

        public string Name { get; }

        public Process Process { get; }

        public static FakeApp Start(bool closes)
        {
            string name = "FakeApp" + Guid.NewGuid().ToString("N")[..8];
            string folder = Path.Combine(Path.GetTempPath(), name);
            Directory.CreateDirectory(folder);
            string exe = Path.Combine(folder, name + ".exe");
            File.Copy(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"), exe);
            string cancel = closes ? string.Empty : "$f.Add_FormClosing({ param($s, $e) $e.Cancel = $true }); ";
            string command = "Add-Type -AssemblyName System.Windows.Forms; $f = New-Object System.Windows.Forms.Form; $f.Text = 'fake'; "
                + "$f.WindowState = 'Minimized'; "
                + cancel + "[System.Windows.Forms.Application]::Run($f)";
            ProcessStartInfo info = new(exe, "-NoProfile -STA -Command \"" + command + "\"") { UseShellExecute = false, CreateNoWindow = true };
            Process process = Process.Start(info)!;
            FakeApp app = new(name, folder, process);
            DateTime deadline = DateTime.UtcNow.AddSeconds(30);
            while (DateTime.UtcNow < deadline)
            {
                process.Refresh();
                if (process.MainWindowHandle != IntPtr.Zero)
                {
                    return app;
                }

                Thread.Sleep(200);
            }

            app.Dispose();
            throw new InvalidOperationException("The fake app never showed its window.");
        }

        public void Dispose()
        {
            if (!Process.HasExited)
            {
                // Only the fake started by this test: never a real application.
                Process.Kill();
            }

            Process.WaitForExit(5000);
            Process.Dispose();
            Directory.Delete(_folder, true);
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
