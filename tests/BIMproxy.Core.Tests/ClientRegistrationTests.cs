// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace BIMproxy.Core.Tests;

/// <summary>
/// Tests of the AI client registration of install.ps1 / uninstall.ps1 (install-lib.ps1): one sandbox folder replaces the
/// user profile, %APPDATA% and CODEX_HOME (-ClientConfigRoot), the PATH is never searched, and no client command line is
/// ever run (Claude Code only through a fake command). The real configs of the user are never read or written.
/// </summary>
public sealed class ClientRegistrationTests : IDisposable
{
    private const string Exe = "C:\\s\\BIMproxy.Server.exe";
    private static readonly string Root = FindRoot();
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "bimproxy-clients-" + Guid.NewGuid().ToString("N"));

    public ClientRegistrationTests()
    {
        Directory.CreateDirectory(_temp);
    }

    private string Home => Path.Combine(_temp, "home");

    public void Dispose()
    {
        Directory.Delete(_temp, recursive: true);
    }

    // ---- JSON clients ----------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("claude-desktop")]
    [InlineData("antigravity")]
    [InlineData("vscode")]
    [InlineData("cursor")]
    [InlineData("gemini")]
    public void A_json_client_keeps_the_other_entries_backs_up_and_is_idempotent(string id)
    {
        string path = ConfigPath(id);
        string key = KeyOf(id);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "{ \"theme\": \"dark\", \"" + key + "\": { \"other\": { \"command\": \"o.exe\", \"args\": [\"--x\"], \"env\": { \"K\": \"V\" } } } }");

        (string status, string output) = Register(id);

        status.Should().Be("registered", output);
        using (JsonDocument merged = JsonDocument.Parse(File.ReadAllBytes(path)))
        {
            merged.RootElement.GetProperty("theme").GetString().Should().Be("dark");
            JsonElement servers = merged.RootElement.GetProperty(key);
            servers.GetProperty("other").GetProperty("env").GetProperty("K").GetString().Should().Be("V");
            servers.GetProperty("other").GetProperty("args")[0].GetString().Should().Be("--x");
            JsonElement entry = servers.GetProperty("bimproxy");
            entry.GetProperty("command").GetString().Should().Be(Exe);
            entry.GetProperty("args").GetArrayLength().Should().Be(0);
            if (id == "vscode")
            {
                entry.GetProperty("type").GetString().Should().Be("stdio");
            }
        }

        File.ReadAllBytes(path).Take(3).Should().NotEqual(new byte[] { 0xEF, 0xBB, 0xBF }, "UTF-8 without BOM");
        Backups(id, path).Should().HaveCount(1, "a changed file is saved first");
        byte[] afterFirst = File.ReadAllBytes(path);

        (string again, string againOutput) = Register(id);

        again.Should().Be("unchanged", againOutput);
        File.ReadAllBytes(path).Should().Equal(afterFirst, "an entry that is already right is not written again");
        Backups(id, path).Should().HaveCount(1, "no new backup when nothing changes");

        (string moved, string movedOutput) = Register(id, "C:\\new\\BIMproxy.Server.exe");

        moved.Should().Be("registered", movedOutput);
        using JsonDocument replaced = JsonDocument.Parse(File.ReadAllBytes(path));
        replaced.RootElement.GetProperty(key).GetProperty("bimproxy").GetProperty("command").GetString().Should().Be("C:\\new\\BIMproxy.Server.exe");
        Backups(id, path).Should().HaveCount(2);
    }

    [Theory]
    [InlineData("claude-desktop")]
    [InlineData("antigravity")]
    [InlineData("vscode")]
    [InlineData("cursor")]
    [InlineData("gemini")]
    public void A_json_client_with_invalid_json_is_refused_and_its_file_is_left_untouched(string id)
    {
        string path = ConfigPath(id);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        const string content = "{ \"mcpServers\": { \"other\": ";
        File.WriteAllText(path, content);

        (string status, string output) = Register(id);

        status.Should().Be("failed", output);
        output.Should().Contain("Invalid");
        File.ReadAllText(path).Should().Be(content);
        Backups(id, path).Should().BeEmpty();
    }

    [Theory]
    [InlineData("antigravity")]
    [InlineData("vscode")]
    [InlineData("cursor")]
    [InlineData("gemini")]
    public void A_json_client_creates_a_missing_file_and_folder_without_a_backup(string id)
    {
        string path = ConfigPath(id);

        (string status, string output) = Register(id);

        status.Should().Be("registered", output);
        using JsonDocument created = JsonDocument.Parse(File.ReadAllBytes(path));
        created.RootElement.GetProperty(KeyOf(id)).GetProperty("bimproxy").GetProperty("command").GetString().Should().Be(Exe);
        Backups(id, path).Should().BeEmpty();
    }

    [Theory]
    [InlineData("claude-desktop")]
    [InlineData("antigravity")]
    [InlineData("vscode")]
    [InlineData("cursor")]
    [InlineData("gemini")]
    public void Removing_a_json_client_deletes_only_the_bimproxy_entry(string id)
    {
        string path = ConfigPath(id);
        string key = KeyOf(id);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "{ \"x\": 1, \"" + key + "\": { \"other\": { \"command\": \"o\" }, \"bimproxy\": { \"command\": \"b\" } } }");

        (string status, string output) = Unregister(id);

        status.Should().Be("removed", output);
        using JsonDocument result = JsonDocument.Parse(File.ReadAllBytes(path));
        result.RootElement.GetProperty("x").GetInt32().Should().Be(1);
        result.RootElement.GetProperty(key).TryGetProperty("bimproxy", out _).Should().BeFalse();
        result.RootElement.GetProperty(key).GetProperty("other").GetProperty("command").GetString().Should().Be("o");
        Backups(id, path).Should().HaveCount(1);

        (string again, _) = Unregister(id);
        again.Should().Be("absent", "a second removal finds nothing to do");
    }

    [Fact]
    public void Antigravity_uses_the_legacy_file_only_when_the_global_one_is_absent()
    {
        string legacy = Path.Combine(Home, ".gemini", "antigravity", "mcp_config.json");
        string global = ConfigPath("antigravity");
        Directory.CreateDirectory(Path.GetDirectoryName(legacy)!);
        File.WriteAllText(legacy, "{ \"mcpServers\": { \"other\": { \"command\": \"o\" } } }");

        (string status, string output) = Register("antigravity");

        status.Should().Be("registered", output);
        File.Exists(global).Should().BeFalse();
        File.ReadAllText(legacy).Should().Contain("bimproxy").And.Contain("other");

        Directory.CreateDirectory(Path.GetDirectoryName(global)!);
        File.WriteAllText(global, "{}");
        (string second, string secondOutput) = Register("antigravity");

        second.Should().Be("registered", secondOutput);
        File.ReadAllText(global).Should().Contain("bimproxy");
    }

    // ---- Codex (TOML) ----------------------------------------------------------------------------------------------

    private const string NewBlock = "[mcp_servers.bimproxy]\ncommand = 'C:\\s\\BIMproxy.Server.exe'\nargs = []\ntool_timeout_sec = 300\nstartup_timeout_sec = 30\n";

    private const string CodexBefore = "# my codex settings\nmodel = \"gpt-5\"\n\n[mcp_servers.other]\ncommand = \"other\"\nargs = [\"--x\"]\n\n";
    private const string CodexAfter = "\n# next one\n[mcp_servers.after]\ncommand = \"after\"\n\n[profiles.x]\na = 1\n";

    [Fact]
    public void Codex_replaces_only_the_bimproxy_table_and_keeps_every_other_byte()
    {
        string path = ConfigPath("codex");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string old = "# the bimproxy server\n[mcp_servers.bimproxy]\ncommand = 'C:\\old\\BIMproxy.Server.exe'\nargs = [\"--old\"]\n\n[mcp_servers.bimproxy.env]\nK = \"V\"\n";
        File.WriteAllText(path, CodexBefore + old + CodexAfter);

        (string status, string output) = Register("codex");

        status.Should().Be("registered", output);
        string expected = CodexBefore + "# the bimproxy server\n" + NewBlock + CodexAfter;
        File.ReadAllText(path).Should().Be(expected);
        Backups("codex", path).Should().HaveCount(1);
        File.ReadAllText(Backups("codex", path)[0]).Should().Be(CodexBefore + old + CodexAfter);

        (string again, string againOutput) = Register("codex");
        again.Should().Be("unchanged", againOutput);
        File.ReadAllText(path).Should().Be(expected);
        Backups("codex", path).Should().HaveCount(1, "no new backup when nothing changes");
    }

    [Fact]
    public void Codex_appends_the_table_when_absent_and_removal_gives_the_file_back()
    {
        string path = ConfigPath("codex");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string original = "model = \"gpt-5\"\n\n[mcp_servers.other]\ncommand = \"other\"\n";
        File.WriteAllText(path, original);

        (string status, string output) = Register("codex");

        status.Should().Be("registered", output);
        File.ReadAllText(path).Should().Be(original + "\n" + NewBlock);

        (string removed, string removedOutput) = Unregister("codex");

        removed.Should().Be("removed", removedOutput);
        File.ReadAllText(path).Should().Be(original);
    }

    [Fact]
    public void Codex_adds_a_line_ending_and_a_blank_line_when_the_file_does_not_end_with_one()
    {
        string path = ConfigPath("codex");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "model = \"x\"");

        Register("codex").Status.Should().Be("registered");

        File.ReadAllText(path).Should().Be("model = \"x\"\n\n" + NewBlock);
    }

    [Fact]
    public void Codex_keeps_the_windows_line_endings_and_the_byte_order_mark_of_the_file()
    {
        string path = ConfigPath("codex");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string original = "model = \"x\"\r\n\r\n[mcp_servers.bimproxy]\r\ncommand = 'old'\r\n\r\n[other]\r\na = 1\r\n";
        File.WriteAllBytes(path, new byte[] { 0xEF, 0xBB, 0xBF }.Concat(new UTF8Encoding(false).GetBytes(original)).ToArray());

        Register("codex").Status.Should().Be("registered");

        byte[] bytes = File.ReadAllBytes(path);
        bytes.Take(3).Should().Equal(0xEF, 0xBB, 0xBF);
        Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3).Should().Be(
            "model = \"x\"\r\n\r\n" + NewBlock.Replace("\n", "\r\n", StringComparison.Ordinal) + "\r\n[other]\r\na = 1\r\n");
    }

    [Fact]
    public void Codex_creates_the_file_and_folder_when_absent_with_no_backup()
    {
        string path = ConfigPath("codex");

        (string status, string output) = Register("codex");

        status.Should().Be("registered", output);
        File.ReadAllText(path).Should().Be(NewBlock);
        Backups("codex", path).Should().BeEmpty();

        Unregister("codex").Status.Should().Be("removed");
        File.Exists(path).Should().BeFalse("a file that held only BIMproxy goes with it");
    }

    [Fact]
    public void Codex_ignores_table_headers_inside_multi_line_strings_and_other_tables_that_look_alike()
    {
        string path = ConfigPath("codex");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string original = "[mcp_servers.bimproxy2]\ncommand = \"keep\"\nnote = \"\"\"\n[mcp_servers.bimproxy]\n\"\"\"\n\n[mcp_servers.bimproxy]\ncommand = 'old'\n";
        File.WriteAllText(path, original);

        Register("codex").Status.Should().Be("registered");

        File.ReadAllText(path).Should().Be("[mcp_servers.bimproxy2]\ncommand = \"keep\"\nnote = \"\"\"\n[mcp_servers.bimproxy]\n\"\"\"\n\n" + NewBlock);
    }

    [Fact]
    public void Codex_writes_a_path_with_a_single_quote_as_a_basic_string()
    {
        string path = ConfigPath("codex");

        Register("codex", "C:\\o'b\\BIMproxy.Server.exe").Status.Should().Be("registered");

        File.ReadAllText(path).Should().Contain("command = \"C:\\\\o'b\\\\BIMproxy.Server.exe\"\n");
    }

    [Fact]
    public void Removing_codex_deletes_only_the_bimproxy_table_and_its_sub_tables()
    {
        string path = ConfigPath("codex");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, CodexBefore + "[mcp_servers.bimproxy]\ncommand = 'b'\n\n[mcp_servers.bimproxy.env]\nK = \"V\"\n" + CodexAfter);

        (string status, string output) = Unregister("codex");

        status.Should().Be("removed", output);
        File.ReadAllText(path).Should().Be(CodexBefore.TrimEnd('\n') + "\n" + CodexAfter);
        Backups("codex", path).Should().HaveCount(1);
    }

    [Fact]
    public void Removing_codex_from_a_file_without_the_table_changes_nothing()
    {
        string path = ConfigPath("codex");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        const string content = "model = \"x\"\n[mcp_servers.other]\ncommand = \"o\"\n";
        File.WriteAllText(path, content);

        Unregister("codex").Status.Should().Be("absent");

        File.ReadAllText(path).Should().Be(content);
        Backups("codex", path).Should().BeEmpty();
    }

    // ---- install.ps1 / uninstall.ps1 -------------------------------------------------------------------------------

    [Fact]
    public void ListClients_prints_one_line_per_client_and_changes_nothing()
    {
        Directory.CreateDirectory(Path.Combine(Home, ".cursor"));
        Directory.CreateDirectory(Path.Combine(Home, ".codex"));

        (int exit, string output) = RunScript(Path.Combine(Root, "packaging", "install.ps1"), $"-ListClients -ClientConfigRoot '{Home}'");

        exit.Should().Be(0, output);
        string[][] lines = output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Select(l => l.Split('\t')).ToArray();
        lines.Select(l => l[0]).Should().Equal("claude-desktop", "claude-code", "codex", "antigravity", "vscode", "cursor", "gemini");
        lines.Should().OnlyContain(l => l.Length == 3);
        lines.ToDictionary(l => l[0], l => l[1]).Should().Equal(new System.Collections.Generic.Dictionary<string, string>
        {
            ["claude-desktop"] = "no",
            ["claude-code"] = "no",
            ["codex"] = "yes",
            ["antigravity"] = "no",
            ["vscode"] = "no",
            ["cursor"] = "yes",
            ["gemini"] = "no",
        });
        lines.Single(l => l[0] == "vscode")[2].Should().Be("Visual Studio Code");
        Directory.GetFileSystemEntries(Home, "*", SearchOption.AllDirectories).Select(e => Path.GetFileName(e)).Should().BeEquivalentTo([".cursor", ".codex"]);
    }

    [Fact]
    public void A_client_value_that_is_not_known_is_refused_and_nothing_is_changed()
    {
        string package = BuildFakePackage();

        (int exit, string output) = RunInstall(package, "-Client codex,bogus");

        exit.Should().Be(1, output);
        output.Should().Contain("Unknown -Client value: bogus");
        Directory.Exists(Home).Should().BeFalse();
        Directory.Exists(Path.Combine(_temp, "data")).Should().BeFalse();
        Directory.Exists(Path.Combine(_temp, "Addins")).Should().BeFalse();
    }

    [Fact]
    public void WhatIf_says_what_each_client_would_get_and_changes_nothing_at_all()
    {
        string package = BuildFakePackage();
        string cursor = ConfigPath("cursor");
        Directory.CreateDirectory(Path.GetDirectoryName(cursor)!);
        File.WriteAllText(cursor, "{ \"mcpServers\": { \"other\": { \"command\": \"o\" } } }");
        string[] before = Directory.GetFileSystemEntries(_temp, "*", SearchOption.AllDirectories).Where(e => !e.StartsWith(package, StringComparison.OrdinalIgnoreCase)).OrderBy(e => e).ToArray();

        (int exit, string output) = RunInstall(package, "-Client codex,cursor -WhatIf");

        exit.Should().Be(0, output);
        output.Should().Contain("would be registered").And.Contain("Codex").And.Contain("Cursor");
        Directory.GetFileSystemEntries(_temp, "*", SearchOption.AllDirectories).Where(e => !e.StartsWith(package, StringComparison.OrdinalIgnoreCase)).OrderBy(e => e).Should().Equal(before);
        File.ReadAllText(cursor).Should().NotContain("bimproxy");
        File.Exists(ConfigPath("codex")).Should().BeFalse();
    }

    [Fact]
    public void Install_registers_the_listed_clients_accepts_a_comma_separated_list_and_is_idempotent()
    {
        string package = BuildFakePackage();
        string cursor = ConfigPath("cursor");
        Directory.CreateDirectory(Path.GetDirectoryName(cursor)!);
        File.WriteAllText(cursor, "{ \"mcpServers\": { \"other\": { \"command\": \"o\" } } }");

        (int exit, string output) = RunInstall(package, "-Client codex,cursor,gemini");

        exit.Should().Be(0, output);
        string serverExe = Path.Combine(_temp, "data", "BIMproxy", "server", "BIMproxy.Server.exe");
        File.ReadAllText(ConfigPath("codex")).Should().Contain("command = '" + serverExe + "'");
        File.ReadAllText(cursor).Should().Contain("other").And.Contain("bimproxy");
        File.ReadAllText(ConfigPath("gemini")).Should().Contain("bimproxy");
        File.Exists(ConfigPath("vscode")).Should().BeFalse("only the listed clients are touched");
        output.Should().Contain("Codex: registered").And.Contain("Cursor: registered").And.Contain("Gemini CLI: registered");

        (int second, string secondOutput) = RunInstall(package, "-Client cursor,codex,gemini");

        second.Should().Be(0, secondOutput);
        secondOutput.Should().Contain("already up to date");
        Backups("cursor", cursor).Should().HaveCount(1, "the second run changed nothing");
    }

    [Fact]
    public void Install_with_all_registers_only_the_clients_that_were_found()
    {
        string package = BuildFakePackage();
        Directory.CreateDirectory(Path.Combine(Home, ".cursor"));

        (int exit, string output) = RunInstall(package, "-Client all");

        exit.Should().Be(0, output);
        File.ReadAllText(ConfigPath("cursor")).Should().Contain("bimproxy");
        File.Exists(ConfigPath("codex")).Should().BeFalse();
        File.Exists(ConfigPath("gemini")).Should().BeFalse();
        output.Should().Contain("not detected");
    }

    [Fact]
    public void Install_with_all_and_no_client_found_gives_exit_code_5_and_none_gives_0()
    {
        string package = BuildFakePackage();

        (int exitAll, string outputAll) = RunInstall(package, "-Client all");
        (int exitNone, string outputNone) = RunInstall(package, "-Client none");

        exitAll.Should().Be(5, outputAll);
        exitNone.Should().Be(0, outputNone);
        outputNone.Should().NotContain("no AI assistant");
        Directory.Exists(Home).Should().BeFalse();
    }

    [Fact]
    public void Install_without_client_keeps_the_default_behaviour_claude_only()
    {
        string package = BuildFakePackage();
        Directory.CreateDirectory(Path.Combine(Home, ".cursor"));

        (int exit, string output) = RunInstall(package, string.Empty);

        exit.Should().Be(5, output);
        output.Should().Contain("no AI assistant was found");
        File.Exists(ConfigPath("cursor")).Should().BeFalse("the other clients are only configured when asked for");
    }

    [Fact]
    public void Install_registers_claude_code_through_the_command_line_and_skips_it_with_SkipCli()
    {
        string package = BuildFakePackage();
        string log = Path.Combine(_temp, "claude-calls.txt");
        string cli = Path.Combine(_temp, "claude.cmd");
        File.WriteAllText(cli, $"@echo off\r\necho %*>>\"{log}\"\r\nexit /b 0\r\n");

        (int skipExit, string skipOutput) = RunInstall(package, "-Client claude-code -SkipCli");
        skipExit.Should().Be(5, skipOutput);
        skipOutput.Should().Contain("skipped");
        File.Exists(log).Should().BeFalse();

        (int exit, string output) = RunInstall(package, $"-Client claude-code -ClaudeCliPath '{cli}'");

        exit.Should().Be(0, output);
        string serverExe = Path.Combine(_temp, "data", "BIMproxy", "server", "BIMproxy.Server.exe");
        File.ReadAllLines(log).Select(l => l.Trim()).Should().Equal("mcp remove bimproxy --scope user", "mcp add --scope user bimproxy " + serverExe);
    }

    [Fact]
    public void Uninstall_removes_the_entry_from_every_client_and_keeps_the_other_entries()
    {
        string package = BuildFakePackage();
        string cursor = ConfigPath("cursor");
        Directory.CreateDirectory(Path.GetDirectoryName(cursor)!);
        File.WriteAllText(cursor, "{ \"mcpServers\": { \"other\": { \"command\": \"o\" } } }");
        string codex = ConfigPath("codex");
        Directory.CreateDirectory(Path.GetDirectoryName(codex)!);
        File.WriteAllText(codex, "model = \"x\"\n\n[mcp_servers.other]\ncommand = \"o\"\n");
        (int installExit, string installOutput) = RunInstall(package, "-Client codex,cursor,gemini,vscode,antigravity");
        installExit.Should().Be(0, installOutput);

        (int exit, string output) = RunScript(Path.Combine(package, "uninstall.ps1"), $"-AddinsRoot '{Path.Combine(_temp, "Addins")}' -DataRoot '{Path.Combine(_temp, "data", "BIMproxy")}' -SkipProcessCheck -LocalAppData '{Path.Combine(_temp, "la")}' -ClientConfigRoot '{Home}'");

        exit.Should().Be(0, output);
        File.ReadAllText(cursor).Should().Contain("other").And.NotContain("bimproxy");
        File.ReadAllText(codex).Should().Contain("[mcp_servers.other]").And.NotContain("bimproxy");
        foreach (string id in new[] { "gemini", "vscode", "antigravity" })
        {
            File.Exists(ConfigPath(id)).Should().BeFalse($"{id}: a file that held only BIMproxy goes with it");
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Uninstall_removes_the_backups_of_the_other_clients_only_with_RemoveUserData(bool removeUserData)
    {
        string package = BuildFakePackage();
        string cursor = ConfigPath("cursor");
        Directory.CreateDirectory(Path.GetDirectoryName(cursor)!);
        File.WriteAllText(cursor, "{ \"mcpServers\": { \"other\": { \"command\": \"o\" } } }");
        string codex = ConfigPath("codex");
        Directory.CreateDirectory(Path.GetDirectoryName(codex)!);
        File.WriteAllText(codex, "[mcp_servers.other]\ncommand = \"o\"\n");
        (int installExit, string installOutput) = RunInstall(package, "-Client codex,cursor,gemini");
        installExit.Should().Be(0, installOutput);

        // Files near the configs that BIMproxy did not write: never touched.
        string foreignCursor = cursor + ".bak-20260101";
        string foreignCodex = Path.Combine(Path.GetDirectoryName(codex)!, "config.toml.user.bak");
        File.WriteAllText(foreignCursor, "kept");
        File.WriteAllText(foreignCodex, "kept");
        string geminiBackup = ConfigPath("gemini") + ".bimproxy-20260101-000000.bak";
        File.WriteAllText(geminiBackup, "{}");

        string flag = removeUserData ? " -RemoveUserData" : string.Empty;
        (int exit, string output) = RunScript(Path.Combine(package, "uninstall.ps1"), $"-AddinsRoot '{Path.Combine(_temp, "Addins")}' -DataRoot '{Path.Combine(_temp, "data", "BIMproxy")}' -SkipProcessCheck -LocalAppData '{Path.Combine(_temp, "la")}' -ClientConfigRoot '{Home}'{flag}");

        exit.Should().Be(0, output);
        string[] ours =
        [
            .. Directory.GetFiles(Path.GetDirectoryName(cursor)!, "mcp.json.bimproxy-*.bak"),
            .. Directory.GetFiles(Path.GetDirectoryName(codex)!, "config.toml.bimproxy-*.bak"),
            .. Directory.GetFiles(Path.GetDirectoryName(ConfigPath("gemini"))!, "settings.json.bimproxy-*.bak"),
        ];
        if (removeUserData)
        {
            ours.Should().BeEmpty("-RemoveUserData deletes the backups BIMproxy wrote: " + output);
        }
        else
        {
            ours.Should().NotBeEmpty("without -RemoveUserData every backup stays");
            File.Exists(geminiBackup).Should().BeTrue();
        }

        File.ReadAllText(foreignCursor).Should().Be("kept");
        File.ReadAllText(foreignCodex).Should().Be("kept");
    }

    [Fact]
    public void Uninstall_run_with_claude_config_paths_and_no_client_root_never_touches_the_other_clients()
    {
        string package = BuildFakePackage();
        string config = Path.Combine(_temp, "claude_desktop_config.json");
        File.WriteAllText(config, "{ \"mcpServers\": { \"bimproxy\": { \"command\": \"b\" } } }");

        // The tests helper adds a sandbox root by itself; here the script is started directly to check the rule.
        (int exit, string output) = RunProcessDirect(Path.Combine(package, "uninstall.ps1"), $"-AddinsRoot \"{Path.Combine(_temp, "Addins")}\" -DataRoot \"{Path.Combine(_temp, "data", "BIMproxy")}\" -SkipProcessCheck -NoClaudeCode -LocalAppData \"{Path.Combine(_temp, "la")}\" -ClaudeConfigPaths \"{config}\"");

        exit.Should().Be(0, output);
        output.Should().NotContain("Codex").And.NotContain("Cursor").And.NotContain("Gemini");
        File.Exists(config).Should().BeFalse("the entry was the only content: the file goes with it, as before");
    }

    // ---- helpers ---------------------------------------------------------------------------------------------------

    private string ConfigPath(string id) => id switch
    {
        "claude-desktop" => Path.Combine(Home, "AppData", "Roaming", "Claude", "claude_desktop_config.json"),
        "codex" => Path.Combine(Home, ".codex", "config.toml"),
        "antigravity" => Path.Combine(Home, ".gemini", "config", "mcp_config.json"),
        "vscode" => Path.Combine(Home, "AppData", "Roaming", "Code", "User", "mcp.json"),
        "cursor" => Path.Combine(Home, ".cursor", "mcp.json"),
        "gemini" => Path.Combine(Home, ".gemini", "settings.json"),
        _ => throw new ArgumentOutOfRangeException(nameof(id)),
    };

    private static string KeyOf(string id) => id == "vscode" ? "servers" : "mcpServers";

    private static string[] Backups(string id, string path)
    {
        string dir = Path.GetDirectoryName(path)!;
        if (!Directory.Exists(dir))
        {
            return [];
        }

        string pattern = Path.GetFileName(path) + (id == "claude-desktop" ? ".bak-*" : ".bimproxy-*.bak");
        return Directory.GetFiles(dir, pattern);
    }

    private (string Status, string Output) Register(string id, string exe = Exe)
    {
        (int exit, string output) = RunLib($"$r = Register-McpClient -Id '{id}' -ServerExe '{exe.Replace("'", "''", StringComparison.Ordinal)}' -Roots (Get-ClientRoots -ConfigRoot '{Home}') -NoPathProbe -SkipCli\r\nWrite-Output ('STATUS=' + $r.Status + ' ' + $r.Detail)");
        exit.Should().Be(0, output);
        return (Status(output), output);
    }

    private (string Status, string Output) Unregister(string id)
    {
        (int exit, string output) = RunLib($"$r = Unregister-McpClient -Id '{id}' -Roots (Get-ClientRoots -ConfigRoot '{Home}') -NoPathProbe -SkipCli\r\nWrite-Output ('STATUS=' + $r.Status + ' ' + $r.Detail)");
        exit.Should().Be(0, output);
        return (Status(output), output);
    }

    private static string Status(string output)
    {
        Match m = Regex.Match(output, "STATUS=(\\w+)");
        m.Success.Should().BeTrue(output);
        return m.Groups[1].Value;
    }

    private (int ExitCode, string Output) RunInstall(string package, string extra)
    {
        string common = $"-AddinsRoot '{Path.Combine(_temp, "Addins")}' -DataRoot '{Path.Combine(_temp, "data", "BIMproxy")}' -SkipProcessCheck -Years 2027 -ClientConfigRoot '{Home}' -LocalAppData '{Path.Combine(_temp, "la")}' -ProgramFilesRoot '{Path.Combine(_temp, "pf")}'";
        return RunScript(Path.Combine(package, "install.ps1"), $"{common} {extra}");
    }

    private string BuildFakePackage()
    {
        string package = Path.Combine(_temp, "package");
        Directory.CreateDirectory(Path.Combine(package, "server"));
        File.WriteAllText(Path.Combine(package, "server", "BIMproxy.Server.exe"), "fake");
        Directory.CreateDirectory(Path.Combine(package, "revit", "2027"));
        File.WriteAllText(Path.Combine(package, "revit", "2027", "BIMproxy.Revit.Loader.dll"), "fake 2027");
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
        return RunProcessDirect(driver, string.Empty);
    }

    private static (int ExitCode, string Output) RunScript(string script, string arguments)
    {
        string quoted = arguments.Replace('\'', '"');
        if (string.Equals(Path.GetFileName(script), "install.ps1", StringComparison.OrdinalIgnoreCase) && !quoted.Contains("-SmartAppControlState", StringComparison.Ordinal))
        {
            // The real registry value of the machine running the tests must never decide a test.
            quoted += " -SmartAppControlState absent";
        }

        return RunProcessDirect(script, quoted);
    }

    private static (int ExitCode, string Output) RunProcessDirect(string script, string arguments)
    {
        ProcessStartInfo info = new("powershell.exe", $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"{script}\" {arguments}")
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
