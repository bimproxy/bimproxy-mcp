// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using ModelContextProtocol.Client;

namespace BIMproxy.Server.Tests;

/// <summary>
/// For each AI client the installer knows: the install merge (install-lib.ps1, run in Windows PowerShell on a sandbox folder)
/// writes the config, the command and arguments are read back from what was written, that command is started for real and
/// answers an MCP stdio handshake (initialize, then tools/list). No Revit is needed. Proves that every entry the installer
/// writes really starts the server.
/// </summary>
public sealed class ClientHandshakeTests : IDisposable
{
    private static readonly string Root = FindRoot();
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "bimproxy-handshake-" + Guid.NewGuid().ToString("N"));
    private readonly string _sessions = FakeRevitHost.NewSessionsDirectory();
    private readonly string _logs = FakeRevitHost.NewSessionsDirectory();

    public ClientHandshakeTests()
    {
        Directory.CreateDirectory(_temp);
    }

    public void Dispose()
    {
        foreach (string folder in new[] { _temp, _sessions, _logs })
        {
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, recursive: true);
            }
        }
    }

    [Theory]
    [InlineData("claude-desktop")]
    [InlineData("claude-code")]
    [InlineData("codex")]
    [InlineData("antigravity")]
    [InlineData("vscode")]
    [InlineData("cursor")]
    [InlineData("gemini")]
    public async Task The_entry_written_for_the_client_starts_the_server_and_answers_the_mcp_handshake(string id)
    {
        string serverExe = Path.Combine(AppContext.BaseDirectory, "BIMproxy.Server.exe");
        File.Exists(serverExe).Should().BeTrue("the server is built next to the tests");
        string home = Path.Combine(_temp, "home");
        Directory.CreateDirectory(home);
        string cli = string.Empty;
        string callLog = Path.Combine(_temp, "claude-calls.txt");
        if (id == "claude-desktop")
        {
            // The client folder exists: Claude Desktop is only configured where it is installed.
            Directory.CreateDirectory(Path.Combine(home, "AppData", "Roaming", "Claude"));
        }

        if (id == "claude-code")
        {
            cli = Path.Combine(_temp, "claude.cmd");
            File.WriteAllText(cli, $"@echo off\r\necho %*>>\"{callLog}\"\r\nexit /b 0\r\n");
        }

        (int exit, string output) = RunPowerShell(
            $"$r = Register-McpClient -Id '{id}' -ServerExe '{serverExe.Replace("'", "''", StringComparison.Ordinal)}' -Roots (Get-ClientRoots -ConfigRoot '{home}') -NoPathProbe -ClaudeCliPath '{cli}'\r\nWrite-Output ('STATUS=' + $r.Status + ' ' + $r.Detail)");
        exit.Should().Be(0, output);
        output.Should().Contain("STATUS=registered");

        (string command, string[] arguments) = ReadBack(id, home, callLog);
        command.Should().Be(serverExe);
        arguments.Should().BeEmpty();

        var transport = new StdioClientTransport(new StdioClientTransportOptions
        {
            Name = "bimproxy-handshake-" + id,
            Command = command,
            Arguments = arguments,
            EnvironmentVariables = new Dictionary<string, string?> { ["BIMPROXY_SESSIONS_DIR"] = _sessions, ["BIMPROXY_LOG_DIR"] = _logs },
        });
        await using McpClient client = await McpClient.CreateAsync(transport, cancellationToken: TestContext.Current.CancellationToken);
        IList<McpClientTool> tools = await client.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken);

        tools.Should().NotBeEmpty();
        tools.Select(t => t.Name).Should().Contain("get_model_overview");
    }

    // The command and arguments exactly as the client would read them from what the installer wrote.
    private static (string Command, string[] Arguments) ReadBack(string id, string home, string callLog)
    {
        switch (id)
        {
            case "codex":
                {
                    string toml = File.ReadAllText(Path.Combine(home, ".codex", "config.toml"));
                    Match table = Regex.Match(toml, @"\[mcp_servers\.bimproxy\]\r?\n(?<body>(?:[^\[].*\r?\n?)*)");
                    table.Success.Should().BeTrue(toml);
                    string body = table.Groups["body"].Value;
                    Match command = Regex.Match(body, @"^command\s*=\s*'(?<v>[^']*)'\s*$", RegexOptions.Multiline);
                    command.Success.Should().BeTrue(body);
                    Match args = Regex.Match(body, @"^args\s*=\s*\[(?<v>[^\]]*)\]\s*$", RegexOptions.Multiline);
                    args.Success.Should().BeTrue(body);
                    string[] values = Regex.Matches(args.Groups["v"].Value, "\"([^\"]*)\"").Select(m => m.Groups[1].Value).ToArray();
                    return (command.Groups["v"].Value, values);
                }

            case "claude-code":
                {
                    // The command line the fake claude received: mcp add --scope user bimproxy <exe> [args]
                    string add = File.ReadAllLines(callLog).Select(l => l.Trim()).Single(l => l.StartsWith("mcp add ", StringComparison.Ordinal));
                    string[] parts = add["mcp add --scope user bimproxy ".Length..].Split(' ');
                    return (parts[0], parts[1..]);
                }

            default:
                {
                    string path = id switch
                    {
                        "claude-desktop" => Path.Combine(home, "AppData", "Roaming", "Claude", "claude_desktop_config.json"),
                        "antigravity" => Path.Combine(home, ".gemini", "config", "mcp_config.json"),
                        "vscode" => Path.Combine(home, "AppData", "Roaming", "Code", "User", "mcp.json"),
                        "cursor" => Path.Combine(home, ".cursor", "mcp.json"),
                        "gemini" => Path.Combine(home, ".gemini", "settings.json"),
                        _ => throw new ArgumentOutOfRangeException(nameof(id)),
                    };
                    using JsonDocument doc = JsonDocument.Parse(File.ReadAllBytes(path));
                    JsonElement entry = doc.RootElement.GetProperty(id == "vscode" ? "servers" : "mcpServers").GetProperty("bimproxy");
                    string[] values = entry.GetProperty("args").EnumerateArray().Select(a => a.GetString()!).ToArray();
                    return (entry.GetProperty("command").GetString()!, values);
                }
        }
    }

    private (int ExitCode, string Output) RunPowerShell(string commands)
    {
        string driver = Path.Combine(_temp, "driver-" + Guid.NewGuid().ToString("N") + ".ps1");
        string lib = Path.Combine(Root, "packaging", "install-lib.ps1");
        File.WriteAllText(driver, $"Set-StrictMode -Version Latest\r\n$ErrorActionPreference = 'Stop'\r\ntry {{\r\n. '{lib}'\r\n{commands}\r\n}} catch {{ Write-Output $_.Exception.Message; exit 1 }}\r\n", new UTF8Encoding(false));
        ProcessStartInfo info = new("powershell.exe", $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"{driver}\"")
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
