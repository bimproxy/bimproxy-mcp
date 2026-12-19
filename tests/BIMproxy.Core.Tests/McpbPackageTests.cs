// Copyright 2026 The BIMproxy Authors
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;

namespace BIMproxy.Core.Tests;

/// <summary>
/// scripts/package-mcpb.ps1: the MCP Registry package (.mcpb) and the server.json that points to it.
/// </summary>
public sealed class McpbPackageTests
{
    private static readonly string Root = FindRoot();

    [Fact]
    public void The_mcpb_holds_the_manifest_licence_and_server_and_server_json_carries_its_hash()
    {
        string work = Path.Combine(Path.GetTempPath(), "bimproxy-mcpb-" + Guid.NewGuid().ToString("N"));
        try
        {
            string server = Path.Combine(work, "in", "server");
            Directory.CreateDirectory(Path.Combine(server, "sub"));
            File.WriteAllText(Path.Combine(server, "BIMproxy.Server.exe"), "exe");
            File.WriteAllText(Path.Combine(server, "sub", "a.dll"), "dll");
            File.WriteAllText(Path.Combine(work, "in", "LICENSE"), "licence");
            File.WriteAllText(Path.Combine(work, "in", "NOTICE"), "notice");
            string output = Path.Combine(work, "out");

            ProcessStartInfo info = new("powershell.exe",
                $"-NoProfile -ExecutionPolicy Bypass -File \"{Path.Combine(Root, "scripts", "package-mcpb.ps1")}\" " +
                $"-ServerDir \"{server}\" -LicenseDir \"{Path.Combine(work, "in")}\" -Version 9.8.7 -OutDir \"{output}\"")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            using Process process = Process.Start(info)!;
            string stdout = process.StandardOutput.ReadToEnd();
            string stderr = process.StandardError.ReadToEnd();
            process.WaitForExit();
            process.ExitCode.Should().Be(0, stderr);

            string mcpb = Path.Combine(output, "bimproxy-9.8.7.mcpb");
            string hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(mcpb))).ToLowerInvariant();
            stdout.Trim().Should().Be(hash);

            using (ZipArchive zip = ZipFile.OpenRead(mcpb))
            {
                zip.Entries.Select(e => e.FullName).Should().BeEquivalentTo(
                    "manifest.json", "LICENSE", "NOTICE", "server/BIMproxy.Server.exe", "server/sub/a.dll");
                using Stream stream = zip.GetEntry("manifest.json")!.Open();
                using JsonDocument manifest = JsonDocument.Parse(stream);
                manifest.RootElement.GetProperty("version").GetString().Should().Be("9.8.7");
                JsonElement serverEntry = manifest.RootElement.GetProperty("server");
                serverEntry.GetProperty("type").GetString().Should().Be("binary");
                serverEntry.GetProperty("entry_point").GetString().Should().Be("server/BIMproxy.Server.exe");
            }

            using JsonDocument registry = JsonDocument.Parse(File.ReadAllText(Path.Combine(output, "server.json")));
            registry.RootElement.GetProperty("name").GetString().Should().Be("com.bimproxy/bimproxy");
            registry.RootElement.GetProperty("version").GetString().Should().Be("9.8.7");
            registry.RootElement.GetProperty("description").GetString()!.Length.Should().BeLessThanOrEqualTo(100);
            JsonElement package = registry.RootElement.GetProperty("packages")[0];
            package.GetProperty("registryType").GetString().Should().Be("mcpb");
            package.GetProperty("identifier").GetString().Should().Be(
                "https://github.com/bimproxy/bimproxy-mcp/releases/download/v9.8.7/bimproxy-9.8.7.mcpb");
            package.GetProperty("fileSha256").GetString().Should().Be(hash);
        }
        finally
        {
            if (Directory.Exists(work))
            {
                Directory.Delete(work, recursive: true);
            }
        }
    }

    [Fact]
    public void Every_release_builds_and_publishes_the_mcpb()
    {
        File.ReadAllText(Path.Combine(Root, "scripts", "package.ps1")).Should().Contain("package-mcpb.ps1");
        File.ReadAllText(Path.Combine(Root, ".github", "workflows", "release.yml")).Should().Contain("\"artifacts/bimproxy-$env:VERSION.mcpb\"");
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
