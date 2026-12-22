// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace BIMproxy.Core.Tests;

/// <summary>
/// Tests of the beta package scripts: the Claude Desktop config merge and the install / uninstall
/// scripts. They run Windows PowerShell on fixture files in a temp folder and never touch the real user folders.
/// </summary>
public sealed class PackagingTests : IDisposable
{
    private static readonly string Root = FindRoot();
    private static readonly string NoClientsRoot = Path.Combine(Path.GetTempPath(), "bimproxy-pkg-no-clients-" + Guid.NewGuid().ToString("N"));
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "bimproxy-pkg-" + Guid.NewGuid().ToString("N"));

    public PackagingTests()
    {
        Directory.CreateDirectory(_temp);
    }

    public void Dispose()
    {
        Directory.Delete(_temp, recursive: true);
    }

    [Fact]
    public void Merge_keeps_other_servers_and_keys_replaces_the_old_entry_and_writes_a_backup()
    {
        string config = Path.Combine(_temp, "claude_desktop_config.json");
        string original = """
            {
              "theme": "dark",
              "preferences": { "a": [1, 2, 3], "b": null },
              "mcpServers": {
                "other": { "command": "other.exe", "args": ["--x"], "env": { "K": "V" } },
                "bimproxy": { "command": "C:\\old\\BIMproxy.Server.exe", "args": ["--old"] }
              }
            }
            """;
        File.WriteAllText(config, original);

        (int exit, string output) = RunLib($"Set-ClaudeDesktopMcpEntry -Path '{config}' -ServerExe 'C:\\new\\BIMproxy.Server.exe' | Out-Null");

        exit.Should().Be(0, output);
        using JsonDocument merged = JsonDocument.Parse(File.ReadAllBytes(config));
        JsonElement rootElement = merged.RootElement;
        rootElement.GetProperty("theme").GetString().Should().Be("dark");
        rootElement.GetProperty("preferences").GetProperty("a").GetArrayLength().Should().Be(3);
        rootElement.GetProperty("preferences").GetProperty("b").ValueKind.Should().Be(JsonValueKind.Null);
        JsonElement servers = rootElement.GetProperty("mcpServers");
        servers.GetProperty("other").GetProperty("command").GetString().Should().Be("other.exe");
        servers.GetProperty("other").GetProperty("env").GetProperty("K").GetString().Should().Be("V");
        servers.GetProperty("bimproxy").GetProperty("command").GetString().Should().Be("C:\\new\\BIMproxy.Server.exe");
        servers.GetProperty("bimproxy").GetProperty("args").GetArrayLength().Should().Be(0);
        File.ReadAllBytes(config).Take(3).Should().NotEqual(new byte[] { 0xEF, 0xBB, 0xBF }, "the file is UTF-8 without BOM");

        string[] backups = Directory.GetFiles(_temp, "claude_desktop_config.json.bak-*");
        backups.Should().HaveCount(1);
        File.ReadAllText(backups[0]).Should().Be(original);
    }

    [Fact]
    public void Merge_adds_the_servers_section_when_the_file_has_none()
    {
        string config = Path.Combine(_temp, "claude_desktop_config.json");
        File.WriteAllText(config, "{ \"theme\": \"light\" }");

        (int exit, string output) = RunLib($"Set-ClaudeDesktopMcpEntry -Path '{config}' -ServerExe 'C:\\s\\BIMproxy.Server.exe' | Out-Null");

        exit.Should().Be(0, output);
        using JsonDocument merged = JsonDocument.Parse(File.ReadAllBytes(config));
        merged.RootElement.GetProperty("theme").GetString().Should().Be("light");
        merged.RootElement.GetProperty("mcpServers").GetProperty("bimproxy").GetProperty("command").GetString().Should().Be("C:\\s\\BIMproxy.Server.exe");
    }

    [Fact]
    public void A_missing_file_is_created_with_its_folder_and_no_backup()
    {
        string config = Path.Combine(_temp, "new", "folder", "claude_desktop_config.json");

        (int exit, string output) = RunLib($"Set-ClaudeDesktopMcpEntry -Path '{config}' -ServerExe 'C:\\s\\BIMproxy.Server.exe' | Out-Null");

        exit.Should().Be(0, output);
        using JsonDocument created = JsonDocument.Parse(File.ReadAllBytes(config));
        created.RootElement.GetProperty("mcpServers").GetProperty("bimproxy").GetProperty("command").GetString().Should().Be("C:\\s\\BIMproxy.Server.exe");
        Directory.GetFiles(Path.GetDirectoryName(config)!, "*.bak-*").Should().BeEmpty();
    }

    [Theory]
    [InlineData("{ \"mcpServers\": { \"other\": ")]
    [InlineData("[1, 2, 3]")]
    [InlineData("not json at all")]
    public void Invalid_json_is_refused_and_nothing_changes(string content)
    {
        string config = Path.Combine(_temp, "claude_desktop_config.json");
        File.WriteAllText(config, content);

        (int exit, string output) = RunLib($"Set-ClaudeDesktopMcpEntry -Path '{config}' -ServerExe 'C:\\s\\BIMproxy.Server.exe' | Out-Null");

        exit.Should().NotBe(0);
        output.Should().Contain("Invalid");
        File.ReadAllText(config).Should().Be(content);
        Directory.GetFiles(_temp, "*.bak-*").Should().BeEmpty();
    }

    [Fact]
    public void Remove_deletes_only_the_bimproxy_entry()
    {
        string config = Path.Combine(_temp, "claude_desktop_config.json");
        File.WriteAllText(config, """{ "x": 1, "mcpServers": { "other": { "command": "o" }, "bimproxy": { "command": "b" } } }""");

        (int exit, string output) = RunLib($"Remove-ClaudeDesktopMcpEntry -Path '{config}' | Out-Null");

        exit.Should().Be(0, output);
        using JsonDocument result = JsonDocument.Parse(File.ReadAllBytes(config));
        result.RootElement.GetProperty("x").GetInt32().Should().Be(1);
        result.RootElement.GetProperty("mcpServers").TryGetProperty("bimproxy", out _).Should().BeFalse();
        result.RootElement.GetProperty("mcpServers").GetProperty("other").GetProperty("command").GetString().Should().Be("o");
    }

    [Fact]
    public void Install_then_uninstall_only_touch_the_given_roots_and_keep_user_data()
    {
        string package = BuildFakePackage();
        string addins = Path.Combine(_temp, "Addins");
        string data = Path.Combine(_temp, "data", "BIMproxy");
        string config = Path.Combine(_temp, "claude", "claude_desktop_config.json");
        Directory.CreateDirectory(Path.GetDirectoryName(config)!);
        File.WriteAllText(config, """{ "mcpServers": { "other": { "command": "o" } } }""");
        Directory.CreateDirectory(data);
        File.WriteAllText(Path.Combine(data, "settings.json"), "{}");
        string common = $"-AddinsRoot '{addins}' -DataRoot '{data}' -NoClaudeCode -SkipProcessCheck -ClaudeConfigPaths '{config}'";

        (int installExit, string installOutput) = RunScript(Path.Combine(package, "install.ps1"), $"{common} -ProgramFilesRoot '{Path.Combine(_temp, "pf")}' -Years 2026,2027");

        installExit.Should().Be(0, installOutput);
        File.Exists(Path.Combine(addins, "2027", "BIMproxy.addin")).Should().BeTrue();
        File.Exists(Path.Combine(addins, "2027", "BIMproxy", "BIMproxy.Revit.Loader.dll")).Should().BeTrue();
        File.Exists(Path.Combine(addins, "2026", "BIMproxy", "BIMproxy.Revit.Loader.dll")).Should().BeTrue();
        File.Exists(Path.Combine(data, "server", "BIMproxy.Server.exe")).Should().BeTrue();
        File.ReadAllText(Path.Combine(data, "settings.json")).Should().Be("{}");
        File.ReadAllText(config).Should().Contain("bimproxy").And.Contain("other");
        File.Exists(Path.Combine(data, "updates.json")).Should().BeFalse("no update notice choice was given: nothing is written, it stays off");

        (int uninstallExit, string uninstallOutput) = RunScript(Path.Combine(package, "uninstall.ps1"), common);

        uninstallExit.Should().Be(0, uninstallOutput);
        Directory.Exists(Path.Combine(addins, "2027", "BIMproxy")).Should().BeFalse();
        File.Exists(Path.Combine(addins, "2027", "BIMproxy.addin")).Should().BeFalse();
        Directory.Exists(Path.Combine(data, "server")).Should().BeFalse();
        File.Exists(Path.Combine(data, "settings.json")).Should().BeTrue("user data is kept");
        File.ReadAllText(config).Should().NotContain("bimproxy").And.Contain("other");
    }

    [Fact]
    public void Install_records_the_update_notice_choice_only_when_one_is_given()
    {
        string package = BuildFakePackage();
        string data = Path.Combine(_temp, "data", "BIMproxy");
        string updates = Path.Combine(data, "updates.json");
        string common = $"-AddinsRoot '{Path.Combine(_temp, "Addins")}' -DataRoot '{data}' -NoClaudeCode -NoClaudeDesktop -SkipProcessCheck -Years 2027";

        (int onExit, string onOutput) = RunScript(Path.Combine(package, "install.ps1"), common + " -UpdateNotice on");
        onExit.Should().Be(0, onOutput);
        BIMproxy.Core.Updates.UpdateNoticeState.Load(updates).Notify.Should().BeTrue();

        (int keepExit, string keepOutput) = RunScript(Path.Combine(package, "install.ps1"), common);
        keepExit.Should().Be(0, keepOutput);
        BIMproxy.Core.Updates.UpdateNoticeState.Load(updates).Notify.Should().BeTrue("without -UpdateNotice the previous choice is kept");

        (int offExit, string offOutput) = RunScript(Path.Combine(package, "install.ps1"), common + " -UpdateNotice off");
        offExit.Should().Be(0, offOutput);
        BIMproxy.Core.Updates.UpdateNoticeState.Load(updates).Notify.Should().BeFalse();

        (int badExit, _) = RunScript(Path.Combine(package, "install.ps1"), common + " -UpdateNotice maybe");
        badExit.Should().NotBe(0, "only on or off is accepted");
    }

    [Fact]
    public void Install_reports_exit_code_3_when_no_supported_revit_is_found()
    {
        string package = BuildFakePackage();
        string common = $"-AddinsRoot '{Path.Combine(_temp, "Addins")}' -DataRoot '{Path.Combine(_temp, "data", "BIMproxy")}' -ProgramFilesRoot '{Path.Combine(_temp, "pf")}' -NoClaudeCode -NoClaudeDesktop -SkipProcessCheck";

        (int exit, string output) = RunScript(Path.Combine(package, "install.ps1"), common);

        exit.Should().Be(3, output);
        Directory.Exists(Path.Combine(_temp, "data", "BIMproxy", "server")).Should().BeFalse();
    }

    [Fact]
    public void An_mcpservers_value_that_is_not_an_object_is_refused_and_nothing_changes()
    {
        string config = Path.Combine(_temp, "claude_desktop_config.json");
        string content = """{ "mcpServers": [ "x" ], "a": 1 }""";
        File.WriteAllText(config, content);

        (int exit, string output) = RunLib($"Set-ClaudeDesktopMcpEntry -Path '{config}' -ServerExe 'C:\\s\\b.exe' | Out-Null");

        exit.Should().NotBe(0);
        output.Should().Contain("mcpServers");
        File.ReadAllText(config).Should().Be(content);
        Directory.GetFiles(_temp, "*.bak-*").Should().BeEmpty();
    }

    [Fact]
    public void Special_characters_and_date_like_strings_survive_the_merge()
    {
        string config = Path.Combine(_temp, "claude_desktop_config.json");
        File.WriteAllText(config, """{ "note": "a<b>&c'd", "when": "2024-05-06T07:08:09Z", "mcpServers": {} }""");

        (int exit, string output) = RunLib($"Set-ClaudeDesktopMcpEntry -Path '{config}' -ServerExe 'C:\\s\\b.exe' | Out-Null");

        exit.Should().Be(0, output);
        using JsonDocument merged = JsonDocument.Parse(File.ReadAllBytes(config));
        merged.RootElement.GetProperty("note").GetString().Should().Be("a<b>&c'd");
        merged.RootElement.GetProperty("when").ValueKind.Should().Be(JsonValueKind.String);
        merged.RootElement.GetProperty("when").GetString().Should().StartWith("2024-05-06T07:08:09");
    }

    [Fact]
    public void Only_the_three_latest_backups_are_kept()
    {
        string config = Path.Combine(_temp, "claude_desktop_config.json");
        File.WriteAllText(config, "{}");

        for (int i = 0; i < 5; i++)
        {
            (int exit, string output) = RunLib($"Set-ClaudeDesktopMcpEntry -Path '{config}' -ServerExe 'C:\\s\\b.exe' | Out-Null; Start-Sleep -Milliseconds 30");
            exit.Should().Be(0, output);
        }

        Directory.GetFiles(_temp, "claude_desktop_config.json.bak-*").Should().HaveCount(3);
    }

    [Fact]
    public void Install_refuses_roots_with_the_wrong_leaf_name()
    {
        string package = BuildFakePackage();

        (int wrongData, _) = RunScript(Path.Combine(package, "install.ps1"), $"-AddinsRoot '{Path.Combine(_temp, "Addins")}' -DataRoot '{Path.Combine(_temp, "data")}' -NoClaudeCode -NoClaudeDesktop -SkipProcessCheck -Years 2027");
        (int wrongAddins, _) = RunScript(Path.Combine(package, "uninstall.ps1"), $"-AddinsRoot '{Path.Combine(_temp, "other")}' -DataRoot '{Path.Combine(_temp, "data", "BIMproxy")}' -NoClaudeCode -NoClaudeDesktop -SkipProcessCheck");

        wrongData.Should().Be(1);
        wrongAddins.Should().Be(1);
        Directory.Exists(Path.Combine(_temp, "data")).Should().BeFalse();
    }

    [Fact]
    public void A_foreign_manifest_and_an_unrelated_bimproxy_folder_are_left_alone()
    {
        string package = BuildFakePackage();
        string year = Path.Combine(_temp, "Addins", "2027");
        Directory.CreateDirectory(Path.Combine(year, "BIMproxy"));
        File.WriteAllText(Path.Combine(year, "BIMproxy.addin"), "<RevitAddIns>other</RevitAddIns>");
        File.WriteAllText(Path.Combine(year, "BIMproxy", "mine.txt"), "x");
        string common = $"-AddinsRoot '{Path.Combine(_temp, "Addins")}' -DataRoot '{Path.Combine(_temp, "data", "BIMproxy")}' -NoClaudeCode -NoClaudeDesktop -SkipProcessCheck";

        (int exit, string output) = RunScript(Path.Combine(package, "uninstall.ps1"), common);

        exit.Should().Be(0, output);
        File.ReadAllText(Path.Combine(year, "BIMproxy.addin")).Should().Be("<RevitAddIns>other</RevitAddIns>");
        File.Exists(Path.Combine(year, "BIMproxy", "mine.txt")).Should().BeTrue();

        (int installExit, string installOutput) = RunScript(Path.Combine(package, "install.ps1"), common + " -Years 2027");

        installExit.Should().Be(0, installOutput);
        File.ReadAllText(Path.Combine(year, "BIMproxy.addin")).Should().Be("<RevitAddIns>other</RevitAddIns>");
    }

    // Test-build AppId of packaging/BIMproxy.iss (/DTestBuild): never the id of a real install.
    // Each test instance compiles its own setup with its own AppId: a parallel or interrupted run never shares the key.
    private readonly string _testAppGuid = Guid.NewGuid().ToString().ToUpperInvariant();

    private string TestUninstallKey => @"Software\Microsoft\Windows\CurrentVersion\Uninstall\{" + _testAppGuid + "}_is1";

    [Fact]
    public void Setup_exe_installs_and_uninstalls_inside_a_test_root_and_removes_its_registry_entry()
    {
        string? iscc = FindIscc();
        Assert.SkipUnless(iscc is not null, "Inno Setup (ISCC.exe) is not installed.");
        string setup = CompileTestSetup(iscc!);
        // A key left by an earlier interrupted run (or an uninstaller still finishing) must not decide this test.
        Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(TestUninstallKey, throwOnMissingSubKey: false);
        string root = Path.Combine(_temp, "root");
        Directory.CreateDirectory(Path.Combine(root, "Addins", "2027"));
        string config = Path.Combine(root, "claude_desktop_config.json");
        File.WriteAllText(config, """{ "mcpServers": { "other": { "command": "o" } } }""");
        try
        {
            (int exit, string output) = RunProcess(setup, $"/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /UPDATENOTICE=on /BIMPROXYTESTROOT=\"{root}\"");

            exit.Should().Be(0, output);
            BIMproxy.Core.Updates.UpdateNoticeState.Load(Path.Combine(root, "BIMproxy", "updates.json")).Notify.Should().BeTrue("/UPDATENOTICE=on reaches install.ps1");
            File.Exists(Path.Combine(root, "Addins", "2027", "BIMproxy.addin")).Should().BeTrue();
            File.Exists(Path.Combine(root, "Addins", "2027", "BIMproxy", "BIMproxy.Revit.Loader.dll")).Should().BeTrue();
            File.Exists(Path.Combine(root, "BIMproxy", "server", "BIMproxy.Server.exe")).Should().BeTrue();
            File.Exists(Path.Combine(root, "BIMproxy", "setup", "uninstall.ps1")).Should().BeTrue();
            File.Exists(Path.Combine(root, "BIMproxy", "setup", "install-lib.ps1")).Should().BeTrue();
            File.Exists(Path.Combine(root, "BIMproxy", "setup", "unins000.exe")).Should().BeTrue();
            File.ReadAllText(config).Should().Contain("bimproxy").And.Contain("other");
            UninstallKeyExists().Should().BeTrue("Inno writes an uninstall entry even in test mode");
            using (var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(TestUninstallKey))
            {
                // "Uninstall" in Windows opens the single uninstaller window, without Inno's extra confirmation box.
                key!.GetValue("UninstallString").Should().BeOfType<string>().Which.Should().EndWith("\" /VERYSILENT /BIMPROXYUI");
                key.GetValue("Publisher").Should().Be("BIMproxy");
            }

            RunProcess(Path.Combine(root, "BIMproxy", "setup", "unins000.exe"), $"/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /BIMPROXYTESTROOT=\"{root}\"");
            WaitUntil(() => !Directory.Exists(Path.Combine(root, "BIMproxy", "setup")));

            Directory.Exists(Path.Combine(root, "BIMproxy", "setup")).Should().BeFalse();
            Directory.Exists(Path.Combine(root, "BIMproxy", "server")).Should().BeFalse();
            Directory.Exists(Path.Combine(root, "Addins", "2027", "BIMproxy")).Should().BeFalse();
            File.Exists(Path.Combine(root, "Addins", "2027", "BIMproxy.addin")).Should().BeFalse();
            File.ReadAllText(config).Should().NotContain("bimproxy").And.Contain("other");
            WaitUntil(() => !UninstallKeyExists());
            UninstallKeyExists().Should().BeFalse("the uninstaller removes the registry entry");
        }
        finally
        {
            Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(TestUninstallKey, throwOnMissingSubKey: false);
        }
    }

    [Fact]
    public void Setup_exe_aborts_and_leaves_nothing_when_no_supported_revit_is_found()
    {
        string? iscc = FindIscc();
        Assert.SkipUnless(iscc is not null, "Inno Setup (ISCC.exe) is not installed.");
        string setup = CompileTestSetup(iscc!);
        // A key left by an earlier interrupted run (or an uninstaller still finishing) must not decide this test.
        Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(TestUninstallKey, throwOnMissingSubKey: false);
        string root = Path.Combine(_temp, "root");
        Directory.CreateDirectory(root);
        try
        {
            (int exit, _) = RunProcess(setup, $"/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /BIMPROXYTESTROOT=\"{root}\"");

            string listing = string.Join(" | ", Directory.GetFileSystemEntries(root, "*", SearchOption.AllDirectories));
            exit.Should().NotBe(0, listing);
            Directory.Exists(Path.Combine(root, "BIMproxy", "server")).Should().BeFalse();
            File.Exists(Path.Combine(root, "BIMproxy", "setup", "unins000.exe")).Should().BeFalse();
            UninstallKeyExists().Should().BeFalse();
        }
        finally
        {
            Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(TestUninstallKey, throwOnMissingSubKey: false);
        }
    }

    [Fact]
    public void A_failure_in_the_middle_of_an_install_rolls_everything_back()
    {
        string package = BuildFakePackage();
        string addins = Path.Combine(_temp, "Addins");
        string data = Path.Combine(_temp, "data", "BIMproxy");
        string config = Path.Combine(_temp, "claude_desktop_config.json");
        File.WriteAllText(config, """{ "mcpServers": { "other": { "command": "o" } } }""");

        // A previous Revit 2027 install whose loader is locked: Revit 2026 (first) succeeds, 2027 (second) fails.
        string oldFolder = Path.Combine(addins, "2027", "BIMproxy");
        Directory.CreateDirectory(oldFolder);
        string oldLoader = Path.Combine(oldFolder, "BIMproxy.Revit.Loader.dll");
        File.WriteAllText(oldLoader, "old version");
        int exit;
        string output;
        using (new FileStream(oldLoader, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            (exit, output) = RunScript(Path.Combine(package, "install.ps1"), $"-AddinsRoot '{addins}' -DataRoot '{data}' -NoClaudeCode -SkipProcessCheck -ClaudeConfigPaths '{config}' -Years 2026,2027");
        }

        exit.Should().Be(1, output);
        Directory.Exists(Path.Combine(addins, "2026", "BIMproxy")).Should().BeFalse("the first year is rolled back");
        File.Exists(Path.Combine(addins, "2026", "BIMproxy.addin")).Should().BeFalse();
        File.ReadAllText(oldLoader).Should().Be("old version", "the previous install stays");
        Directory.Exists(Path.Combine(data, "server")).Should().BeFalse();
        File.ReadAllText(config).Should().NotContain("bimproxy");
        Directory.GetDirectories(Path.Combine(addins, "2027")).Should().ContainSingle();
    }

    // A fake %LOCALAPPDATA% with a packaged Claude Desktop that holds private copies. Never the real one.
    private string BuildFakePackagedClaude(out string privateServer, out string privateAddin)
    {
        string localAppData = Path.Combine(_temp, "fakelocal");
        string package = Path.Combine(localAppData, "Packages", "Claude_test123");
        privateServer = Path.Combine(package, "LocalCache", "Local", "BIMproxy", "server");
        Directory.CreateDirectory(privateServer);
        File.WriteAllText(Path.Combine(privateServer, "BIMproxy.Server.exe"), "old private server");
        File.WriteAllText(Path.Combine(package, "LocalCache", "Local", "BIMproxy", "settings.json"), "{}");
        privateAddin = Path.Combine(package, "LocalCache", "Roaming", "Autodesk", "Revit", "Addins", "2027", "BIMproxy");
        Directory.CreateDirectory(privateAddin);
        File.WriteAllText(Path.Combine(privateAddin, "BIMproxy.Revit.Loader.dll"), "old private addin");
        File.WriteAllText(Path.Combine(privateAddin + ".addin"), "<RevitAddIns/>");
        return localAppData;
    }

    [Fact]
    public void Install_renames_private_copies_of_a_packaged_claude_desktop_and_keeps_other_private_files()
    {
        string package = BuildFakePackage();
        string localAppData = BuildFakePackagedClaude(out string privateServer, out string privateAddin);
        string common = $"-AddinsRoot '{Path.Combine(_temp, "Addins")}' -DataRoot '{Path.Combine(_temp, "data", "BIMproxy")}' -NoClaudeCode -NoClaudeDesktop -SkipProcessCheck -LocalAppData '{localAppData}'";

        (int exit, string output) = RunScript(Path.Combine(package, "install.ps1"), common + " -Years 2027");

        exit.Should().Be(0, output);
        Directory.Exists(privateServer).Should().BeFalse();
        Directory.GetDirectories(Path.GetDirectoryName(privateServer)!, "server.shadowed-*").Should().ContainSingle();
        Directory.Exists(privateAddin).Should().BeFalse();
        Directory.GetDirectories(Path.GetDirectoryName(privateAddin)!, "BIMproxy.shadowed-*").Should().ContainSingle();
        File.Exists(privateAddin + ".addin").Should().BeFalse();
        File.Exists(Path.Combine(Path.GetDirectoryName(privateServer)!, "settings.json")).Should().BeTrue("other private files are left alone");
        output.Should().Contain("private settings.json");
        File.Exists(Path.Combine(_temp, "data", "BIMproxy", "server", "BIMproxy.Server.exe")).Should().BeTrue();
    }

    [Fact]
    public void A_failed_install_puts_the_private_copies_back()
    {
        string package = BuildFakePackage();
        string localAppData = BuildFakePackagedClaude(out string privateServer, out _);
        string addins = Path.Combine(_temp, "Addins");
        string oldFolder = Path.Combine(addins, "2027", "BIMproxy");
        Directory.CreateDirectory(oldFolder);
        string oldLoader = Path.Combine(oldFolder, "BIMproxy.Revit.Loader.dll");
        File.WriteAllText(oldLoader, "old version");
        int exit;
        string output;
        using (new FileStream(oldLoader, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            (exit, output) = RunScript(Path.Combine(package, "install.ps1"), $"-AddinsRoot '{addins}' -DataRoot '{Path.Combine(_temp, "data", "BIMproxy")}' -NoClaudeCode -NoClaudeDesktop -SkipProcessCheck -LocalAppData '{localAppData}' -Years 2026,2027");
        }

        exit.Should().Be(1, output);
        File.ReadAllText(Path.Combine(privateServer, "BIMproxy.Server.exe")).Should().Be("old private server");
        Directory.GetDirectories(Path.GetDirectoryName(privateServer)!, "*.shadowed-*").Should().BeEmpty();
    }

    [Fact]
    public void Uninstall_renames_private_copies_too()
    {
        string package = BuildFakePackage();
        string localAppData = BuildFakePackagedClaude(out string privateServer, out string privateAddin);

        (int exit, string output) = RunScript(Path.Combine(package, "uninstall.ps1"), $"-AddinsRoot '{Path.Combine(_temp, "Addins")}' -DataRoot '{Path.Combine(_temp, "data", "BIMproxy")}' -NoClaudeCode -NoClaudeDesktop -SkipProcessCheck -LocalAppData '{localAppData}'");

        exit.Should().Be(0, output);
        Directory.Exists(privateServer).Should().BeFalse();
        Directory.Exists(privateAddin).Should().BeFalse();
        Directory.GetDirectories(Path.GetDirectoryName(privateServer)!, "server.shadowed-*").Should().ContainSingle("renamed, never deleted");
    }

    [Fact]
    public void Install_and_uninstall_refuse_inside_a_package_container_and_change_nothing()
    {
        string package = BuildFakePackage();
        string localAppData = BuildFakePackagedClaude(out string privateServer, out _);
        string data = Path.Combine(_temp, "data", "BIMproxy");
        string common = $"-AddinsRoot '{Path.Combine(_temp, "Addins")}' -DataRoot '{data}' -NoClaudeCode -NoClaudeDesktop -SkipProcessCheck -LocalAppData '{localAppData}' -SimulatePackaged";

        (int installExit, string installOutput) = RunScript(Path.Combine(package, "install.ps1"), common + " -Years 2027");
        (int uninstallExit, _) = RunScript(Path.Combine(package, "uninstall.ps1"), common);

        installExit.Should().Be(4, installOutput);
        installOutput.Should().Contain("packaged app");
        uninstallExit.Should().Be(4);
        Directory.Exists(Path.Combine(data, "server")).Should().BeFalse();
        File.Exists(Path.Combine(privateServer, "BIMproxy.Server.exe")).Should().BeTrue();
    }

    [Fact]
    public void Container_detection_is_false_in_a_normal_process_and_package_roots_come_from_the_given_folder()
    {
        string localAppData = BuildFakePackagedClaude(out _, out _);
        Directory.CreateDirectory(Path.Combine(localAppData, "Packages", "Other_abc"));

        (int exit, string output) = RunLib($"Write-Output (Test-InPackageContainer); Write-Output @(Get-ClaudePackageRoots -LocalAppData '{localAppData}').Count");

        exit.Should().Be(0, output);
        string[] lines = output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        lines.Should().Equal("False", "1");
    }

    [Fact]
    public void Only_a_package_that_turns_off_file_and_registry_write_virtualization_installs_for_real()
    {
        const string d6 = "xmlns:desktop6=\"http://schemas.microsoft.com/appx/manifest/desktop/windows10/6\"";
        string store = Path.Combine(_temp, "store.xml");
        string claude = Path.Combine(_temp, "claude.xml");
        string registryOnly = Path.Combine(_temp, "registry-only.xml");
        File.WriteAllText(store, $"<Package {d6}><Properties><desktop6:FileSystemWriteVirtualization>disabled</desktop6:FileSystemWriteVirtualization><desktop6:RegistryWriteVirtualization>disabled</desktop6:RegistryWriteVirtualization></Properties></Package>");
        File.WriteAllText(claude, "<Package xmlns:v=\"http://schemas.microsoft.com/appx/manifest/virtualization/windows10\"><Properties><v:FileSystemWriteVirtualization><v:ExcludedDirectories /></v:FileSystemWriteVirtualization></Properties></Package>");
        File.WriteAllText(registryOnly, $"<Package {d6}><Properties><desktop6:RegistryWriteVirtualization>disabled</desktop6:RegistryWriteVirtualization></Properties></Package>");

        (int exit, string output) = RunLib(
            $"foreach ($f in '{store}', '{claude}', '{registryOnly}') {{ Write-Output (Test-ManifestVirtualizesWrites -ManifestXml ([IO.File]::ReadAllText($f))) }}; " +
            "Write-Output (Test-ManifestVirtualizesWrites -ManifestXml '<oops')");

        exit.Should().Be(0, output);
        string[] lines = output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        lines.Should().Equal("False", "True", "True", "True");
    }

    [Fact]
    public void Install_exits_5_and_keeps_the_add_in_when_no_ai_client_could_be_configured()
    {
        string package = BuildFakePackage();
        string addins = Path.Combine(_temp, "Addins");
        string data = Path.Combine(_temp, "data", "BIMproxy");
        string config = Path.Combine(_temp, "claude_desktop_config.json");
        File.WriteAllText(config, "{ this is not json");

        (int exit, string output) = RunScript(Path.Combine(package, "install.ps1"), $"-AddinsRoot '{addins}' -DataRoot '{data}' -NoClaudeCode -SkipProcessCheck -ClaudeConfigPaths '{config}' -Years 2027");

        exit.Should().Be(5, output);
        output.Should().Contain("no AI assistant was found").And.Contain("install.log");
        output.Should().NotContain("Next steps");
        File.Exists(Path.Combine(addins, "2027", "BIMproxy", "BIMproxy.Revit.Loader.dll")).Should().BeTrue("the add-in is installed and works");
        File.Exists(Path.Combine(data, "server", "BIMproxy.Server.exe")).Should().BeTrue();
        File.ReadAllText(config).Should().Be("{ this is not json", "an invalid config is never changed");
        Directory.GetDirectories(Path.Combine(addins, "2027")).Should().ContainSingle("no .old folder is left");
        Directory.Exists(data + Path.DirectorySeparatorChar + "server.old").Should().BeFalse();
    }

    [Fact]
    public void Install_exits_0_and_ends_with_a_first_question_and_a_troubleshooting_line_when_a_client_is_configured()
    {
        string package = BuildFakePackage();
        string config = Path.Combine(_temp, "claude_desktop_config.json");
        File.WriteAllText(config, "{}");

        (int exit, string output) = RunScript(Path.Combine(package, "install.ps1"), $"-AddinsRoot '{Path.Combine(_temp, "Addins")}' -DataRoot '{Path.Combine(_temp, "data", "BIMproxy")}' -NoClaudeCode -SkipProcessCheck -ClaudeConfigPaths '{config}' -Years 2027");

        exit.Should().Be(0, output);
        output.Should().Contain("In your AI assistant, ask: \"List the levels of my model\"")
            .And.Contain("Dans votre assistant IA, demandez : \"Liste les niveaux de ma maquette\"")
            .And.Contain("Nothing happens?").And.Contain("install.log");
    }

    [Fact]
    public void Install_exits_6_and_changes_nothing_when_Smart_App_Control_is_on()
    {
        string package = BuildFakePackage();
        string addins = Path.Combine(_temp, "Addins");
        string data = Path.Combine(_temp, "data", "BIMproxy");
        string config = Path.Combine(_temp, "claude_desktop_config.json");
        File.WriteAllText(config, "{}");

        (int exit, string output) = RunScript(Path.Combine(package, "install.ps1"), $"-AddinsRoot '{addins}' -DataRoot '{data}' -NoClaudeCode -SkipProcessCheck -ClaudeConfigPaths '{config}' -Years 2027 -SmartAppControlState on");

        exit.Should().Be(6, output);
        output.Should().Contain("Smart App Control is on").And.Contain("not code-signed yet").And.Contain("Nothing was changed")
            .And.Contain("Smart App Control est active").And.Contain("Rien n'a ete modifie")
            .And.Contain("lowers a Windows protection").And.Contain("abaisse une protection");
        output.Should().NotContain("Next steps");
        Directory.Exists(addins).Should().BeFalse("nothing is installed");
        Directory.Exists(Path.Combine(data, "server")).Should().BeFalse();
        File.ReadAllText(config).Should().Be("{}", "the AI client configuration is untouched");
    }

    [Fact]
    public void Install_goes_on_with_a_note_when_Smart_App_Control_is_in_evaluation()
    {
        string package = BuildFakePackage();
        string addins = Path.Combine(_temp, "Addins");
        string config = Path.Combine(_temp, "claude_desktop_config.json");
        File.WriteAllText(config, "{}");

        (int exit, string output) = RunScript(Path.Combine(package, "install.ps1"), $"-AddinsRoot '{addins}' -DataRoot '{Path.Combine(_temp, "data", "BIMproxy")}' -NoClaudeCode -SkipProcessCheck -ClaudeConfigPaths '{config}' -Years 2027 -SmartAppControlState evaluation");

        exit.Should().Be(0, output);
        output.Should().Contain("evaluation mode").And.Contain("mode evaluation").And.Contain("blocked until a signed version");
        File.Exists(Path.Combine(addins, "2027", "BIMproxy", "BIMproxy.Revit.Loader.dll")).Should().BeTrue();
    }

    [Theory]
    [InlineData("off")]
    [InlineData("absent")]
    public void Install_goes_on_silently_when_Smart_App_Control_is_off_or_unknown(string state)
    {
        string package = BuildFakePackage();
        string config = Path.Combine(_temp, "claude_desktop_config.json");
        File.WriteAllText(config, "{}");

        (int exit, string output) = RunScript(Path.Combine(package, "install.ps1"), $"-AddinsRoot '{Path.Combine(_temp, "Addins")}' -DataRoot '{Path.Combine(_temp, "data", "BIMproxy")}' -NoClaudeCode -SkipProcessCheck -ClaudeConfigPaths '{config}' -Years 2027 -SmartAppControlState {state}");

        exit.Should().Be(0, output);
        output.Should().NotContain("Smart App Control");
    }

    [Fact]
    public void Smart_App_Control_state_reads_the_registry_words_and_never_throws()
    {
        (int exit, string output) = RunLib("Write-Output (Get-SmartAppControlState -Override 'on'); Write-Output (Get-SmartAppControlState); Write-Output 'done'");

        exit.Should().Be(0, output);
        string[] lines = output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        lines[0].Should().Be("on");
        lines[1].Should().BeOneOf("on", "evaluation", "off", "absent");
        lines[2].Should().Be("done");
    }

    [Fact]
    public void An_unsigned_or_missing_script_is_never_taken_for_a_signed_release()
    {
        string script = Path.Combine(_temp, "unsigned.ps1");
        File.WriteAllText(script, "Write-Output 'x'");

        (int exit, string output) = RunLib($"Write-Output (Test-ScriptSigned -Path '{script}'); Write-Output (Test-ScriptSigned -Path '{script}.missing'); Write-Output (Test-ScriptSigned -Path '')");

        exit.Should().Be(0, output);
        output.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries).Should().Equal("False", "False", "False");
    }

    [Fact]
    public void Install_asked_for_no_client_at_all_is_not_an_error()
    {
        string package = BuildFakePackage();

        (int exit, string output) = RunScript(Path.Combine(package, "install.ps1"), $"-AddinsRoot '{Path.Combine(_temp, "Addins")}' -DataRoot '{Path.Combine(_temp, "data", "BIMproxy")}' -NoClaudeCode -NoClaudeDesktop -SkipProcessCheck -Years 2027");

        exit.Should().Be(0, output);
    }

    [Fact]
    public void A_cleanup_failure_after_a_good_install_is_a_note_not_a_rollback()
    {
        string target = Path.Combine(_temp, "swap", "server");
        string old = target + ".old";
        Directory.CreateDirectory(old);
        string locked = Path.Combine(old, "a.dll");
        File.WriteAllText(locked, "x");

        (int exit, string output) = RunLib($"$fs = [System.IO.File]::Open('{locked}', 'Open', 'Read', 'None'); try {{ Write-Output (Complete-FolderSwap -Target '{target}') }} finally {{ $fs.Dispose() }}; Write-Output (Complete-FolderSwap -Target '{target}')");

        exit.Should().Be(0, output);
        output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Should().Equal("False", "True");
        Directory.Exists(old).Should().BeFalse();
    }

    [Fact]
    public void Removing_the_entry_leaves_no_empty_mcp_servers_and_deletes_a_file_that_held_only_bimproxy()
    {
        string only = Path.Combine(_temp, "only.json");
        string other = Path.Combine(_temp, "other.json");
        string servers = Path.Combine(_temp, "servers.json");
        File.WriteAllText(only, """{ "mcpServers": { "bimproxy": { "command": "x" } } }""");
        File.WriteAllText(other, """{ "theme": "dark", "mcpServers": { "bimproxy": { "command": "x" } } }""");
        File.WriteAllText(servers, """{ "mcpServers": { "bimproxy": { "command": "x" }, "keep": { "command": "k" } } }""");

        (int exit, string output) = RunLib($"'{only}', '{other}', '{servers}' | ForEach-Object {{ Remove-ClaudeDesktopMcpEntry -Path $_ | Out-Null }}");

        exit.Should().Be(0, output);
        File.Exists(only).Should().BeFalse("the file only existed for BIMproxy");
        Directory.GetFiles(_temp, "only.json.bak-*").Should().ContainSingle("a backup is written before the file goes");
        using JsonDocument kept = JsonDocument.Parse(File.ReadAllBytes(other));
        kept.RootElement.GetProperty("theme").GetString().Should().Be("dark");
        kept.RootElement.TryGetProperty("mcpServers", out _).Should().BeFalse("no empty mcpServers is left behind");
        using JsonDocument two = JsonDocument.Parse(File.ReadAllBytes(servers));
        two.RootElement.GetProperty("mcpServers").GetProperty("keep").GetProperty("command").GetString().Should().Be("k");
        two.RootElement.GetProperty("mcpServers").TryGetProperty("bimproxy", out _).Should().BeFalse();
    }

    [Fact]
    public void Uninstall_with_remove_user_data_removes_packaged_copies_shadowed_copies_legacy_data_and_config_backups()
    {
        string package = BuildFakePackage();
        string localAppData = BuildFakePackagedClaude(out string privateServer, out string privateAddin);
        string packageRoot = Path.Combine(localAppData, "Packages", "Claude_test123");
        string privateData = Path.Combine(packageRoot, "LocalCache", "Local", "BIMproxy");
        string privateAddinYear = Path.GetDirectoryName(privateAddin)!;
        string legacyName = "BIM" + "node";
        string privateLegacy = Path.Combine(packageRoot, "LocalCache", "Local", legacyName);
        Directory.CreateDirectory(privateLegacy);
        File.WriteAllText(Path.Combine(privateLegacy, "settings.json"), "{}");
        string dataParent = Path.Combine(_temp, "data");
        string data = Path.Combine(dataParent, "BIMproxy");
        Directory.CreateDirectory(Path.Combine(data, "audit"));
        File.WriteAllText(Path.Combine(data, "audit", "audit.db"), "x");
        string legacy = Path.Combine(dataParent, legacyName);
        Directory.CreateDirectory(legacy);
        File.WriteAllText(Path.Combine(legacy, "settings.json"), "{}");
        string unrelated = Path.Combine(dataParent, "SomethingElse");
        Directory.CreateDirectory(unrelated);
        string config = Path.Combine(_temp, "claude", "claude_desktop_config.json");
        Directory.CreateDirectory(Path.GetDirectoryName(config)!);
        File.WriteAllText(config, """{ "mcpServers": { "bimproxy": { "command": "x" } } }""");
        File.WriteAllText(config + ".bak-20260101-000000-000", "{}");
        File.WriteAllText(config + ".bak-20260102-000000-000", "{}");
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(config)!, "other.json"), "{}");

        // First an install-style rename of the private copies, then the uninstall that deletes the data.
        (int exit, string output) = RunScript(Path.Combine(package, "uninstall.ps1"), $"-AddinsRoot '{Path.Combine(_temp, "Addins")}' -DataRoot '{data}' -NoClaudeCode -SkipProcessCheck -ClaudeConfigPaths '{config}' -LocalAppData '{localAppData}' -RemoveUserData");

        exit.Should().Be(0, output);
        Directory.Exists(data).Should().BeFalse();
        Directory.Exists(legacy).Should().BeFalse("the data of the former product name goes too");
        Directory.Exists(unrelated).Should().BeTrue("only BIMproxy data is removed");
        Directory.Exists(privateData).Should().BeFalse("the private data folder, with its *.shadowed-* copies, goes");
        Directory.Exists(privateLegacy).Should().BeFalse();
        Directory.GetFileSystemEntries(privateAddinYear, "BIMproxy*").Should().BeEmpty();
        File.Exists(config).Should().BeFalse("the file only held the BIMproxy entry");
        Directory.GetFiles(Path.GetDirectoryName(config)!, "*.bak-*").Should().BeEmpty();
        File.Exists(Path.Combine(Path.GetDirectoryName(config)!, "other.json")).Should().BeTrue();
        _ = privateServer;
    }

    [Fact]
    public void Remove_user_data_keeps_a_foreign_folder_that_only_shares_the_legacy_name_or_a_prefix()
    {
        string legacyName = "BIM" + "node";
        string packageRoot = Path.Combine(_temp, "fakelocal", "Packages", "Claude_test123");
        string yearFolder = Path.Combine(packageRoot, "LocalCache", "Roaming", "Autodesk", "Revit", "Addins", "2027");
        string privateLocal = Path.Combine(packageRoot, "LocalCache", "Local");
        string foreignPrivate = Path.Combine(privateLocal, legacyName);
        string foreignAddin = Path.Combine(yearFolder, legacyName);
        string foreignAddinManifest = Path.Combine(yearFolder, legacyName + ".addin");
        string prefixFolder = Path.Combine(yearFolder, "BIMproxy-Tools");
        string ourAddin = Path.Combine(yearFolder, "BIMproxy");
        string ourShadowed = Path.Combine(yearFolder, "BIMproxy.addin.shadowed-20260101-000000");
        string dataParent = Path.Combine(_temp, "data");
        string data = Path.Combine(dataParent, "BIMproxy");
        string foreignData = Path.Combine(dataParent, legacyName);
        foreach (string folder in new[] { foreignPrivate, foreignAddin, prefixFolder, ourAddin, data, foreignData })
        {
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "notes.txt"), "someone else's file");
        }

        File.WriteAllText(foreignAddinManifest, "<RevitAddIns><AddIn><Assembly>Other.dll</Assembly></AddIn></RevitAddIns>");
        File.WriteAllText(ourShadowed, "<RevitAddIns/>");
        File.WriteAllText(Path.Combine(ourAddin, "BIMproxy.Revit.Loader.dll"), "x");

        (int exit, string output) = RunLib($"Remove-PackagedBimproxyData -PackageRoots @('{packageRoot}') -DataRoot '{data}' | Out-Null");

        exit.Should().Be(0, output);
        Directory.Exists(foreignPrivate).Should().BeTrue("no mark of the old product in it");
        Directory.Exists(foreignAddin).Should().BeTrue();
        File.Exists(foreignAddinManifest).Should().BeTrue("the manifest names another assembly");
        Directory.Exists(prefixFolder).Should().BeTrue("BIMproxy-Tools is not one of our names");
        Directory.Exists(foreignData).Should().BeTrue("a data folder without settings.json, audit or loader is not ours");
        Directory.Exists(ourAddin).Should().BeFalse();
        File.Exists(ourShadowed).Should().BeFalse("shadowed copies of our own names go");
    }

    [Fact]
    public void Remove_user_data_removes_a_legacy_folder_that_holds_the_old_loader_or_the_audit_layout()
    {
        string legacyName = "BIM" + "node";
        string packageRoot = Path.Combine(_temp, "fakelocal", "Packages", "Claude_test123");
        string yearFolder = Path.Combine(packageRoot, "LocalCache", "Roaming", "Autodesk", "Revit", "Addins", "2027");
        string legacyAddin = Path.Combine(yearFolder, legacyName);
        string legacyManifest = Path.Combine(yearFolder, legacyName + ".addin");
        string dataParent = Path.Combine(_temp, "data");
        string data = Path.Combine(dataParent, "BIMproxy");
        string legacyData = Path.Combine(dataParent, legacyName);
        Directory.CreateDirectory(legacyAddin);
        Directory.CreateDirectory(Path.Combine(legacyData, "audit"));
        Directory.CreateDirectory(data);
        File.WriteAllText(Path.Combine(legacyAddin, legacyName + ".Revit.Loader.dll"), "x");
        File.WriteAllText(legacyManifest, "<RevitAddIns><AddIn><Assembly>" + legacyName + ".Revit.Loader.dll</Assembly></AddIn></RevitAddIns>");

        (int exit, string output) = RunLib($"Remove-PackagedBimproxyData -PackageRoots @('{packageRoot}') -DataRoot '{data}' | Out-Null");

        exit.Should().Be(0, output);
        Directory.Exists(legacyAddin).Should().BeFalse();
        File.Exists(legacyManifest).Should().BeFalse();
        Directory.Exists(legacyData).Should().BeFalse();
    }

    [Fact]
    public void The_window_waits_for_a_key_only_when_it_would_close_at_once()
    {
        string ok = "-ConsoleProcessCount 1 -ConsoleVisible $true -OutputRedirected $false -InputRedirected $false -CommandLineArgs @('powershell.exe','-Command','x')";

        (int exit, string output) = RunLib(string.Join(
            "; ",
            $"Write-Output (Test-ShouldPauseOnExit {ok})",
            $"Write-Output (Test-ShouldPauseOnExit {ok} -NoPause)",
            $"Write-Output (Test-ShouldPauseOnExit {ok.Replace("-ConsoleProcessCount 1", "-ConsoleProcessCount 2", StringComparison.Ordinal)})",
            $"Write-Output (Test-ShouldPauseOnExit {ok.Replace("-ConsoleVisible $true", "-ConsoleVisible $false", StringComparison.Ordinal)})",
            $"Write-Output (Test-ShouldPauseOnExit {ok.Replace("-OutputRedirected $false", "-OutputRedirected $true", StringComparison.Ordinal)})",
            $"Write-Output (Test-ShouldPauseOnExit {ok.Replace("'-Command',", string.Empty, StringComparison.Ordinal)})",
            "Invoke-ExitPause; Write-Output returned"));

        exit.Should().Be(0, output);
        output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Should().Equal("True", "False", "False", "False", "False", "False", "returned");
    }

    private bool UninstallKeyExists()
    {
        using Microsoft.Win32.RegistryKey? key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(TestUninstallKey);
        return key is not null;
    }

    private static void WaitUntil(Func<bool> condition)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(60);
        while (!condition() && DateTime.UtcNow < deadline)
        {
            System.Threading.Thread.Sleep(250);
        }
    }

    private static string? FindIscc()
    {
        string?[] candidates =
        [
            Environment.GetEnvironmentVariable("BIMPROXY_ISCC"),
            Path.Combine(Environment.GetEnvironmentVariable("LOCALAPPDATA") ?? string.Empty, "Programs", "Inno Setup 6", "ISCC.exe"),
            Path.Combine(Environment.GetEnvironmentVariable("ProgramFiles(x86)") ?? string.Empty, "Inno Setup 6", "ISCC.exe"),
            Path.Combine(Environment.GetEnvironmentVariable("ProgramFiles") ?? string.Empty, "Inno Setup 6", "ISCC.exe"),
        ];
        return candidates.FirstOrDefault(c => !string.IsNullOrEmpty(c) && File.Exists(c));
    }

    // Compiles packaging/BIMproxy.iss as a test build over the small fake package and returns the setup path.
    private string CompileTestSetup(string iscc)
    {
        string package = BuildFakePackage();
        File.Copy(Path.Combine(Root, "LICENSE"), Path.Combine(package, "LICENSE"));
        File.Copy(Path.Combine(Root, "NOTICE"), Path.Combine(package, "NOTICE"));
        string output = Path.Combine(_temp, "setup-out");
        string zip = Path.Combine(_temp, "payload.zip");
        System.IO.Compression.ZipFile.CreateFromDirectory(package, zip);
        (int exit, string log) = RunProcess(iscc, $"/Qp /DTestBuild /DTestAppGuid={_testAppGuid} /DAppVersion=0.0.1-test /DNumericVersion=0.0.1.0 /DPayloadDir=\"{package}\" /DPayloadZip=\"{zip}\" /DOutputDir=\"{output}\" \"{Path.Combine(Root, "packaging", "BIMproxy.iss")}\"");
        exit.Should().Be(0, log);
        return Path.Combine(output, "BIMproxy-test-setup.exe");
    }

    private static (int ExitCode, string Output) RunProcess(string exe, string arguments)
    {
        ProcessStartInfo info = new(exe, arguments)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using Process process = Process.Start(info) ?? throw new InvalidOperationException("Cannot start " + exe);
        string output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, output);
    }

    [Fact]
    public void Install_removes_the_internet_mark_from_the_installed_files()
    {
        string package = BuildFakePackage();
        string addins = Path.Combine(_temp, "Addins");
        string data = Path.Combine(_temp, "data", "BIMproxy");
        string[] marked =
        [
            Path.Combine(package, "server", "BIMproxy.Server.exe"),
            Path.Combine(package, "revit", "2027", "BIMproxy.Revit.Loader.dll"),
            Path.Combine(package, "revit", "BIMproxy.addin"),
        ];
        (int markExit, string markOutput) = RunLib(string.Join("\r\n", marked.Select(f => $"Set-Content -LiteralPath '{f}' -Stream 'Zone.Identifier' -Value '[ZoneTransfer]','ZoneId=3'")));
        markExit.Should().Be(0, markOutput);

        (int exit, string output) = RunScript(Path.Combine(package, "install.ps1"), $"-AddinsRoot '{addins}' -DataRoot '{data}' -NoClaudeCode -NoClaudeDesktop -SkipProcessCheck -Years 2027");

        exit.Should().Be(0, output);
        output.Should().Contain("Removed the Internet mark from 3 files");
        string[] installed =
        [
            Path.Combine(data, "server", "BIMproxy.Server.exe"),
            Path.Combine(addins, "2027", "BIMproxy", "BIMproxy.Revit.Loader.dll"),
            Path.Combine(addins, "2027", "BIMproxy.addin"),
        ];
        (int checkExit, string checkOutput) = RunLib(string.Join("\r\n", installed.Select(f => $"if (Get-Item -LiteralPath '{f}' -Stream 'Zone.Identifier' -ErrorAction SilentlyContinue) {{ Write-Output 'MARKED {f}' }}")));
        checkExit.Should().Be(0, checkOutput);
        checkOutput.Should().NotContain("MARKED");
    }

    [Fact]
    public void Get_checks_the_hash_extracts_and_installs_then_deletes_its_temp_folder()
    {
        string release = BuildFakeRelease("9.9.9", tamper: false);
        string addins = Path.Combine(_temp, "Addins");
        string data = Path.Combine(_temp, "data", "BIMproxy");
        int tempBefore = GetTempFolders().Length;

        (int exit, string output) = RunScript(Path.Combine(Root, "packaging", "get.ps1"), $"-Version 9.9.9 -BaseUrl '{release}' -Client none -InstallArguments '{SandboxInstallArguments(addins, data)}'");

        exit.Should().Be(0, output);
        output.Should().Contain("SHA-256 checked").And.Contain("BIMproxy is installed");
        File.Exists(Path.Combine(addins, "2027", "BIMproxy", "BIMproxy.Revit.Loader.dll")).Should().BeTrue();
        File.Exists(Path.Combine(data, "server", "BIMproxy.Server.exe")).Should().BeTrue();
        File.Exists(Path.Combine(data, "updates.json")).Should().BeFalse("the update notice stays off unless asked");
        GetTempFolders().Length.Should().Be(tempBefore, "the temp folder is deleted");
    }

    [Fact]
    public void Get_stops_with_exit_7_and_installs_nothing_when_the_hash_differs()
    {
        string release = BuildFakeRelease("9.9.9", tamper: true);
        string addins = Path.Combine(_temp, "Addins");
        string data = Path.Combine(_temp, "data", "BIMproxy");
        int tempBefore = GetTempFolders().Length;

        (int exit, string output) = RunScript(Path.Combine(Root, "packaging", "get.ps1"), $"-Version 9.9.9 -BaseUrl '{release}' -Client none -InstallArguments '{SandboxInstallArguments(addins, data)}'");

        exit.Should().Be(7, output);
        output.Should().Contain("does not match its published SHA-256").And.Contain("Nothing was installed");
        Directory.Exists(addins).Should().BeFalse();
        Directory.Exists(data).Should().BeFalse();
        GetTempFolders().Length.Should().Be(tempBefore, "the temp folder is deleted");
    }

    [Theory]
    [InlineData("-SimulatePackaged", 4)]
    [InlineData("-SmartAppControlState on", 6)]
    public void Get_refuses_like_install_before_downloading_anything(string switches, int expected)
    {
        (int exit, string output) = RunScript(Path.Combine(Root, "packaging", "get.ps1"), $"-Version 9.9.9 -BaseUrl '{Path.Combine(_temp, "missing")}' {switches}");

        exit.Should().Be(expected, output);
        output.Should().NotContain("Downloading");
        string install = File.ReadAllText(Path.Combine(Root, "packaging", "install.ps1"));
        string message = output.Trim();
        install.Should().Contain(message.Replace("'", "''", StringComparison.Ordinal), "get.ps1 says exactly what install.ps1 says");
    }

    [Fact]
    public void Get_run_as_a_script_block_returns_without_closing_the_window_and_sets_the_exit_code()
    {
        string get = Path.Combine(Root, "packaging", "get.ps1");
        string driver = Path.Combine(_temp, "iex-driver.ps1");
        File.WriteAllText(driver, $"& ([scriptblock]::Create((Get-Content -Raw -LiteralPath '{get}'))) -SimulatePackaged\r\nWrite-Output \"after: $LASTEXITCODE\"\r\nexit 0\r\n", new UTF8Encoding(false));

        (int exit, string output) = RunScript(driver, string.Empty);

        exit.Should().Be(0, output);
        output.Should().Contain("after: 4");
    }

    [Fact]
    public void Install_and_get_go_on_with_a_warning_when_asked_to_continue_with_Smart_App_Control_on()
    {
        string package = BuildFakePackage();
        string addins = Path.Combine(_temp, "Addins");
        string data = Path.Combine(_temp, "data", "BIMproxy");

        (int installExit, string installOutput) = RunScript(Path.Combine(package, "install.ps1"), $"-AddinsRoot '{addins}' -DataRoot '{data}' -NoClaudeCode -NoClaudeDesktop -SkipProcessCheck -Years 2027 -SmartAppControlState on -ContinueWithSmartAppControl");

        installExit.Should().Be(0, installOutput);
        installOutput.Should().Contain("Installing anyway, as asked").And.Contain("BIMproxy is installed");
        File.Exists(Path.Combine(data, "server", "BIMproxy.Server.exe")).Should().BeTrue();

        string release = BuildFakeRelease("9.9.9", tamper: false);
        string otherAddins = Path.Combine(_temp, "other", "Addins");
        string otherData = Path.Combine(_temp, "other", "BIMproxy");
        string sandbox = SandboxInstallArguments(otherAddins, otherData).Replace("-SmartAppControlState absent", "-SmartAppControlState on", StringComparison.Ordinal);

        (int getExit, string getOutput) = RunScript(Path.Combine(Root, "packaging", "get.ps1"), $"-Version 9.9.9 -BaseUrl '{release}' -Client none -SmartAppControlState on -ContinueWithSmartAppControl -InstallArguments '{sandbox}'");

        getExit.Should().Be(0, getOutput);
        getOutput.Should().Contain("Installing anyway, as asked").And.Contain("BIMproxy is installed");
        getOutput.Split("Installing anyway, as asked").Length.Should().Be(2, "the warning is shown once, by install.ps1");
        File.Exists(Path.Combine(otherData, "server", "BIMproxy.Server.exe")).Should().BeTrue();
    }

    private static string SandboxInstallArguments(string addins, string data) =>
        $"-AddinsRoot {addins} -DataRoot {data} -SkipProcessCheck -Years 2027 -SmartAppControlState absent -ClientConfigRoot {NoClientsRoot}";

    private static string[] GetTempFolders() => Directory.GetDirectories(Path.GetTempPath(), "bimproxy-get-*");

    private string BuildFakeRelease(string version, bool tamper)
    {
        string existing = Path.Combine(_temp, "package");
        string package = Directory.Exists(existing) ? existing : BuildFakePackage();
        string release = Path.Combine(_temp, "release");
        Directory.CreateDirectory(release);
        string zipName = $"bimproxy-{version}-win-x64.zip";
        string zip = Path.Combine(release, zipName);
        System.IO.Compression.ZipFile.CreateFromDirectory(package, zip);
        string hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(zip))).ToLowerInvariant();
        if (tamper)
        {
            hash = new string('0', 64);
        }

        File.WriteAllText(Path.Combine(release, "SHA256SUMS.txt"), $"{hash}  {zipName}\n", new UTF8Encoding(false));
        return release;
    }

    private string BuildFakePackage()
    {
        string package = Path.Combine(_temp, "package");
        Directory.CreateDirectory(Path.Combine(package, "server"));
        File.WriteAllText(Path.Combine(package, "server", "BIMproxy.Server.exe"), "fake");
        foreach (string year in new[] { "2026", "2027" })
        {
            Directory.CreateDirectory(Path.Combine(package, "revit", year));
            File.WriteAllText(Path.Combine(package, "revit", year, "BIMproxy.Revit.Loader.dll"), "fake " + year);
        }

        File.Copy(Path.Combine(Root, "packaging", "BIMproxy.addin"), Path.Combine(package, "revit", "BIMproxy.addin"));
        foreach (string name in new[] { "install.ps1", "uninstall.ps1", "install-lib.ps1" })
        {
            File.Copy(Path.Combine(Root, "packaging", name), Path.Combine(package, name));
        }

        return package;
    }

    private (int ExitCode, string Output) RunLib(string commands)
    {
        string driver = Path.Combine(_temp, "driver-" + Guid.NewGuid().ToString("N") + ".ps1");
        string lib = Path.Combine(Root, "packaging", "install-lib.ps1");
        File.WriteAllText(driver, $"Set-StrictMode -Version Latest\r\n$ErrorActionPreference = 'Stop'\r\ntry {{\r\n. '{lib}'\r\n{commands}\r\n}} catch {{ Write-Output $_.Exception.Message; exit 1 }}\r\n", new UTF8Encoding(false));
        return RunScript(driver, string.Empty);
    }

    private static (int ExitCode, string Output) RunScript(string script, string arguments)
    {
        string quoted = arguments.Replace('\'', '"');
        if ((string.Equals(Path.GetFileName(script), "install.ps1", StringComparison.OrdinalIgnoreCase) || string.Equals(Path.GetFileName(script), "get.ps1", StringComparison.OrdinalIgnoreCase))
            && !quoted.Contains("-SmartAppControlState", StringComparison.Ordinal))
        {
            // The real registry value of the machine running the tests must never decide a test.
            quoted += " -SmartAppControlState absent";
        }

        if ((string.Equals(Path.GetFileName(script), "install.ps1", StringComparison.OrdinalIgnoreCase) || string.Equals(Path.GetFileName(script), "uninstall.ps1", StringComparison.OrdinalIgnoreCase))
            && !quoted.Contains("-ClientConfigRoot", StringComparison.Ordinal))
        {
            // The AI clients of the machine running the tests (their real config files) must never be read or changed.
            quoted += $" -ClientConfigRoot \"{NoClientsRoot}\"";
        }

        ProcessStartInfo info = new("powershell.exe", $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"{script}\" {quoted}")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using Process process = Process.Start(info) ?? throw new InvalidOperationException("Cannot start powershell.exe.");
        string output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, output);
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
